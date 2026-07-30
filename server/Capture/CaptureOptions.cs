namespace Vhs.Api.Capture;

/// <summary>
/// Everything about the capture path that phase 0 resolves on real hardware
/// (build plan §3, §9). It is all configuration precisely so that the answer to
/// "Route A or Route B?" and "is audio muxed or on a separate ALSA device?" does
/// not change any code.
///
/// Bound from configuration section <c>Capture</c>.
/// </summary>
public sealed class CaptureOptions
{
    public const string Section = "Capture";

    public string FfmpegPath { get; set; } = "ffmpeg";
    public string FfprobePath { get; set; } = "ffprobe";

    // ----- Video input -------------------------------------------------------

    /// <summary>
    /// ffmpeg input format. <c>v4l2</c> for Route A (Linux + em28xx), or
    /// <c>dshow</c> for the Route B Windows fallback.
    /// </summary>
    public string VideoInputFormat { get; set; } = "v4l2";

    public string VideoDevice { get; set; } = "/dev/video0";

    /// <summary>
    /// Pixel format off the dongle. yuyv422 is 4:2:2, which is what the analog
    /// path actually carries — do not let ffmpeg negotiate down to 4:2:0 here.
    /// </summary>
    public string PixelFormat { get; set; } = "yuyv422";

    /// <summary>720x576 for PAL, 720x480 for NTSC.</summary>
    public string VideoSize { get; set; } = "720x576";

    /// <summary>25 for PAL, 30000/1001 for NTSC.</summary>
    public string FrameRate { get; set; } = "25";

    /// <summary>
    /// Written to the Matroska track header on the master. FFV1 stores the frame
    /// exactly as captured, but without this the file carries no interlace
    /// signalling and a later tool will happily treat the fields as progressive —
    /// which is the one thing the build plan forbids (§10). "bb" is bottom-field-
    /// first, the normal case for PAL VHS. Set empty to let ffmpeg decide.
    /// </summary>
    public string MasterFieldOrder { get; set; } = "bb";

    /// <summary>
    /// V4L2 input index for S-Video. The build plan is explicit that S-Video is
    /// used rather than composite (§1); this is the index that selects it, and it
    /// is applied with v4l2-ctl before ffmpeg starts.
    /// </summary>
    public int V4l2InputIndex { get; set; } = 1;

    public string V4l2CtlPath { get; set; } = "v4l2-ctl";

    /// <summary>Set false if the device rejects explicit input selection.</summary>
    public bool SetV4l2InputBeforeCapture { get; set; } = true;

    // ----- Audio input -------------------------------------------------------

    /// <summary>
    /// ALSA/dshow device carrying the stereo pair. Empty means audio is muxed
    /// into the video device and ffmpeg should use a single input.
    ///
    /// On this dongle audio is expected to arrive on a *separate* ALSA device —
    /// that is the main integration risk on Route A (§3), and the reason for the
    /// explicit thread_queue_size on both inputs below.
    /// </summary>
    public string AudioDevice { get; set; } = "hw:1,0";

    public string AudioInputFormat { get; set; } = "alsa";

    public int AudioChannels { get; set; } = 2;

    public int AudioSampleRate { get; set; } = 48_000;

    /// <summary>
    /// Per-input packet queue for video, in <em>frames</em>. The build plan calls
    /// for this to be set explicitly on both inputs (§3), but the value matters:
    /// a raw 720x576 yuyv422 frame is ~830 KB, so 1024 would reserve close to a
    /// gigabyte of RAM for this queue alone. 64 frames is ~53 MB and is ample
    /// buffer for a 25 fps source.
    /// </summary>
    public int VideoThreadQueueSize { get; set; } = 64;

    /// <summary>
    /// Per-input packet queue for audio. Audio packets are tiny, so this can be
    /// generous — and it needs to be, because the audio device is separate and
    /// must not starve while the video input is being serviced.
    /// </summary>
    public int AudioThreadQueueSize { get; set; } = 512;

    // ----- Detectors (build plan §4 layer 2) ---------------------------------

    /// <summary>Black-run length in seconds before blackdetect reports.</summary>
    public double BlackDetectSeconds { get; set; } = 5;

    public double BlackDetectPixelThreshold { get; set; } = 0.10;

    /// <summary>
    /// freezedetect noise tolerance. Catches the static blue screen a deck shows
    /// past the end of the recording, which blackdetect misses entirely.
    /// </summary>
    public double FreezeDetectNoise { get; set; } = 0.003;

    public double FreezeDetectSeconds { get; set; } = 5;

    public double SilenceDetectDb { get; set; } = -50;

    public double SilenceDetectSeconds { get; set; } = 5;

    /// <summary>
    /// Detectors run on a downscaled, low-frame-rate tee — never on the archival
    /// stream (§4). This is that tee's size.
    /// </summary>
    public string MonitorSize { get; set; } = "360x288";

    public string MonitorFrameRate { get; set; } = "5";

    // ----- Live preview ------------------------------------------------------

    public bool EnableHlsPreview { get; set; } = true;

    public string PreviewSize { get; set; } = "480x360";

    public string PreviewFrameRate { get; set; } = "12.5";

    /// <summary>Directory the HLS segments are written to and served from.</summary>
    public string PreviewDirectory { get; set; } = "";

    public int PreviewSegmentSeconds { get; set; } = 2;

    /// <summary>Segments kept on disk. Small — this is a live monitor, not a DVR.</summary>
    public int PreviewSegmentCount { get; set; } = 6;

    // ----- Timeouts and limits ----------------------------------------------

    /// <summary>
    /// Layer 3, the unconditional backstop (§4). An E-180 in SP runs 180 minutes;
    /// 195 leaves margin for a long tape without letting a hung job run forever.
    /// </summary>
    public int MaxCaptureMinutes { get; set; } = 195;

    /// <summary>
    /// How long after a layer-2 detector agreement the capture keeps running
    /// before ending and flagging for review (§4 firing rule).
    /// </summary>
    public int SuspectedEndGraceSeconds { get; set; } = 60;

    /// <summary>Settle time after the deck reports lock, before trusting the signal.</summary>
    public int SignalSettleSeconds { get; set; } = 3;

    /// <summary>Grace period for ffmpeg to flush and close the container on stop.</summary>
    public int GracefulShutdownSeconds { get; set; } = 30;

    /// <summary>
    /// When true no ffmpeg process is launched. Lets the state machine, queue,
    /// API and UI run end to end on a machine with no capture hardware.
    /// </summary>
    public bool Simulate { get; set; }

    /// <summary>Wall-clock length of a simulated capture.</summary>
    public int SimulatedCaptureSeconds { get; set; } = 30;
}
