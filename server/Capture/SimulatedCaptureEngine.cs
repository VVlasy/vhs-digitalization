using Microsoft.Extensions.Options;
using Vhs.Api.Domain;

namespace Vhs.Api.Capture;

/// <summary>
/// A capture engine that writes a small placeholder file instead of driving a
/// dongle. Selected when <c>Capture:Simulate</c> is true.
///
/// This exists so the orchestrator, queue, API and UI can be developed and demoed
/// before phase 0 resolves the real capture path (§3, §7) — it is emphatically not
/// a substitute for that phase. Nothing it produces is a real master.
/// </summary>
public sealed class SimulatedCaptureEngine : ICaptureEngine
{
    private readonly CaptureOptions _options;
    private readonly ILogger<SimulatedCaptureEngine> _log;
    private readonly TimeProvider _time;

    public SimulatedCaptureEngine(
        IOptions<CaptureOptions> options,
        ILogger<SimulatedCaptureEngine> log,
        TimeProvider time)
    {
        _options = options.Value;
        _log = log;
        _time = time;
    }

    public Task PrepareDeviceAsync(CancellationToken ct)
    {
        _log.LogInformation("Simulated capture: pretending to select S-Video input");
        return Task.CompletedTask;
    }

    public Task<bool> HasSignalAsync(CancellationToken ct) => Task.FromResult(true);

    public async Task<ICaptureSession> StartAsync(
        DestinationProfile profile, string masterPath, string? previewPlaylist, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(masterPath)!);
        await File.WriteAllTextAsync(
            masterPath,
            $"simulated capture\nprofile={profile.Name}\nstarted={_time.GetUtcNow():O}\n",
            ct);

        return new SimulatedCaptureSession(
            TimeSpan.FromSeconds(_options.SimulatedCaptureSeconds), _time);
    }

    public async Task<string> WriteFrameMd5Async(string masterPath, string sidecarPath, CancellationToken ct)
    {
        // Must hash the file's *contents*, not its path: the checksum is taken in
        // staging and re-checked after the move, so a path-derived digest could
        // never match and would fail every job.
        var bytes = await File.ReadAllBytesAsync(masterPath, ct);
        var digest = Convert.ToHexString(
            System.Security.Cryptography.MD5.HashData(bytes)).ToLowerInvariant();

        await File.WriteAllTextAsync(sidecarPath, $"#simulated framemd5\n#digest {digest}\n", ct);
        return digest;
    }

    public async Task EncodeDerivativeAsync(
        DestinationProfile profile, string masterPath, string derivativePath,
        IProgress<FfmpegProgress>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(derivativePath)!);
        await File.WriteAllTextAsync(derivativePath, $"simulated derivative of {masterPath}\n", ct);
    }

    public Task<MediaProbe?> ProbeAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path)) return Task.FromResult<MediaProbe?>(null);

        var info = new FileInfo(path);
        return Task.FromResult<MediaProbe?>(new MediaProbe(
            TimeSpan.FromSeconds(_options.SimulatedCaptureSeconds),
            info.Length,
            "ffv1", 720, 576,
            // Reports as interlaced so the post-capture interlace assertion is
            // exercised in simulation rather than silently skipped.
            "bb"));
    }

    private sealed class SimulatedCaptureSession : ICaptureSession
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly TaskCompletionSource<CaptureExit> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TimeProvider _time;
        private long _frames;

        public event Action<FfmpegProgress>? ProgressReported;
        public event Action<DetectorSignal>? DetectorFired;
        public event Action<string>? LogLine;

        public FfmpegProgress LastProgress { get; private set; }
        public Task<CaptureExit> Completion => _completion.Task;

        public SimulatedCaptureSession(TimeSpan duration, TimeProvider time)
        {
            _time = time;
            _ = RunAsync(duration);
        }

        private async Task RunAsync(TimeSpan duration)
        {
            var started = _time.GetUtcNow();
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), _cts.Token);

                    var elapsed = _time.GetUtcNow() - started;
                    _frames += 25;
                    LastProgress = new FfmpegProgress(
                        _frames, 25, 0, 0, elapsed, _frames * 40_000, false);
                    ProgressReported?.Invoke(LastProgress);

                    // Near the end, emit the detector pattern a real tape end
                    // produces: video freezes and audio goes silent together.
                    if (elapsed >= duration)
                    {
                        var at = elapsed.TotalSeconds;
                        DetectorFired?.Invoke(new DetectorSignal(
                            DetectorKind.Freeze, true, at, null, "simulated freeze_start"));
                        DetectorFired?.Invoke(new DetectorSignal(
                            DetectorKind.Silence, true, at, null, "simulated silence_start"));
                        LogLine?.Invoke("simulated end of tape reached");
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Stopped by the orchestrator; that is a graceful end.
            }
        }

        public async Task StopAsync(CancellationToken ct)
        {
            _cts.Cancel();
            _completion.TrySetResult(new CaptureExit(255, true, null));
            await Completion;
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync(CancellationToken.None);
            _cts.Dispose();
        }
    }
}
