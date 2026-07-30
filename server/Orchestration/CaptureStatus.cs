using Vhs.Api.Domain;

namespace Vhs.Api.Orchestration;

/// <summary>
/// The live snapshot pushed to the UI over SignalR. Deliberately flat and
/// serialisable — it is a view model, not a domain object.
/// </summary>
public sealed record CaptureStatus
{
    public int? JobId { get; init; }
    public int? TapeId { get; init; }
    public string TapeLabel { get; init; } = "";
    public JobState State { get; init; } = JobState.Idle;

    /// <summary>Human-readable note about what the current state is waiting for.</summary>
    public string Activity { get; init; } = "";

    public DateTimeOffset? StartedAt { get; init; }
    public TimeSpan Elapsed { get; init; }

    public long Frames { get; init; }
    public int DroppedFrames { get; init; }
    public int DuplicatedFrames { get; init; }
    public double Fps { get; init; }
    public long BytesWritten { get; init; }

    /// <summary>Last observed deck transport state — the layer-1 signal.</summary>
    public DeckTransportState Deck { get; init; } = DeckTransportState.Unknown;

    public bool SignalLocked { get; init; }

    /// <summary>True while layer 2 has fired and its grace period is running.</summary>
    public bool SuspectedEnd { get; init; }

    /// <summary>Most recent detector edge, for the "last detector hit" readout.</summary>
    public string LastDetectorHit { get; init; } = "";

    public DateTimeOffset? LastDetectorHitAt { get; init; }

    /// <summary>Relative URL of the HLS playlist, or empty when preview is off.</summary>
    public string PreviewUrl { get; init; } = "";

    /// <summary>
    /// True when something is actually writing that playlist — either a capture,
    /// or the idle monitor between jobs. False means the device is unavailable,
    /// which is worth showing rather than leaving a black rectangle.
    /// </summary>
    public bool PreviewLive { get; init; }

    public int QueuedJobs { get; init; }

    /// <summary>
    /// True when the queue has stopped itself after repeated failure and is
    /// waiting for a human (§10). The UI shows this prominently.
    /// </summary>
    public bool QueueHalted { get; init; }

    public string HaltReason { get; init; } = "";

    public static CaptureStatus Idle => new();
}
