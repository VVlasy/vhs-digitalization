using System.Diagnostics;
using Microsoft.Extensions.Options;

namespace Vhs.Api.Capture;

/// <summary>
/// Keeps a live HLS view of the capture device whenever no job is capturing, so
/// the UI always has something to show. Nothing it produces is archived.
///
/// V4L2 gives exclusive access to the device, so this and a capture can never run
/// at once. The queue takes a lease around every job — see
/// <see cref="SuspendAsync"/> — and this service stays out of the way until the
/// job is finished.
/// </summary>
public sealed class IdlePreviewService : BackgroundService
{
    private readonly CaptureOptions _options;
    private readonly CaptureInputState _input;
    private readonly ILogger<IdlePreviewService> _log;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _process;
    private int _suspendDepth;
    private bool _lastAttemptFailed;

    public IdlePreviewService(
        IOptions<CaptureOptions> options,
        CaptureInputState input,
        ILogger<IdlePreviewService> log)
    {
        _options = options.Value;
        _input = input;
        _log = log;
    }

    /// <summary>True while the idle monitor is actually streaming.</summary>
    public bool IsStreaming
    {
        get
        {
            var process = _process;
            return process is { HasExited: false };
        }
    }

    public bool IsSuspended => Volatile.Read(ref _suspendDepth) > 0;

    /// <summary>
    /// False when there is nothing to monitor — preview turned off, or a
    /// simulated capture engine with no device behind it.
    /// </summary>
    public bool IsEnabled => _options.EnableHlsPreview && !_options.Simulate;

    /// <summary>
    /// Releases the capture device and blocks the monitor from restarting until
    /// <see cref="Resume"/>. Returns once the device is genuinely free, so a
    /// caller can open it immediately afterwards.
    /// </summary>
    public async Task SuspendAsync(CancellationToken ct = default)
    {
        Interlocked.Increment(ref _suspendDepth);

        await _gate.WaitAsync(ct);
        try
        {
            await StopAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Resume()
    {
        if (Interlocked.Decrement(ref _suspendDepth) < 0)
        {
            // Defensive: a stray Resume must not leave the counter negative, or
            // the monitor would never start again.
            Interlocked.Exchange(ref _suspendDepth, 0);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        if (_options.Simulate || !_options.EnableHlsPreview)
        {
            _log.LogInformation(
                "Idle preview disabled ({Reason})",
                _options.Simulate ? "capture is simulated" : "HLS preview is off");
            return;
        }

        var playlist = Path.Combine(_options.PreviewDirectory, "stream.m3u8");
        Directory.CreateDirectory(_options.PreviewDirectory);

        while (!stopping.IsCancellationRequested)
        {
            try
            {
                if (!IsSuspended && !IsStreaming)
                    await StartAsync(playlist);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Idle preview could not start");
            }

            // Poll rather than react: ffmpeg exiting, a job taking the device and
            // a device disappearing all look the same from here, and a few
            // seconds of latency on a monitor costs nothing. Back off after a
            // failure so a missing device does not spin.
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(_lastAttemptFailed ? 15 : 5), stopping);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        await _gate.WaitAsync(CancellationToken.None);
        try { await StopAsync(); }
        finally { _gate.Release(); }
    }

    private async Task StartAsync(string playlist)
    {
        await _gate.WaitAsync();
        try
        {
            if (IsSuspended || IsStreaming) return;

            // Select the operator's chosen input before monitoring, so the monitor
            // and a capture always look at the same thing.
            if (_options.SetV4l2InputBeforeCapture && _options.VideoInputFormat == "v4l2")
            {
                try
                {
                    await ProcessRunner.RunAsync(
                        _options.V4l2CtlPath,
                        new[] { "-d", _options.VideoDevice, $"--set-input={_input.Current}" },
                        CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _log.LogDebug(ex, "Could not set the V4L2 input for the idle preview");
                }
            }

            var psi = new ProcessStartInfo(_options.FfmpegPath)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in FfmpegArgs.BuildIdlePreview(_options, playlist)) psi.ArgumentList.Add(a);

            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            // Give it a moment to fail: a busy or missing device exits almost
            // immediately, and reporting "streaming" in that case would be a lie.
            await Task.Delay(TimeSpan.FromMilliseconds(800));

            if (process.HasExited)
            {
                if (!_lastAttemptFailed)
                    _log.LogWarning(
                        "Idle preview exited immediately (code {Code}). The device may be busy " +
                        "or absent; will keep retrying quietly.", process.ExitCode);

                _lastAttemptFailed = true;
                process.Dispose();
                return;
            }

            _process = process;
            if (_lastAttemptFailed) _log.LogInformation("Idle preview recovered");
            _lastAttemptFailed = false;
            _log.LogInformation("Idle preview streaming from {Device}", _options.VideoDevice);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StopAsync()
    {
        var process = _process;
        _process = null;
        if (process is null) return;

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                // Killing is fine here — there is no container to finalise, and
                // waiting matters only so the device handle is actually released
                // before a capture tries to open it.
                await process.WaitForExitAsync();
            }
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Error stopping the idle preview");
        }
        finally
        {
            process.Dispose();
            _log.LogInformation("Idle preview stopped; capture device released");
        }
    }

    public override void Dispose()
    {
        _gate.Dispose();
        base.Dispose();
    }
}
