using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Vhs.Api.Capture;
using Vhs.Api.Data;
using Vhs.Api.Deck;
using Vhs.Api.Domain;
using Vhs.Api.Storage;

namespace Vhs.Api.Orchestration;

/// <summary>Operator controls over the queue, exposed to the API layer.</summary>
public interface IQueueController
{
    bool IsHalted { get; }
    string HaltReason { get; }
    int? CurrentJobId { get; }

    /// <summary>Stops the queue after the current job. Used by the operator and by repeated failure.</summary>
    Task HaltAsync(string reason);

    Task ResumeAsync();

    /// <summary>Ends the running capture now, keeping whatever has been written.</summary>
    void ForceEndCapture();

    /// <summary>Abandons the running job. The partial master is kept but marked aborted.</summary>
    void AbortCurrent();
}

/// <summary>
/// The single-deck job queue. One tape at a time, by definition — there is one deck.
///
/// This class owns the failure escalation from build plan §5: when a transition
/// exhausts its retries, cut mains, wait, restore, retry the whole tape once, and
/// if that also fails, halt the queue and alert rather than working through the
/// remaining tapes badly (§10).
/// </summary>
public sealed class CaptureQueueService : BackgroundService, IQueueController
{
    private readonly IServiceScopeFactory _scopes;
    private readonly CaptureStateMachine _machine;
    private readonly PostProcessor _post;
    private readonly IdlePreviewService _idlePreview;
    private readonly ICaptureEngine _engine;
    private readonly IDeckController _deck;
    private readonly IJobJournal _journal;
    private readonly ICaptureStatusPublisher _status;
    private readonly OrchestratorOptions _orch;
    private readonly TimeProvider _time;
    private readonly ILogger<CaptureQueueService> _log;

    private readonly SemaphoreSlim _wake = new(0);
    private CancellationTokenSource? _jobCts;
    private volatile bool _abortRequested;

    public bool IsHalted { get; private set; }
    public string HaltReason { get; private set; } = "";
    public int? CurrentJobId { get; private set; }

    public CaptureQueueService(
        IServiceScopeFactory scopes,
        CaptureStateMachine machine,
        PostProcessor post,
        IdlePreviewService idlePreview,
        ICaptureEngine engine,
        IDeckController deck,
        IJobJournal journal,
        ICaptureStatusPublisher status,
        IOptions<OrchestratorOptions> orch,
        TimeProvider time,
        ILogger<CaptureQueueService> log)
    {
        _scopes = scopes;
        _machine = machine;
        _post = post;
        _idlePreview = idlePreview;
        _engine = engine;
        _deck = deck;
        _journal = journal;
        _status = status;
        _orch = orch.Value;
        _time = time;
        _log = log;
    }

    /// <summary>Nudges the loop when a job is enqueued, so it does not wait out its poll interval.</summary>
    public void Wake()
    {
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        _log.LogInformation("Capture queue started");

        while (!stopping.IsCancellationRequested)
        {
            try
            {
                if (IsHalted)
                {
                    await WaitForWorkAsync(TimeSpan.FromSeconds(30), stopping);
                    continue;
                }

                var next = await DequeueAsync(stopping);
                if (next is null)
                {
                    await PublishIdleAsync(stopping);
                    await WaitForWorkAsync(TimeSpan.FromSeconds(10), stopping);
                    continue;
                }

                await RunJobWithEscalationAsync(next.Value, stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // The loop itself must not die; a crash here would strand the batch.
                _log.LogError(ex, "Unexpected error in the capture queue loop");
                await HaltAsync($"Unexpected queue error: {ex.Message}");
            }
        }

        _log.LogInformation("Capture queue stopped");
    }

    private async Task WaitForWorkAsync(TimeSpan max, CancellationToken ct)
    {
        try { await _wake.WaitAsync(max, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task<int?> DequeueAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<VhsDbContext>();

        var job = await db.Jobs
            .Where(j => j.State == JobState.Idle)
            .OrderBy(j => j.QueuePosition).ThenBy(j => j.Id)
            .FirstOrDefaultAsync(ct);

        return job?.Id;
    }

    /// <summary>
    /// Runs one job, applying the §5 escalation on failure: power-cycle the deck,
    /// retry the whole tape once, then halt.
    /// </summary>
    private async Task RunJobWithEscalationAsync(int jobId, CancellationToken stopping)
    {
        while (true)
        {
            var attempt = await RunJobOnceAsync(jobId, stopping);

            switch (attempt)
            {
                case JobAttempt.Succeeded:
                case JobAttempt.Aborted:
                    return;

                case JobAttempt.FailedRetryable:
                    await PowerCycleAsync(jobId, stopping);

                    var retried = await TryConsumeTapeRetryAsync(jobId, stopping);
                    if (retried)
                    {
                        await _journal.RecordAsync(jobId, CaptureEventKind.Retry,
                            "Retrying the whole tape after a deck power cycle", stopping);
                        continue;
                    }

                    await FailJobAsync(jobId, "Retries exhausted after a power cycle.", stopping);
                    await HaltAsync(
                        $"Job {jobId} failed twice, including after a deck power cycle. " +
                        "The queue is halted so the remaining tapes are not run through a faulty deck.");
                    return;

                case JobAttempt.FailedFatal:
                default:
                    await HaltAsync($"Job {jobId} failed unrecoverably. The queue is halted.");
                    return;
            }
        }
    }

    private enum JobAttempt { Succeeded, FailedRetryable, FailedFatal, Aborted }

    private async Task<JobAttempt> RunJobOnceAsync(int jobId, CancellationToken stopping)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<VhsDbContext>();

        var job = await db.Jobs
            .Include(j => j.Tape)
            .Include(j => j.DestinationProfile)
            .FirstOrDefaultAsync(j => j.Id == jobId, stopping);

        if (job?.Tape is null || job.DestinationProfile is null)
        {
            _log.LogError("Job {JobId} is missing its tape or destination profile", jobId);
            return JobAttempt.FailedFatal;
        }

        var tape = job.Tape;
        var profile = job.DestinationProfile;

        _abortRequested = false;
        _jobCts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        var ct = _jobCts.Token;

        CurrentJobId = jobId;
        job.StartedAt = _time.GetUtcNow();
        job.State = JobState.PowerOn;
        tape.Status = TapeStatus.Capturing;
        await db.SaveChangesAsync(stopping);

        await _status.PublishAsync(new CaptureStatus
        {
            JobId = job.Id,
            TapeId = tape.Id,
            TapeLabel = tape.Label,
            State = JobState.PowerOn,
            StartedAt = job.StartedAt,
            PreviewUrl = "/preview/stream.m3u8",
            // Not live yet: the idle monitor is about to release the device and
            // the capture has not opened it. Set true once ffmpeg is running.
            PreviewLive = false,
            QueuedJobs = await db.Jobs.CountAsync(j => j.State == JobState.Idle, stopping),
        }, stopping);

        // Resolve the destination up front: a name collision must be known (and
        // warned about) before three hours of tape are committed to it.
        var resolved = OutputPathResolver.Resolve(profile, tape, job.Id, _time.GetUtcNow());
        if (resolved.Collided)
        {
            job.AddWarning(
                $"A file already existed at the templated destination; filed as " +
                $"'{Path.GetFileName(resolved.Path)}' instead. Check for a duplicate tape label.");
            await _journal.RecordAsync(jobId, CaptureEventKind.Warning,
                $"Destination collision, using {resolved.Path}", stopping);
        }

        var staged = Path.Combine(
            StagingDirectory(), $"job_{job.Id:D5}_{Path.GetFileName(resolved.Path)}");

        // V4L2 access is exclusive. The idle monitor holds the device whenever no
        // job is running, so it has to let go before anything here touches it —
        // including the signal probe at VERIFY_LOCK, not just the capture itself.
        // Awaited, so the device is genuinely free before we continue.
        await _idlePreview.SuspendAsync(stopping);

        try
        {
            var outcome = await _machine.RunAsync(job, tape, profile, staged, ct);

            foreach (var w in outcome.Warnings) job.AddWarning(w);
            job.FrameCount = outcome.Frames;
            job.DroppedFrames = outcome.DroppedFrames;
            job.DuplicatedFrames = outcome.DuplicatedFrames;
            job.EndReason = outcome.EndReason;
            job.State = JobState.Post;
            await db.SaveChangesAsync(stopping);

            var post = await _post.RunAsync(job, profile, staged, resolved.Path, ct);

            foreach (var w in post.Warnings) job.AddWarning(w);
            job.MasterPath = post.MasterPath;
            job.DerivativePath = post.DerivativePath;
            job.FrameMd5Path = post.FrameMd5Path;
            job.MasterChecksum = post.Checksum;
            job.State = JobState.Done;
            job.EndedAt = _time.GetUtcNow();

            tape.Status = job.NeedsReview ? TapeStatus.NeedsReview : TapeStatus.Captured;
            await db.SaveChangesAsync(stopping);

            await _journal.RecordAsync(jobId, CaptureEventKind.StateChanged,
                $"Done. {job.EndReason}, {job.FrameCount} frames, checksum {job.MasterChecksum}", stopping);

            _log.LogInformation("Job {JobId} completed: {Reason}", jobId, job.EndReason);
            return JobAttempt.Succeeded;
        }
        catch (OperationCanceledException) when (_abortRequested)
        {
            job.State = JobState.Aborted;
            job.EndReason = EndReason.Aborted;
            job.EndedAt = _time.GetUtcNow();
            job.AddWarning("Aborted by the operator; the master is incomplete.");
            tape.Status = TapeStatus.NeedsReview;
            await db.SaveChangesAsync(stopping);

            await _journal.RecordAsync(jobId, CaptureEventKind.ManualCommand, "Job aborted by operator", stopping);
            return JobAttempt.Aborted;
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // Application shutdown mid-job. Leave the job idle so it is picked up
            // again on the next start rather than recorded as a failure.
            job.State = JobState.Idle;
            await db.SaveChangesAsync(CancellationToken.None);
            return JobAttempt.Aborted;
        }
        catch (DeckUnresponsiveException ex)
        {
            _log.LogError(ex, "Job {JobId}: deck unresponsive at {Step}", jobId, ex.Step);
            job.AddWarning($"Deck unresponsive at {ex.Step}: {ex.Message}");
            await db.SaveChangesAsync(stopping);
            await _journal.RecordAsync(jobId, CaptureEventKind.Error,
                $"Deck unresponsive at {ex.Step}: {ex.Message}", stopping);
            return JobAttempt.FailedRetryable;
        }
        catch (CaptureToolException ex)
        {
            _log.LogError(ex, "Job {JobId}: capture tooling failed", jobId);
            job.AddWarning($"Capture failed: {ex.Message}");
            await db.SaveChangesAsync(stopping);
            await _journal.RecordAsync(jobId, CaptureEventKind.Error, ex.Message, stopping);
            return JobAttempt.FailedRetryable;
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Job {JobId}: unexpected failure", jobId);
            job.AddWarning($"Unexpected failure: {ex.Message}");
            await db.SaveChangesAsync(stopping);
            await _journal.RecordAsync(jobId, CaptureEventKind.Error, ex.ToString(), stopping);
            return JobAttempt.FailedRetryable;
        }
        finally
        {
            CurrentJobId = null;
            _jobCts?.Dispose();
            _jobCts = null;
            TryCleanStaging(staged);
            // Hand the device back to the monitor, whatever happened above.
            _idlePreview.Resume();
        }
    }

    /// <summary>The hard reset: cut mains, wait, restore (§2.1, §5).</summary>
    private async Task PowerCycleAsync(int jobId, CancellationToken ct)
    {
        try
        {
            await _journal.RecordAsync(jobId, CaptureEventKind.PowerCycle, "Cutting deck mains", ct);
            await _deck.SetMainsAsync(false, ct);

            await Task.Delay(TimeSpan.FromSeconds(_orch.PowerCycleOffSeconds), _time, ct);

            await _deck.SetMainsAsync(true, ct);
            await _journal.RecordAsync(jobId, CaptureEventKind.PowerCycle, "Deck mains restored", ct);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Power cycle failed");
            await _journal.RecordAsync(jobId, CaptureEventKind.Error, $"Power cycle failed: {ex.Message}", ct);
        }
    }

    /// <summary>
    /// Consumes one whole-tape retry if the budget allows, resetting the job to
    /// Idle so it runs again from the top.
    /// </summary>
    private async Task<bool> TryConsumeTapeRetryAsync(int jobId, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<VhsDbContext>();

        var job = await db.Jobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null || job.TapeRetryCount >= _orch.MaxWholeTapeRetries) return false;

        job.TapeRetryCount++;
        job.State = JobState.Idle;
        job.EndReason = EndReason.None;
        await db.SaveChangesAsync(ct);
        return true;
    }

    private async Task FailJobAsync(int jobId, string reason, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<VhsDbContext>();

        var job = await db.Jobs.Include(j => j.Tape).FirstOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null) return;

        job.State = JobState.Failed;
        job.EndReason = EndReason.Error;
        job.EndedAt = _time.GetUtcNow();
        job.AddWarning(reason);
        if (job.Tape is not null) job.Tape.Status = TapeStatus.Failed;

        await db.SaveChangesAsync(ct);
        await _journal.RecordAsync(jobId, CaptureEventKind.Error, reason, ct);
    }

    private async Task PublishIdleAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<VhsDbContext>();
        var queued = await db.Jobs.CountAsync(j => j.State == JobState.Idle, ct);

        // Ask the device whether anything is actually arriving, so a flat grey
        // preview is labelled "no signal" rather than left looking like a broken
        // player. Cheap — a v4l2 query every idle tick — and it is the same check
        // VERIFY_LOCK uses, so what the operator sees here is what the state
        // machine will decide.
        var signal = false;
        try
        {
            signal = await _engine.HasSignalAsync(ct);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Idle signal check failed");
        }

        await _status.PublishAsync(CaptureStatus.Idle with
        {
            State = JobState.AwaitingTape,
            Activity = queued == 0 ? "Queue is empty" : "Waiting",
            QueuedJobs = queued,
            QueueHalted = IsHalted,
            HaltReason = HaltReason,
            // The idle monitor is streaming the device even with nothing queued,
            // so the preview stays available between jobs.
            PreviewUrl = _idlePreview.IsEnabled ? "/preview/stream.m3u8" : "",
            PreviewLive = _idlePreview.IsStreaming,
            SignalLocked = signal,
        }, ct);
    }

    private string StagingDirectory()
    {
        var dir = string.IsNullOrWhiteSpace(_orch.StagingDirectory)
            ? Path.Combine(Path.GetTempPath(), "vhs-staging")
            : _orch.StagingDirectory;

        Directory.CreateDirectory(dir);
        return dir;
    }

    private void TryCleanStaging(string stagedMaster)
    {
        // Only sidecars are swept: a staged master left behind means the job failed
        // before filing, and that file is the only copy of a tape that has already
        // been played. Deleting it automatically would be unrecoverable.
        foreach (var suffix in new[] { ".framemd5", ".framemd5.verify" })
        {
            var path = stagedMaster + suffix;
            try { if (File.Exists(path)) File.Delete(path); }
            catch { /* best effort */ }
        }
    }

    // ------------------------------------------------------------- IQueueController

    public async Task HaltAsync(string reason)
    {
        IsHalted = true;
        HaltReason = reason;
        _log.LogWarning("Queue halted: {Reason}", reason);

        if (CurrentJobId is { } jobId)
            await _journal.RecordAsync(jobId, CaptureEventKind.QueueHalted, reason);

        await _status.MutateAsync(s => s with { QueueHalted = true, HaltReason = reason });
    }

    public async Task ResumeAsync()
    {
        IsHalted = false;
        HaltReason = "";
        _log.LogInformation("Queue resumed by operator");
        await _status.MutateAsync(s => s with { QueueHalted = false, HaltReason = "" });
        Wake();
    }

    public void ForceEndCapture() => _machine.RequestForceEnd();

    public void AbortCurrent()
    {
        _abortRequested = true;
        _jobCts?.Cancel();
    }

    public override void Dispose()
    {
        _wake.Dispose();
        _jobCts?.Dispose();
        base.Dispose();
    }
}
