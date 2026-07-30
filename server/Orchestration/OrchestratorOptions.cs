namespace Vhs.Api.Orchestration;

/// <summary>
/// Timeouts and retry policy for the capture state machine (build plan §5).
/// Every transition has a timeout — that is a non-negotiable (§10), so there is
/// no "wait forever" option anywhere in this class.
///
/// Bound from configuration section <c>Orchestrator</c>.
/// </summary>
public sealed class OrchestratorOptions
{
    public const string Section = "Orchestrator";

    /// <summary>Deck mains on -> deck reachable.</summary>
    public int PowerOnTimeoutSeconds { get; set; } = 15;

    /// <summary>
    /// Settle window after the VHS source-select. Nothing on the front panel
    /// changes when the section switches, so this step cannot be verified
    /// directly — it is verified transitively at VERIFY_LOCK, which cannot pass
    /// if the deck is still routing its DVD section.
    /// </summary>
    public int SelectVhsTimeoutSeconds { get; set; } = 5;

    /// <summary>A full E-180 rewind takes several minutes; 600s covers it with margin.</summary>
    public int RewindTimeoutSeconds { get; set; } = 600;

    /// <summary>
    /// How long to wait for the transport to visibly start winding before
    /// concluding the tape was already at its start. Without this, an immediate
    /// "stopped" reading would end the rewind before it began.
    /// </summary>
    public int WindStartTimeoutSeconds { get; set; } = 15;

    public int PlayTimeoutSeconds { get; set; } = 10;

    public int StopTimeoutSeconds { get; set; } = 10;

    /// <summary>Time allowed for the capture device to report a locked signal.</summary>
    public int VerifyLockTimeoutSeconds { get; set; } = 30;

    /// <summary>Attempts per transition before escalating to a power cycle (§5).</summary>
    public int CommandRetries { get; set; } = 3;

    /// <summary>How long mains stay off during the hard reset.</summary>
    public int PowerCycleOffSeconds { get; set; } = 10;

    /// <summary>
    /// Whole-tape retries after a power cycle. The build plan allows exactly one,
    /// then the queue halts rather than burning through tapes badly (§5, §10).
    /// </summary>
    public int MaxWholeTapeRetries { get; set; } = 1;

    /// <summary>How often the deck sensor is read during capture.</summary>
    public int DeckPollIntervalMs { get; set; } = 1000;

    /// <summary>
    /// Debounce on the layer-1 stop signal. Decks commonly stop and immediately
    /// auto-rewind at tape end, and this rides out that transition (§4).
    /// </summary>
    public int DeckStoppedDebounceSeconds { get; set; } = 10;

    /// <summary>Rewind the tape again after capture so it is ready to eject.</summary>
    public bool RewindAfterCapture { get; set; } = true;

    /// <summary>
    /// Working directory for in-progress captures. Masters are written here and
    /// moved to the destination only after checksumming, so a NAS hiccup mid-tape
    /// cannot corrupt the archive and a partial file never appears in it.
    /// </summary>
    public string StagingDirectory { get; set; } = "";
}
