using System.Diagnostics;

namespace Vhs.Api.Capture;

/// <summary>
/// A supervised ffmpeg capture process.
///
/// stdout carries the machine-readable <c>-progress</c> stream; stderr carries the
/// detector chatter. Both are consumed line by line and re-published as events, so
/// the orchestrator never has to know it is looking at a subprocess.
/// </summary>
public sealed class FfmpegCaptureSession : ICaptureSession
{
    private readonly Process _process;
    private readonly ILogger _log;
    private readonly TimeSpan _grace;
    private readonly TaskCompletionSource<CaptureExit> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly FfmpegProgressParser _progress = new();
    private readonly List<string> _recentErrors = new();
    private int _stopRequested;
    private bool _killed;

    public event Action<FfmpegProgress>? ProgressReported;
    public event Action<DetectorSignal>? DetectorFired;
    public event Action<string>? LogLine;

    public FfmpegProgress LastProgress { get; private set; }

    public Task<CaptureExit> Completion => _completion.Task;

    public FfmpegCaptureSession(
        string ffmpegPath, IReadOnlyList<string> args, TimeSpan gracefulShutdown, ILogger log)
    {
        _log = log;
        _grace = gracefulShutdown;

        var psi = new ProcessStartInfo(ffmpegPath)
        {
            // stdin stays open so a graceful "q" is possible.
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _process.OutputDataReceived += OnStdOut;
        _process.ErrorDataReceived += OnStdErr;
        _process.Exited += OnExited;

        _log.LogInformation("Starting ffmpeg: {Path} {Args}", ffmpegPath, string.Join(' ', args));

        try
        {
            _process.Start();
        }
        catch (Exception ex)
        {
            throw new CaptureToolException(
                $"Could not start ffmpeg at '{ffmpegPath}'. Is it installed in the image? ({ex.Message})", ex);
        }

        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    private void OnStdOut(object sender, DataReceivedEventArgs e)
    {
        if (e.Data is null) return;

        var snapshot = _progress.Feed(e.Data);
        if (snapshot is null) return;

        LastProgress = snapshot.Value;
        ProgressReported?.Invoke(snapshot.Value);
    }

    private void OnStdErr(object sender, DataReceivedEventArgs e)
    {
        if (e.Data is null) return;

        foreach (var signal in FfmpegLogParser.Parse(e.Data))
            DetectorFired?.Invoke(signal);

        if (FfmpegLogParser.IsNoteworthy(e.Data))
        {
            LogLine?.Invoke(e.Data);
            lock (_recentErrors)
            {
                // Keep a bounded tail so a failure can be explained without holding
                // three hours of ffmpeg output in memory.
                _recentErrors.Add(e.Data);
                if (_recentErrors.Count > 40) _recentErrors.RemoveAt(0);
            }
        }
    }

    private void OnExited(object? sender, EventArgs e)
    {
        var code = _process.ExitCode;

        // 0 is a clean end-of-input; 255 is ffmpeg's code after a "q" stop. Both are
        // graceful — the container was finalised. Anything else was not asked for.
        var graceful = !_killed && code is 0 or 255;

        string? error = null;
        if (!graceful)
        {
            lock (_recentErrors)
            {
                error = _recentErrors.Count > 0
                    ? string.Join(" | ", _recentErrors.TakeLast(5))
                    : $"ffmpeg exited with code {code}";
            }
        }

        _log.LogInformation(
            "ffmpeg exited: code={Code} graceful={Graceful} frames={Frames} drops={Drops} dups={Dups}",
            code, graceful, LastProgress.Frame, LastProgress.DropFrames, LastProgress.DupFrames);

        _completion.TrySetResult(new CaptureExit(code, graceful, error));
    }

    public async Task StopAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _stopRequested, 1) == 1)
        {
            await Completion;
            return;
        }

        if (_process.HasExited)
        {
            await Completion;
            return;
        }

        try
        {
            // "q" is ffmpeg's graceful quit: it stops reading input, flushes the
            // muxer and writes the Matroska cues. Losing this means losing the tape.
            await _process.StandardInput.WriteLineAsync("q");
            await _process.StandardInput.FlushAsync();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not write 'q' to ffmpeg stdin; will escalate to kill");
        }

        var finished = await Task.WhenAny(Completion, Task.Delay(_grace, ct)) == (Task)Completion;
        if (finished) return;

        _log.LogError(
            "ffmpeg did not exit within {Grace}s of a graceful stop; killing. " +
            "The master may be truncated.", _grace.TotalSeconds);

        _killed = true;
        ProcessRunner.TryKill(_process);
        await Completion;
    }

    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited)
        {
            try { await StopAsync(CancellationToken.None); }
            catch { /* disposal must not throw */ }
        }

        _process.OutputDataReceived -= OnStdOut;
        _process.ErrorDataReceived -= OnStdErr;
        _process.Exited -= OnExited;
        _process.Dispose();
    }
}
