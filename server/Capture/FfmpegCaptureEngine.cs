using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Vhs.Api.Domain;

namespace Vhs.Api.Capture;

/// <summary>
/// The real capture engine: ffmpeg, ffprobe and v4l2-ctl. Everything the build plan
/// says not to reimplement in C# lives behind this class as a command line (§6).
/// </summary>
public sealed class FfmpegCaptureEngine : ICaptureEngine
{
    private readonly CaptureOptions _options;
    private readonly CaptureInputState _input;
    private readonly ILogger<FfmpegCaptureEngine> _log;
    private readonly ILoggerFactory _loggerFactory;

    public FfmpegCaptureEngine(
        IOptions<CaptureOptions> options,
        CaptureInputState input,
        ILogger<FfmpegCaptureEngine> log,
        ILoggerFactory loggerFactory)
    {
        _options = options.Value;
        _input = input;
        _log = log;
        _loggerFactory = loggerFactory;
    }

    public async Task PrepareDeviceAsync(CancellationToken ct)
    {
        if (!_options.SetV4l2InputBeforeCapture || _options.VideoInputFormat != "v4l2")
            return;

        var result = await ProcessRunner.RunAsync(
            _options.V4l2CtlPath,
            new[]
            {
                "-d", _options.VideoDevice,
                $"--set-input={_input.Current.ToString(CultureInfo.InvariantCulture)}",
            },
            ct);

        if (!result.Success)
            throw new CaptureToolException(
                $"Could not select input {_input.Current} on " +
                $"{_options.VideoDevice}: {result.StdErr.Trim()}");

        _log.LogInformation(
            "Selected V4L2 input {Index} on {Device}",
            _input.Current, _options.VideoDevice);
    }

    public async Task<bool> HasSignalAsync(CancellationToken ct)
    {
        // Ask the driver first. A frame grab cannot answer this question: with no
        // sync lock the decoder still produces frames — flat grey ones — so ffmpeg
        // exits successfully and VERIFY_LOCK would pass with nothing connected,
        // which is precisely the failure it exists to catch (§5).
        if (_options.VideoInputFormat == "v4l2")
        {
            var reported = await ReadV4l2SignalAsync(ct);
            if (reported is not null)
            {
                if (reported == false)
                    _log.LogInformation("Capture device reports no signal on input {Index}",
                        _input.Current);
                return reported.Value;
            }
        }

        // Fall back to a frame grab only when the driver will not say — better
        // than nothing, but it only proves the device opens.
        var args = new List<string>
        {
            "-hide_banner", "-nostdin", "-loglevel", "error",
            "-f", _options.VideoInputFormat,
        };
        if (_options.VideoInputFormat == "v4l2")
            args.AddRange(new[] { "-input_format", _options.PixelFormat });
        args.AddRange(new[]
        {
            "-video_size", _options.VideoSize,
            "-framerate", _options.FrameRate,
            "-i", _options.VideoDevice,
            "-frames:v", "10",
            "-f", "null", "-",
        });

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        try
        {
            var result = await ProcessRunner.RunAsync(_options.FfmpegPath, args, timeout.Token);
            if (result.Success) return true;

            _log.LogWarning("Signal probe failed: {Error}", result.StdErr.Trim());
            return false;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Signal probe could not run");
            return false;
        }
    }

    /// <summary>
    /// Reads the current input's signal status from the driver. Returns null when
    /// it cannot be determined, which the caller treats as "ask something else"
    /// rather than as "no signal".
    /// </summary>
    private async Task<bool?> ReadV4l2SignalAsync(CancellationToken ct)
    {
        try
        {
            // --get-input is a query, not an exclusive operation, so this works
            // while the idle preview or a capture holds the device open.
            var result = await ProcessRunner.RunAsync(
                _options.V4l2CtlPath,
                new[] { "-d", _options.VideoDevice, "--get-input" },
                ct);

            return result.Success ? ParseV4l2SignalStatus(result.StdOut) : null;
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Could not read V4L2 input status");
            return null;
        }
    }

    /// <summary>
    /// Parses <c>v4l2-ctl --get-input</c>, e.g.
    /// <c>Video input : 0 (Composite1: no signal, no hsync lock)</c> or
    /// <c>Video input : 1 (S-Video: ok)</c>.
    /// </summary>
    internal static bool? ParseV4l2SignalStatus(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;

        var open = output.IndexOf('(');
        var close = output.LastIndexOf(')');
        if (open < 0 || close <= open) return null;

        // Only the parenthetical carries the status; the input's *name* must not
        // be searched, or an input called "No Signal Input" would read as a verdict.
        var inside = output[(open + 1)..close];
        var colon = inside.IndexOf(':');
        var status = (colon >= 0 ? inside[(colon + 1)..] : inside).Trim();

        if (status.Length == 0) return null;

        // Any explicit negative wins: the driver lists several, comma-separated.
        if (status.Contains("no signal", StringComparison.OrdinalIgnoreCase)
            || status.Contains("no sync", StringComparison.OrdinalIgnoreCase)
            || status.Contains("no hsync", StringComparison.OrdinalIgnoreCase)
            || status.Contains("no h-sync", StringComparison.OrdinalIgnoreCase)
            || status.Contains("no vsync", StringComparison.OrdinalIgnoreCase)
            || status.Contains("no lock", StringComparison.OrdinalIgnoreCase)
            || status.Contains("no power", StringComparison.OrdinalIgnoreCase))
            return false;

        if (status.Equals("ok", StringComparison.OrdinalIgnoreCase)) return true;

        // Unrecognised wording — say nothing rather than guess either way.
        return null;
    }

    public Task<ICaptureSession> StartAsync(
        DestinationProfile profile,
        string masterPath,
        string? previewPlaylist,
        CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(masterPath)!);
        if (previewPlaylist is not null)
            Directory.CreateDirectory(Path.GetDirectoryName(previewPlaylist)!);

        var args = FfmpegArgs.BuildCapture(_options, profile, masterPath, previewPlaylist);

        ICaptureSession session = new FfmpegCaptureSession(
            _options.FfmpegPath,
            args,
            TimeSpan.FromSeconds(_options.GracefulShutdownSeconds),
            _loggerFactory.CreateLogger<FfmpegCaptureSession>());

        return Task.FromResult(session);
    }

    public async Task<string> WriteFrameMd5Async(string masterPath, string sidecarPath, CancellationToken ct)
    {
        var result = await ProcessRunner.RunAsync(
            _options.FfmpegPath, FfmpegArgs.BuildFrameMd5(masterPath, sidecarPath), ct);

        if (!result.Success)
            throw new CaptureToolException(
                $"framemd5 failed for '{masterPath}': {result.StdErr.Trim()}");

        // The sidecar is the per-frame record; this digest over it is the single
        // value stored on the job, so a later re-verify is one comparison.
        await using var stream = File.OpenRead(sidecarPath);
        var hash = await MD5.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public async Task EncodeDerivativeAsync(
        DestinationProfile profile,
        string masterPath,
        string derivativePath,
        IProgress<FfmpegProgress>? progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(derivativePath)!);

        var parser = new FfmpegProgressParser();
        var result = await ProcessRunner.RunAsync(
            _options.FfmpegPath,
            FfmpegArgs.BuildDerivative(profile, masterPath, derivativePath),
            ct,
            onStdOutLine: line =>
            {
                var snapshot = parser.Feed(line);
                if (snapshot is not null) progress?.Report(snapshot.Value);
            });

        if (!result.Success)
            throw new CaptureToolException(
                $"Derivative encode failed for '{masterPath}': {result.StdErr.Trim()}");
    }

    public async Task<MediaProbe?> ProbeAsync(string path, CancellationToken ct)
    {
        var result = await ProcessRunner.RunAsync(
            _options.FfprobePath, FfmpegArgs.BuildVerifyProbe(path), ct);

        if (!result.Success) return null;

        try
        {
            return ParseProbe(result.StdOut);
        }
        catch (JsonException ex)
        {
            _log.LogWarning(ex, "Could not parse ffprobe output for {Path}", path);
            return null;
        }
    }

    internal static MediaProbe? ParseProbe(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var duration = TimeSpan.Zero;
        long size = 0;

        if (root.TryGetProperty("format", out var format))
        {
            if (format.TryGetProperty("duration", out var d)
                && double.TryParse(d.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var secs))
                duration = TimeSpan.FromSeconds(secs);

            if (format.TryGetProperty("size", out var s) && long.TryParse(s.GetString(), out var bytes))
                size = bytes;
        }

        if (!root.TryGetProperty("streams", out var streams)) return null;

        foreach (var stream in streams.EnumerateArray())
        {
            // The first stream carrying dimensions is the video stream.
            if (!stream.TryGetProperty("width", out var w)) continue;

            return new MediaProbe(
                duration,
                size,
                stream.TryGetProperty("codec_name", out var c) ? c.GetString() ?? "" : "",
                w.GetInt32(),
                stream.TryGetProperty("height", out var h) ? h.GetInt32() : 0,
                stream.TryGetProperty("field_order", out var f) ? f.GetString() ?? "" : "");
        }

        return null;
    }
}
