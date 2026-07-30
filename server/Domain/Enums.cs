namespace Vhs.Api.Domain;

/// <summary>Inventory status of a physical tape.</summary>
public enum TapeStatus
{
    /// <summary>In the inventory, not yet queued.</summary>
    Registered = 0,
    Queued = 1,
    Capturing = 2,
    Captured = 3,
    /// <summary>Captured, but a detector or timeout flagged it for a human to check.</summary>
    NeedsReview = 4,
    Failed = 5,
    /// <summary>Deliberately excluded from the queue (blank, damaged, duplicate).</summary>
    Retired = 6,
}

/// <summary>
/// States of the capture state machine (build plan §5). The ordering matters:
/// <see cref="JobStateExtensions.IsTerminal"/> keys off the tail of this list.
/// </summary>
public enum JobState
{
    Idle = 0,
    PowerOn = 1,
    SelectVhs = 2,
    /// <summary>Pre-roll rewind: get the tape to its start before capturing.</summary>
    Rewind = 3,
    Play = 4,
    VerifyLock = 5,
    Capturing = 6,
    Stop = 7,
    /// <summary>Post-roll rewind: leave the tape rewound for ejection.</summary>
    RewindAfter = 8,
    Post = 9,
    Done = 10,
    AwaitingTape = 11,
    Failed = 12,
    Aborted = 13,
}

public static class JobStateExtensions
{
    public static bool IsTerminal(this JobState state) =>
        state is JobState.Done or JobState.AwaitingTape or JobState.Failed or JobState.Aborted;
}

/// <summary>Why a capture stopped. Drives whether the job needs human review.</summary>
public enum EndReason
{
    None = 0,

    /// <summary>
    /// Layer 1 — the deck's own transport stopped. Ground truth; ends the capture
    /// cleanly with no review flag.
    /// </summary>
    DeckStopped = 1,

    /// <summary>
    /// Layer 2 — stream detectors agreed (video freeze/black AND audio silence).
    /// Always flagged for review: the detectors are corroboration, not ground truth.
    /// </summary>
    SuspectedEnd = 2,

    /// <summary>Layer 3 — the unconditional backstop fired. Always flagged.</summary>
    TimeoutTerminated = 3,

    /// <summary>Operator pressed "force end capture" in the UI.</summary>
    ManualStop = 4,

    /// <summary>Operator aborted; the master is incomplete.</summary>
    Aborted = 5,

    /// <summary>ffmpeg died, the deck stopped responding, or post-processing failed.</summary>
    Error = 6,
}

/// <summary>
/// Kinds of entry in the append-only <see cref="CaptureEvent"/> audit log. Every
/// IR command, every observation that verified (or failed to verify) it, and
/// every detector hit lands here — this log is the record of why a tape ended
/// the way it did.
/// </summary>
public enum CaptureEventKind
{
    StateChanged = 0,
    IrCommandSent = 1,
    IrCommandVerified = 2,
    IrCommandUnverified = 3,
    DeckObservation = 4,
    DetectorHit = 5,
    FfmpegStarted = 6,
    FfmpegExited = 7,
    FramesDropped = 8,
    Retry = 9,
    PowerCycle = 10,
    Checksum = 11,
    PostProcess = 12,
    Warning = 13,
    Error = 14,
    QueueHalted = 15,
    ManualCommand = 16,
}

/// <summary>Which stream detector fired (build plan §4 layer 2).</summary>
public enum DetectorKind
{
    Black = 0,
    Freeze = 1,
    Silence = 2,
}

/// <summary>
/// Transport commands. Each one resolves to a Home Assistant entity via
/// <c>DeckOptions.CommandEntities</c>; the IR frames themselves live only in
/// <c>esphome/vhs-deck.yaml</c>, captured off the LG VC9700's own remote. Nothing
/// here transmits IR, and deliberately nothing here keeps a second copy of the
/// codes — a duplicated table is a table that drifts.
/// </summary>
public enum TransportCommand
{
    Stop = 0,
    Pause = 1,
    Play = 2,
    Rewind = 3,
    FastForward = 4,
    Record = 5,
    /// <summary>
    /// Source select — puts the combo deck into its VHS section. Only meaningful if
    /// the deck's remote has a VCR/DVD selector key; on the LG combos whose
    /// transport keys are already section-specific there is nothing to select, and
    /// <c>DeckOptions.SelectSourceBeforeEveryCommand</c> should be false (§9 q4).
    /// </summary>
    SelectVhs = 6,
}

/// <summary>
/// What the deck is physically doing, as observed — never as assumed. Derived
/// from the phototransistor over the front-panel VFD.
/// </summary>
public enum DeckTransportState
{
    /// <summary>Sensor unavailable or ambiguous. Never treat as an end condition.</summary>
    Unknown = 0,
    Stopped = 1,
    Playing = 2,
    /// <summary>
    /// Winding in either direction. At tape end many decks auto-rewind, so this
    /// counts as a valid end-of-tape observation (build plan §4).
    /// </summary>
    Winding = 3,
}
