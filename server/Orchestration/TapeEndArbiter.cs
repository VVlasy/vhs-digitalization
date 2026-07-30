using Vhs.Api.Capture;
using Vhs.Api.Domain;

namespace Vhs.Api.Orchestration;

/// <summary>What the arbiter wants the capture to do right now.</summary>
public enum ArbiterVerdict
{
    Continue = 0,

    /// <summary>Layer 1 fired. End the capture cleanly, no review flag.</summary>
    EndClean = 1,

    /// <summary>Layer 2's grace period expired. End, and flag for review.</summary>
    EndSuspected = 2,

    /// <summary>Layer 3 fired. End, and always flag.</summary>
    EndTimeout = 3,
}

public readonly record struct ArbiterDecision(ArbiterVerdict Verdict, string Reason)
{
    public bool ShouldEnd => Verdict != ArbiterVerdict.Continue;

    public EndReason ToEndReason() => Verdict switch
    {
        ArbiterVerdict.EndClean => EndReason.DeckStopped,
        ArbiterVerdict.EndSuspected => EndReason.SuspectedEnd,
        ArbiterVerdict.EndTimeout => EndReason.TimeoutTerminated,
        _ => EndReason.None,
    };
}

/// <summary>
/// Decides when a tape has ended, from three independent layers — never one
/// (build plan §4).
///
///   Layer 1  deck transport state (phototransistor over the VFD) — ground truth.
///            Ends the capture cleanly.
///   Layer 2  stream detectors on a low-res tee. Requires video (black OR freeze)
///            AND audio silence simultaneously; a genuinely black scene in the
///            content usually still has audio, which is what kills most false
///            positives. Marks the job suspected, keeps capturing for a grace
///            period, then ends and flags.
///   Layer 3  hard wall-clock backstop. Always ends, always flags.
///
/// The class is deliberately pure: it is fed observations and time, and holds no
/// timers of its own, so every rule here is directly testable.
/// </summary>
public sealed class TapeEndArbiter
{
    private readonly TimeSpan _deckStoppedDebounce;
    private readonly TimeSpan _suspectedGrace;
    private readonly TimeSpan _hardTimeout;
    private readonly DateTimeOffset _startedAt;

    private bool _seenPlaying;
    private DateTimeOffset? _deckEndedSince;
    private DateTimeOffset? _suspectedSince;

    private bool _blackActive;
    private bool _freezeActive;
    private bool _silenceActive;

    public TapeEndArbiter(
        DateTimeOffset startedAt,
        TimeSpan deckStoppedDebounce,
        TimeSpan suspectedGrace,
        TimeSpan hardTimeout)
    {
        _startedAt = startedAt;
        _deckStoppedDebounce = deckStoppedDebounce;
        _suspectedGrace = suspectedGrace;
        _hardTimeout = hardTimeout;
    }

    /// <summary>True once layer 2 has agreed and the grace period is running.</summary>
    public bool IsSuspected => _suspectedSince is not null;

    /// <summary>
    /// Whether layer 1 is usable at all. False means the PLAY segment was never
    /// observed lit during this capture — the sensor is misaligned or unreadable,
    /// and the capture is running on layers 2 and 3 alone. Worth surfacing.
    /// </summary>
    public bool DeckLayerArmed => _seenPlaying;

    /// <summary>Feeds a deck observation. <see cref="DeckTransportState.Unknown"/> is ignored.</summary>
    public void ObserveDeck(DeckTransportState state, DateTimeOffset now)
    {
        switch (state)
        {
            case DeckTransportState.Playing:
                _seenPlaying = true;
                _deckEndedSince = null;
                break;

            // Winding counts as an end observation: many decks auto-rewind the
            // instant the tape runs out, so "stopped" may never be seen at all (§4).
            case DeckTransportState.Stopped:
            case DeckTransportState.Winding:
                _deckEndedSince ??= now;
                break;

            case DeckTransportState.Unknown:
            default:
                // An unreadable sensor must never look like a stopped deck. Leave
                // any running debounce alone rather than clearing or starting it.
                break;
        }
    }

    /// <summary>Feeds a detector edge from the low-res monitoring tee.</summary>
    public void ObserveDetector(DetectorSignal signal, DateTimeOffset now)
    {
        switch (signal.Kind)
        {
            case DetectorKind.Black: _blackActive = signal.Started; break;
            case DetectorKind.Freeze: _freezeActive = signal.Started; break;
            case DetectorKind.Silence: _silenceActive = signal.Started; break;
        }

        // blackdetect catches a black run; freezedetect catches the static blue
        // screen that blackdetect misses entirely. Either satisfies the video half.
        var videoDead = _blackActive || _freezeActive;

        if (videoDead && _silenceActive)
            _suspectedSince ??= now;
        else
            // Picture or sound came back — this was not the end of the tape.
            _suspectedSince = null;
    }

    /// <summary>
    /// Applies the firing rule. Order matters: the hard backstop outranks
    /// everything, and layer 1 outranks layer 2 so a deck stop during the
    /// suspected-end grace period still ends the job cleanly.
    /// </summary>
    public ArbiterDecision Evaluate(DateTimeOffset now)
    {
        var elapsed = now - _startedAt;

        if (elapsed >= _hardTimeout)
            return new ArbiterDecision(
                ArbiterVerdict.EndTimeout,
                $"Hard timeout: capture ran {elapsed.TotalMinutes:F0} min " +
                $"(limit {_hardTimeout.TotalMinutes:F0} min).");

        if (_seenPlaying && _deckEndedSince is { } since)
        {
            var held = now - since;
            if (held >= _deckStoppedDebounce)
                return new ArbiterDecision(
                    ArbiterVerdict.EndClean,
                    $"Deck transport stopped for {held.TotalSeconds:F0}s (layer 1).");
        }

        if (_suspectedSince is { } suspected)
        {
            var held = now - suspected;
            if (held >= _suspectedGrace)
                return new ArbiterDecision(
                    ArbiterVerdict.EndSuspected,
                    $"Detectors agreed {held.TotalSeconds:F0}s ago " +
                    $"(video {(_blackActive ? "black" : "")}{(_blackActive && _freezeActive ? "+" : "")}" +
                    $"{(_freezeActive ? "freeze" : "")}, audio silent) and did not recover (layer 2).");
        }

        return new ArbiterDecision(ArbiterVerdict.Continue, "");
    }
}
