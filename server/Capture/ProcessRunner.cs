using System.Diagnostics;
using System.Text;

namespace Vhs.Api.Capture;

public readonly record struct ProcessResult(int ExitCode, string StdOut, string StdErr)
{
    public bool Success => ExitCode == 0;
}

/// <summary>Runs short-lived child processes to completion and collects their output.</summary>
public static class ProcessRunner
{
    /// <summary>
    /// Runs <paramref name="fileName"/> and waits. Intended for the bounded jobs
    /// (v4l2-ctl, ffprobe, framemd5); long-running capture uses
    /// <see cref="FfmpegCaptureSession"/> instead, which streams its output.
    /// </summary>
    public static async Task<ProcessResult> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        CancellationToken ct,
        Action<string>? onStdOutLine = null)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in arguments) psi.ArgumentList.Add(a);

        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            stdout.AppendLine(e.Data);
            onStdOutLine?.Invoke(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null) stderr.AppendLine(e.Data);
        };
        process.Exited += (_, _) => done.TrySetResult();

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            throw new CaptureToolException(
                $"Could not start '{fileName}'. Is it installed and on PATH? ({ex.Message})", ex);
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using (ct.Register(() => TryKill(process)))
        {
            await done.Task;
        }

        // Give the async readers a moment to drain before reading the buffers.
        await Task.Yield();

        return new ProcessResult(process.ExitCode, stdout.ToString(), stderr.ToString());
    }

    internal static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Racing a normal exit is expected and harmless.
        }
    }
}

public sealed class CaptureToolException : Exception
{
    public CaptureToolException(string message, Exception? inner = null) : base(message, inner) { }
}
