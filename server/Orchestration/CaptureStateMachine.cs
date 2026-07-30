using Microsoft.Extensions.Options;
using Vhs.Api.Capture;
using Vhs.Api.Deck;
using Vhs.Api.Domain;

namespace Vhs.Api.Orchestration;

/// <summary>Result of one capture run, before post-processing.</summary>
public sealed record CaptureOutcome(
    EndReason EndReason,
    string MasterPath,
    long Frames,
    int DroppedFrames,
    int DuplicatedFrames,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Drives one tape from mains-on to a finished master, exactly as sequenced in
/// build plan §5.
///
///   IDLE → POWER_ON → SELECT_VHS → REWIND → PLAY → VERIFY_LOCK
///        → CAPTURING → STOP → REWIND → (POST, handled by the caller)
///
/// The rule that shapes this whole class: <b>IR is open loop</b>. A command is
/// never assumed to have landed — it is sent, then confirmed by observation, and
/// retried if the observation does not arrive within that transition's timeout.
/// </summary>
public sealed class CaptureStateMachine
{
    private readonly IDeckController _deck;
    private readonly ICaptureEngine _engine;
    private readonly IJobJournal _journal;
    private readonly ICaptureStatusPublisher _status;
    private readonly OrchestratorOptions _orch;
    private readonly CaptureOptions _capture;
    private readonly TimeProvider _time;
    private readonly ILogger<CaptureStateMachine> _log;

    /// <summary>
    /// Set by the API's "force end capture" control. Ends the current capture as
    /// if the operator had watched it stop.
    /// </summary>
    private volatile bool _forceEnd;

    public CaptureStateMachine(
        IDeckController deck,
        ICaptureEngine engine,
        IJobJournal journal,
        ICaptureStatusPublisher status,
        IOptions<OrchestratorOptions> orch,
        IOptions<CaptureOptions> capture,
        TimeProvider time,
        ILogger<CaptureStateMachine> log)
    {
        _deck = deck;
        _engine = engine;
        _journal = journal;
        _status = status;
        _orch = orch.Value;
        _capture = capture.Value;
        _time = time;
        _log = log;
    }

    public void RequestForceEnd() => _forceEnd = true;

    public async Task<CaptureOutcome> RunAsync(
        Job job, Tape tape, DestinationProfile profile, string masterPath, CancellationToken ct)
    {
        _forceEnd = false;
        var warnings = new List<string>();

        await EnterAsync(job, JobState.PowerOn, "Switching deck mains on", ct);
        await PowerOnAsync(job, ct);

        await EnterAsync(job, JobState.SelectVhs, "Selecting the VHS section", ct);
        await SelectVhsAsync(job, ct);

        await EnterAsync(job, JobState.Rewind, "Rewinding to the start of the tape", ct);
        await RewindToStopAsync(job, "pre-roll rewind", ct);

        await EnterAsync(job, JobState.Play, "Starting playback", ct);
        await PlayAsync(job, ct);

        await EnterAsync(job, JobState.VerifyLock, "Waiting for a locked signal", ct);
        await VerifyLockAsync(job, ct);

        await EnterAsync(job, JobState.Capturing, "Capturing", ct);
        var outcome = await CaptureAsync(job, tape, profile, masterPath, warnings, ct);

        await EnterAsync(job, JobState.Stop, "Stopping the transport", ct);
        await StopTransportAsync(job, warnings, ct);

        if (_orch.RewindAfterCapture)
        {
            await EnterAsync(job, JobState.RewindAfter, "Rewinding the tape for ejection", ct);
            try
            {
                await RewindToStopAsync(job, "post-roll rewind", ct);
            }
            catch (DeckUnresponsiveException ex)
            {
                // The master is already safe on disk. Failing the job over a
                // courtesy rewind would be the wrong trade.
                warnings.Add($"Post-capture rewind did not complete: {ex.Message}");
                await _journal.RecordAsync(job.Id, CaptureEventKind.Warning,
                    $"Post-roll rewind failed (master unaffected): {ex.Message}", ct);
            }
        }

        return outcome with { Warnings = warnings };
    }

    // ---------------------------------------------------------------- transitions

    private async Task PowerOnAsync(Job job, CancellationToken ct)
    {
        await _deck.SetMainsAsync(true, ct);
        await _journal.RecordAsync(job.Id, CaptureEventKind.ManualCommand, "Deck mains ON", ct);

        // "Powered" is not assumed from the relay closing — the deck is only up
        // once its sensor is actually reporting.
        var ok = await WaitForDeckAsync(
            s => s != DeckTransportState.Unknown,
            TimeSpan.FromSeconds(_orch.PowerOnTimeoutSeconds), ct);

        if (!ok)
            throw new DeckUnresponsiveException(
                nameof(JobState.PowerOn),
                $"Deck did not report any transport state within {_orch.PowerOnTimeoutSeconds}s of mains on. " +
                "Check the relay channel and the phototransistor.");

        await _journal.RecordAsync(job.Id, CaptureEventKind.DeckObservation, "Deck is powered and reporting", ct);
    }

    private async Task SelectVhsAsync(Job job, CancellationToken ct)
    {
        await _deck.SendAsync(TransportCommand.SelectVhs, ct);
        await _journal.RecordAsync(job.Id, CaptureEventKind.IrCommandSent, "SELECT_VHS (source select)", ct);

        // Nothing on the front panel changes when the combo deck swaps section, so
        // this is the one command with no direct observation available. It is not
        // being assumed: VERIFY_LOCK below cannot pass unless the VHS section is
        // the one routed to the capture input, which confirms it transitively.
        await Task.Delay(TimeSpan.FromSeconds(_orch.SelectVhsTimeoutSeconds), _time, ct);

        await _journal.RecordAsync(job.Id, CaptureEventKind.DeckObservation,
            "SELECT_VHS has no direct front-panel indication; confirmation deferred to VERIFY_LOCK", ct);
    }

    private async Task PlayAsync(Job job, CancellationToken ct) =>
        await SendVerifiedAsync(
            job,
            TransportCommand.Play,
            s => s == DeckTransportState.Playing,
            TimeSpan.FromSeconds(_orch.PlayTimeoutSeconds),
            nameof(JobState.Play),
            "PLAY indicator lit",
            ct);

    private async Task StopTransportAsync(Job job, List<string> warnings, CancellationToken ct)
    {
        try
        {
            await SendVerifiedAsync(
                job,
                TransportCommand.Stop,
                s => s is DeckTransportState.Stopped or DeckTransportState.Winding,
                TimeSpan.FromSeconds(_orch.StopTimeoutSeconds),
                nameof(JobState.Stop),
                "transport stopped",
                ct);
        }
        catch (DeckUnresponsiveException ex)
        {
            // Capture is already finished and the file is closed; a deck that will
            // not stop is a warning for the operator, not a lost tape.
            warnings.Add($"Deck did not confirm STOP: {ex.Message}");
            await _journal.RecordAsync(job.Id, CaptureEventKind.Warning, ex.Message, ct);
        }
    }

    /// <summary>
    /// Rewinds and waits for the transport to come to rest. Waits for winding to
    /// actually begin first — otherwise a deck that is already at the start reads
    /// as "stopped" immediately and the step completes without doing anything,
    /// which would silently capture from the middle of a tape.
    /// </summary>
    private async Task RewindToStopAsync(Job job, string label, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= _orch.CommandRetries; attempt++)
        {
            await _deck.SendAsync(TransportCommand.Rewind, ct);
            await _journal.RecordAsync(job.Id, CaptureEventKind.IrCommandSent,
                $"REWIND ({label}), attempt {attempt}/{_orch.CommandRetries}", ct);

            var startedWinding = await WaitForDeckAsync(
                s => s == DeckTransportState.Winding,
                TimeSpan.FromSeconds(_orch.WindStartTimeoutSeconds), ct);

            if (!startedWinding)
            {
                // Either the tape is already fully rewound, or the command missed.
                // Distinguish the two by whether the deck is sitting stopped.
                var now = await _deck.ObserveAsync(ct);
                if (now == DeckTransportState.Stopped)
                {
                    await _journal.RecordAsync(job.Id, CaptureEventKind.DeckObservation,
                        $"{label}: no winding observed and deck is stopped — treating tape as already rewound", ct);
                    return;
                }

                await _journal.RecordAsync(job.Id, CaptureEventKind.IrCommandUnverified,
                    $"{label}: no winding observed within {_orch.WindStartTimeoutSeconds}s (deck reads {now})", ct);
                continue;
            }

            await _journal.RecordAsync(job.Id, CaptureEventKind.IrCommandVerified,
                $"{label}: winding observed", ct);

            var stopped = await WaitForDeckAsync(
                s => s == DeckTransportState.Stopped,
                TimeSpan.FromSeconds(_orch.RewindTimeoutSeconds), ct);

            if (stopped)
            {
                await _journal.RecordAsync(job.Id, CaptureEventKind.DeckObservation,
                    $"{label}: complete", ct);
                return;
            }

            await _journal.RecordAsync(job.Id, CaptureEventKind.IrCommandUnverified,
                $"{label}: still winding after {_orch.RewindTimeoutSeconds}s", ct);
        }

        throw new DeckUnresponsiveException(
            nameof(JobState.Rewind),
            $"{label} did not complete after {_orch.CommandRetries} attempts.");
    }

    private async Task VerifyLockAsync(Job job, CancellationToken ct)
    {
        var deadline = _time.GetUtcNow() + TimeSpan.FromSeconds(_orch.VerifyLockTimeoutSeconds);

        while (_time.GetUtcNow() < deadline)
        {
            ct.ThrowIfCancellationRequested();

            if (await _engine.HasSignalAsync(ct))
            {
                // Settle before trusting it: VHS sync takes a moment to stabilise
                // after the heads engage, and a lock that appears and vanishes is
                // not a lock (§5).
                await Task.Delay(TimeSpan.FromSeconds(_capture.SignalSettleSeconds), _time, ct);

                if (await _engine.HasSignalAsync(ct))
                {
                    await _status.MutateAsync(s => s with { SignalLocked = true }, ct);
                    await _journal.RecordAsync(job.Id, CaptureEventKind.DeckObservation,
                        "Signal locked and settled", ct);
                    return;
                }

                await _journal.RecordAsync(job.Id, CaptureEventKind.Warning,
                    "Signal lock did not survive the settle window; retrying", ct);
            }

            await Task.Delay(TimeSpan.FromSeconds(1), _time, ct);
        }

        throw new DeckUnresponsiveException(
            nameof(JobState.VerifyLock),
            $"No stable signal within {_orch.VerifyLockTimeoutSeconds}s of PLAY. " +
            "The deck may still be routing its DVD section, or the S-Video input may be wrong.");
    }

    // ---------------------------------------------------------------- capturing

    private async Task<CaptureOutcome> CaptureAsync(
        Job job, Tape tape, DestinationProfile profile, string masterPath,
        List<string> warnings, CancellationToken ct)
    {
        var startedAt = _time.GetUtcNow();

        var arbiter = new TapeEndArbiter(
            startedAt,
            TimeSpan.FromSeconds(_orch.DeckStoppedDebounceSeconds),
            TimeSpan.FromSeconds(_capture.SuspectedEndGraceSeconds),
            TimeSpan.FromMinutes(_capture.MaxCaptureMinutes));

        var previewPlaylist = ResolvePreviewPlaylist();

        await using var session = await _engine.StartAsync(profile, masterPath, previewPlaylist, ct);
        await _journal.RecordAsync(job.Id, CaptureEventKind.FfmpegStarted, $"Writing {masterPath}", ct);

        // From here the capture's own tee is writing the playlist, so the preview
        // is live again — it goes dark between the idle monitor releasing the
        // device and this point.
        await _status.MutateAsync(s => s with { PreviewLive = previewPlaylist is not null }, ct);

        session.ProgressReported += p => _ = OnProgressAsync(p);
        session.DetectorFired += signal => _ = OnDetectorAsync(job.Id, arbiter, signal);
        session.LogLine += line => _ = _journal.RecordAsync(job.Id, CaptureEventKind.Warning, line);

        var decision = new ArbiterDecision(ArbiterVerdict.Continue, "");
        var poll = TimeSpan.FromMilliseconds(_orch.DeckPollIntervalMs);

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            // ffmpeg dying on its own is a failure, not a tape end.
            if (session.Completion.IsCompleted)
            {
                var exit = await session.Completion;
                if (!exit.Graceful)
                    throw new CaptureToolException(
                        $"ffmpeg exited unexpectedly (code {exit.ExitCode}): {exit.Error}");
                break;
            }

            var deckState = await SafeObserveAsync(ct);
            arbiter.ObserveDeck(deckState, _time.GetUtcNow());

            await _status.MutateAsync(s => s with
            {
                Deck = deckState,
                Elapsed = _time.GetUtcNow() - startedAt,
                SuspectedEnd = arbiter.IsSuspected,
            }, ct);

            if (_forceEnd)
            {
                decision = new ArbiterDecision(ArbiterVerdict.EndClean, "Operator forced the capture to end.");
                await _journal.RecordAsync(job.Id, CaptureEventKind.ManualCommand, decision.Reason, ct);
                break;
            }

            decision = arbiter.Evaluate(_time.GetUtcNow());
            if (decision.ShouldEnd)
            {
                await _journal.RecordAsync(job.Id, CaptureEventKind.DetectorHit,
                    $"Ending capture — {decision.Reason}", ct);
                break;
            }

            await Task.Delay(poll, _time, ct);
        }

        await session.StopAsync(ct);
        var final = await session.Completion;
        await _journal.RecordAsync(job.Id, CaptureEventKind.FfmpegExited,
            $"exit={final.ExitCode} graceful={final.Graceful}", ct);

        if (!final.Graceful)
            warnings.Add(
                "ffmpeg did not shut down gracefully; the master may be truncated. " +
                $"({final.Error})");

        if (!arbiter.DeckLayerArmed)
            warnings.Add(
                "The PLAY indicator was never observed lit during this capture — layer 1 " +
                "(deck state) was not available and the tape end was decided by the stream " +
                "detectors alone. Check the phototransistor alignment.");

        var progress = session.LastProgress;
        if (progress.DropFrames > 0)
        {
            warnings.Add($"{progress.DropFrames} dropped frames.");
            await _journal.RecordAsync(job.Id, CaptureEventKind.FramesDropped,
                $"{progress.DropFrames} dropped, {progress.DupFrames} duplicated", ct);
        }

        if (progress.DupFrames > 0)
            warnings.Add(
                $"{progress.DupFrames} duplicated frames — the classic symptom of unstable " +
                "VHS sync reaching a dongle with no TBC in the path.");

        // Force-end and manual stop are operator decisions, not detector verdicts.
        var endReason = _forceEnd ? EndReason.ManualStop : decision.ToEndReason();
        if (endReason == EndReason.None) endReason = EndReason.DeckStopped;

        return new CaptureOutcome(
            endReason, masterPath, progress.Frame, progress.DropFrames, progress.DupFrames,
            Array.Empty<string>());
    }

    private async Task OnProgressAsync(FfmpegProgress p) =>
        await _status.MutateAsync(s => s with
        {
            Frames = p.Frame,
            Fps = p.Fps,
            DroppedFrames = p.DropFrames,
            DuplicatedFrames = p.DupFrames,
            BytesWritten = p.TotalSizeBytes,
        });

    private async Task OnDetectorAsync(int jobId, TapeEndArbiter arbiter, DetectorSignal signal)
    {
        var now = _time.GetUtcNow();
        arbiter.ObserveDetector(signal, now);

        var text = $"{signal.Kind} {(signal.Started ? "start" : "end")}" +
                   (signal.AtSeconds is { } at ? $" @ {at:F1}s" : "");

        await _journal.RecordAsync(jobId, CaptureEventKind.DetectorHit, text);
        await _status.MutateAsync(s => s with
        {
            LastDetectorHit = text,
            LastDetectorHitAt = now,
            SuspectedEnd = arbiter.IsSuspected,
        });
    }

    /// <summary>
    /// Reads the deck without letting a transient HA hiccup kill a running capture.
    /// A failed read is <see cref="DeckTransportState.Unknown"/>, which the arbiter
    /// treats as "no information" rather than "stopped".
    /// </summary>
    private async Task<DeckTransportState> SafeObserveAsync(CancellationToken ct)
    {
        try
        {
            return await _deck.ObserveAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Deck observation failed; treating as Unknown");
            return DeckTransportState.Unknown;
        }
    }

    private string? ResolvePreviewPlaylist()
    {
        if (!_capture.EnableHlsPreview || string.IsNullOrWhiteSpace(_capture.PreviewDirectory))
            return null;

        return Path.Combine(_capture.PreviewDirectory, "stream.m3u8");
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// Sends an IR command and confirms it by observation, retrying up to
    /// <see cref="OrchestratorOptions.CommandRetries"/> times. This is the concrete
    /// form of "every IR command is verified by observation, never assumed" (§10).
    /// </summary>
    private async Task SendVerifiedAsync(
        Job job,
        TransportCommand command,
        Func<DeckTransportState, bool> confirmed,
        TimeSpan timeout,
        string step,
        string expectation,
        CancellationToken ct)
    {
        for (var attempt = 1; attempt <= _orch.CommandRetries; attempt++)
        {
            await _deck.SendAsync(command, ct);
            await _journal.RecordAsync(job.Id, CaptureEventKind.IrCommandSent,
                $"{command}, attempt {attempt}/{_orch.CommandRetries}", ct);

            if (await WaitForDeckAsync(confirmed, timeout, ct))
            {
                await _journal.RecordAsync(job.Id, CaptureEventKind.IrCommandVerified,
                    $"{command} confirmed ({expectation})", ct);
                return;
            }

            await _journal.RecordAsync(job.Id, CaptureEventKind.IrCommandUnverified,
                $"{command} not confirmed within {timeout.TotalSeconds:F0}s (expected {expectation})", ct);

            if (attempt < _orch.CommandRetries)
                await _journal.RecordAsync(job.Id, CaptureEventKind.Retry,
                    $"Retrying {command}", ct);
        }

        throw new DeckUnresponsiveException(
            step,
            $"{command} was not confirmed after {_orch.CommandRetries} attempts " +
            $"(expected {expectation}).");
    }

    /// <summary>Polls the deck until the predicate holds or the timeout expires.</summary>
    private async Task<bool> WaitForDeckAsync(
        Func<DeckTransportState, bool> predicate, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = _time.GetUtcNow() + timeout;
        var poll = TimeSpan.FromMilliseconds(_orch.DeckPollIntervalMs);

        while (_time.GetUtcNow() < deadline)
        {
            ct.ThrowIfCancellationRequested();

            if (predicate(await SafeObserveAsync(ct))) return true;
            await Task.Delay(poll, _time, ct);
        }

        // One last read: the deadline may have fallen inside a poll interval.
        return predicate(await SafeObserveAsync(ct));
    }

    private async Task EnterAsync(Job job, JobState state, string activity, CancellationToken ct)
    {
        job.State = state;
        _log.LogInformation("Job {JobId}: {State} — {Activity}", job.Id, state, activity);

        await _journal.RecordAsync(job.Id, CaptureEventKind.StateChanged, $"{state}: {activity}", ct);
        await _status.MutateAsync(s => s with { State = state, Activity = activity }, ct);
    }
}
