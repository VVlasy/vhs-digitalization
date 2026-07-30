using Vhs.Api.Domain;

namespace Vhs.Api.Capture;

/// <summary>How a capture process finished.</summary>
/// <param name="ExitCode">ffmpeg's exit code. 255 is its normal code for a "q" stop.</param>
/// <param name="Graceful">
/// True when ffmpeg was asked to stop and finalised the container itself. False means
/// it was killed and the master must be treated as suspect.
/// </param>
public readonly record struct CaptureExit(int ExitCode, bool Graceful, string? Error);

/// <summary>
/// A running capture. The orchestrator drives this: it subscribes to the detector
/// and progress streams, and stops it when the tape-end arbiter says so.
/// </summary>
public interface ICaptureSession : IAsyncDisposable
{
    event Action<FfmpegProgress>? ProgressReported;
    event Action<DetectorSignal>? DetectorFired;
    event Action<string>? LogLine;

    FfmpegProgress LastProgress { get; }

    /// <summary>Completes when the process exits, however it exits.</summary>
    Task<CaptureExit> Completion { get; }

    /// <summary>
    /// Asks ffmpeg to finish and finalise the container, escalating to a kill only
    /// if it does not comply within the configured grace period.
    /// </summary>
    Task StopAsync(CancellationToken ct);
}

/// <summary>What ffprobe found in a written file.</summary>
public readonly record struct MediaProbe(
    TimeSpan Duration,
    long SizeBytes,
    string VideoCodec,
    int Width,
    int Height,
    string FieldOrder)
{
    /// <summary>
    /// A master must still be interlaced when read back. "progressive" here means
    /// something deinterlaced the archival stream, which the build plan forbids (§10).
    /// </summary>
    public bool IsInterlaced =>
        !string.IsNullOrEmpty(FieldOrder)
        && !FieldOrder.Equals("progressive", StringComparison.OrdinalIgnoreCase)
        && !FieldOrder.Equals("unknown", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Everything the orchestrator does by shelling out to ffmpeg/ffprobe/v4l2-ctl.
/// Abstracted so the whole pipeline can run against a simulator with no hardware,
/// and so Route A vs Route B (§3) stays a configuration question.
/// </summary>
public interface ICaptureEngine
{
    /// <summary>
    /// Selects the S-Video input on the capture device. Composite is explicitly not
    /// used (§1). No-op on capture paths that do not expose input selection.
    /// </summary>
    Task PrepareDeviceAsync(CancellationToken ct);

    /// <summary>
    /// True when the device reports a locked signal. This is what makes the
    /// VERIFY_LOCK step an observation rather than an assumption (§5).
    /// </summary>
    Task<bool> HasSignalAsync(CancellationToken ct);

    Task<ICaptureSession> StartAsync(
        DestinationProfile profile,
        string masterPath,
        string? previewPlaylist,
        CancellationToken ct);

    /// <summary>Writes the per-frame MD5 sidecar and returns a digest over it.</summary>
    Task<string> WriteFrameMd5Async(string masterPath, string sidecarPath, CancellationToken ct);

    Task EncodeDerivativeAsync(
        DestinationProfile profile,
        string masterPath,
        string derivativePath,
        IProgress<FfmpegProgress>? progress,
        CancellationToken ct);

    Task<MediaProbe?> ProbeAsync(string path, CancellationToken ct);
}
