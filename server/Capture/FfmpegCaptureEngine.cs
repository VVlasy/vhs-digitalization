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
    private readonly ILogger<FfmpegCaptureEngine> _log;
    private readonly ILoggerFactory _loggerFactory;

    public FfmpegCaptureEngine(
        IOptions<CaptureOptions> options,
        ILogger<FfmpegCaptureEngine> log,
        ILoggerFactory loggerFactory)
    {
        _options = options.Value;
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
                $"--set-input={_options.V4l2InputIndex.ToString(CultureInfo.InvariantCulture)}",
            },
            ct);

        if (!result.Success)
            throw new CaptureToolException(
                $"Could not select input {_options.V4l2InputIndex} (S-Video) on " +
                $"{_options.VideoDevice}: {result.StdErr.Trim()}");

        _log.LogInformation(
            "Selected V4L2 input {Index} (S-Video) on {Device}",
            _options.V4l2InputIndex, _options.VideoDevice);
    }

    public async Task<bool> HasSignalAsync(CancellationToken ct)
    {
        // Grab a handful of frames rather than trusting a driver status flag: the
        // em28xx status reporting is inconsistent across revisions, and "did frames
        // actually arrive" is the question VERIFY_LOCK is really asking (§5).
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
