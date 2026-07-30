using System.Globalization;
using System.Text.RegularExpressions;
using Vhs.Api.Domain;

namespace Vhs.Api.Capture;

/// <summary>One start or end edge reported by a stream detector.</summary>
public readonly record struct DetectorSignal(
    DetectorKind Kind,
    bool Started,
    double? AtSeconds,
    double? DurationSeconds,
    string Raw);

/// <summary>
/// Parses the detector chatter ffmpeg writes to stderr. Three filters, three
/// slightly different output conventions, none of them machine-readable by design —
/// hence the tolerant patterns.
///
///   [blackdetect   @ …] black_start:12.5 black_end:20.3 black_duration:7.8
///   [freezedetect  @ …] lavfi.freezedetect.freeze_start: 12.5
///   [silencedetect @ …] silence_end: 20.3 | silence_duration: 7.8
/// </summary>
public static partial class FfmpegLogParser
{
    // Accepts "key:value" and "key: value", with or without the lavfi.<filter>.
    // prefix that freezedetect uses, and tolerates the "| key: value" continuation
    // silencedetect puts on its end line.
    [GeneratedRegex(
        @"(?:lavfi\.[a-z]+\.)?(?<name>black|freeze|silence)_(?<edge>start|end|duration)\s*:\s*(?<value>-?\d+(?:\.\d+)?)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DetectorPattern();

    /// <summary>
    /// Extracts every detector edge on a line. blackdetect emits start, end and
    /// duration together, so a single line can yield more than one signal.
    /// </summary>
    public static IEnumerable<DetectorSignal> Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) yield break;

        var matches = DetectorPattern().Matches(line);
        if (matches.Count == 0) yield break;

        // Collect the parts first: a duration belongs to the edge on the same line,
        // and blackdetect prints duration last.
        double? duration = null;
        foreach (Match m in matches)
        {
            if (!m.Groups["edge"].Value.Equals("duration", StringComparison.OrdinalIgnoreCase)) continue;
            if (TryParse(m.Groups["value"].Value, out var d)) duration = d;
        }

        foreach (Match m in matches)
        {
            var edge = m.Groups["edge"].Value;
            if (edge.Equals("duration", StringComparison.OrdinalIgnoreCase)) continue;

            var kind = m.Groups["name"].Value.ToLowerInvariant() switch
            {
                "black" => DetectorKind.Black,
                "freeze" => DetectorKind.Freeze,
                _ => DetectorKind.Silence,
            };

            var started = edge.Equals("start", StringComparison.OrdinalIgnoreCase);
            double? at = TryParse(m.Groups["value"].Value, out var v) ? v : null;

            // A duration only makes sense attached to the end edge.
            yield return new DetectorSignal(kind, started, at, started ? null : duration, line.Trim());
        }
    }

    /// <summary>
    /// True for stderr lines worth keeping in the audit log. ffmpeg is chatty at
    /// info level, and storing every line would bury the useful ones.
    /// </summary>
    public static bool IsNoteworthy(string line) =>
        !string.IsNullOrWhiteSpace(line)
        && (line.Contains("error", StringComparison.OrdinalIgnoreCase)
            || line.Contains("failed", StringComparison.OrdinalIgnoreCase)
            || line.Contains("Invalid", StringComparison.OrdinalIgnoreCase)
            || line.Contains("No such", StringComparison.OrdinalIgnoreCase)
            || line.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
            || line.Contains("Cannot open", StringComparison.OrdinalIgnoreCase)
            || line.Contains("Device or resource busy", StringComparison.OrdinalIgnoreCase)
            || line.Contains("buffer underflow", StringComparison.OrdinalIgnoreCase)
            || line.Contains("Past duration", StringComparison.OrdinalIgnoreCase));

    private static bool TryParse(string s, out double value) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
}
