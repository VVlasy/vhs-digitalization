using System.Globalization;

namespace Vhs.Api.Capture;

/// <summary>A snapshot from ffmpeg's <c>-progress</c> stream.</summary>
public readonly record struct FfmpegProgress(
    long Frame,
    double Fps,
    int DropFrames,
    int DupFrames,
    TimeSpan OutTime,
    long TotalSizeBytes,
    bool Ended);

/// <summary>
/// Accumulates ffmpeg's <c>-progress pipe:1</c> output. It arrives as one
/// <c>key=value</c> per line, terminated by <c>progress=continue</c> (or
/// <c>progress=end</c> for the final block).
///
/// This is used in preference to scraping the human-readable stats line because
/// drop and dup counts are what actually matter here: duplicated frames are the
/// classic symptom of unstable VHS sync reaching a dongle with no TBC (§9 q3),
/// and they are not reliably visible in the stats line at all.
/// </summary>
public sealed class FfmpegProgressParser
{
    private long _frame;
    private double _fps;
    private int _drop;
    private int _dup;
    private TimeSpan _outTime;
    private long _size;

    /// <summary>
    /// Feeds one line. Returns a snapshot when the line closed a progress block,
    /// otherwise null.
    /// </summary>
    public FfmpegProgress? Feed(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;

        var split = line.IndexOf('=');
        if (split <= 0) return null;

        var key = line[..split].Trim();
        var value = line[(split + 1)..].Trim();

        switch (key)
        {
            case "frame":
                if (long.TryParse(value, out var f)) _frame = f;
                break;

            case "fps":
                if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var fps))
                    _fps = fps;
                break;

            case "drop_frames":
                if (int.TryParse(value, out var d)) _drop = d;
                break;

            case "dup_frames":
                if (int.TryParse(value, out var dup)) _dup = dup;
                break;

            case "total_size":
                if (long.TryParse(value, out var sz)) _size = sz;
                break;

            case "out_time_us":
            case "out_time_ms":
                // Despite the name, ffmpeg reports out_time_ms in microseconds.
                if (long.TryParse(value, out var us) && us >= 0)
                    _outTime = TimeSpan.FromMilliseconds(us / 1000.0);
                break;

            case "progress":
                return new FfmpegProgress(
                    _frame, _fps, _drop, _dup, _outTime, _size,
                    Ended: value.Equals("end", StringComparison.OrdinalIgnoreCase));
        }

        return null;
    }
}
