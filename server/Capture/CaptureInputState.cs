namespace Vhs.Api.Capture;

/// <summary>
/// The currently selected capture input, as one shared value.
///
/// Deliberately tiny and dependency-free. The engine and the idle preview both
/// need to know which input to select, and the thing that *changes* it needs to
/// stop the idle preview first — so keeping the state separate from the service
/// that mutates it is what stops those two depending on each other in a circle.
/// </summary>
public sealed class CaptureInputState
{
    private int _index;

    /// <summary>Key under which the operator's choice is persisted.</summary>
    public const string SettingKey = "capture.v4l2InputIndex";

    public CaptureInputState(int configuredDefault) => _index = configuredDefault;

    /// <summary>
    /// The V4L2 input index to select before capturing or previewing. Starts from
    /// configuration and is overridden by whatever the operator last chose.
    /// </summary>
    public int Current
    {
        get => Volatile.Read(ref _index);
        set => Volatile.Write(ref _index, value);
    }
}

/// <summary>One input the capture device offers.</summary>
/// <param name="Index">V4L2 input index, passed to <c>--set-input</c>.</param>
/// <param name="Name">Driver-reported name, e.g. "Composite1" or "S-Video".</param>
/// <param name="IsCurrent">Whether this is the input currently selected.</param>
/// <param name="HasSignal">
/// Sync status — only ever populated for the current input. The driver reports a
/// default "ok" for inputs that are not selected, which is worse than no answer:
/// it consistently claims the input you are not using has a signal.
/// </param>
public readonly record struct CaptureInput(int Index, string Name, bool IsCurrent, bool? HasSignal);
