using System.Text;
using Vhs.Api.Domain;

namespace Vhs.Api.Storage;

/// <summary>Result of resolving a destination path for a job.</summary>
/// <param name="Path">Absolute path that is safe to write.</param>
/// <param name="Collided">
/// True when the templated name was already taken and a <c>_002</c>-style suffix
/// was appended. The caller must surface this as a warning — a collision means
/// two tapes resolved to the same name, which is usually a labelling mistake.
/// </param>
public readonly record struct ResolvedPath(string Path, bool Collided);

/// <summary>
/// Turns a <see cref="DestinationProfile.PathTemplate"/> into a real filesystem
/// path. Two non-negotiables live here: every path segment is sanitised, and a
/// job never overwrites an existing file (build plan §6, §10).
/// </summary>
public static class OutputPathResolver
{
    // Windows-illegal set is a superset of the POSIX one, so using it everywhere
    // keeps names portable between a dev box and the Linux capture node.
    private static readonly char[] Illegal =
        Path.GetInvalidFileNameChars().Concat(new[] { '<', '>', ':', '"', '|', '?', '*', '\\', '/' })
            .Distinct().ToArray();

    // Reserved DOS device names. A tape labelled "CON" would otherwise produce
    // an unwritable path on Windows and a confusing one on Linux.
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// Renders <paramref name="profile"/>'s template for <paramref name="tape"/>
    /// and returns a path that does not yet exist.
    /// </summary>
    /// <param name="exists">
    /// File-existence probe, injected so the collision logic is testable without
    /// touching a disk.
    /// </param>
    public static ResolvedPath Resolve(
        DestinationProfile profile,
        Tape tape,
        int jobId,
        DateTimeOffset now,
        Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;

        var rendered = RenderTemplate(profile.PathTemplate, tape, jobId, now);

        // Split on both separators: templates are authored with '/' but may be
        // edited on Windows.
        var segments = rendered
            .Split('/', '\\')
            .Select(Sanitise)
            .Where(s => s.Length > 0)
            .ToArray();

        if (segments.Length == 0)
            segments = new[] { $"tape_{tape.Id}_job_{jobId}.{profile.Container}" };

        // Force the configured container extension so a mistyped template can't
        // produce an FFV1 stream in a .mp4 wrapper.
        var last = segments[^1];
        var wanted = "." + profile.Container.TrimStart('.');
        if (!last.EndsWith(wanted, StringComparison.OrdinalIgnoreCase))
            segments[^1] = Path.GetFileNameWithoutExtension(last) + wanted;

        var full = Path.GetFullPath(Path.Combine(
            new[] { profile.RootPath.Length == 0 ? "." : profile.RootPath }.Concat(segments).ToArray()));

        if (!exists(full)) return new ResolvedPath(full, false);

        // Collide to _002, _003, ... rather than overwriting (§6).
        var dir = Path.GetDirectoryName(full) ?? ".";
        var stem = Path.GetFileNameWithoutExtension(full);
        var ext = Path.GetExtension(full);

        for (var n = 2; n < 1000; n++)
        {
            var candidate = Path.Combine(dir, $"{stem}_{n:D3}{ext}");
            if (!exists(candidate)) return new ResolvedPath(candidate, true);
        }

        throw new InvalidOperationException(
            $"Refusing to write: 999 colliding names already exist for '{stem}{ext}' in '{dir}'.");
    }

    /// <summary>Swaps a resolved master path for a sibling with a different suffix/extension.</summary>
    public static string SiblingPath(string masterPath, string suffix, string extension)
    {
        var dir = Path.GetDirectoryName(masterPath) ?? ".";
        var stem = Path.GetFileNameWithoutExtension(masterPath);
        return Path.Combine(dir, stem + suffix + extension);
    }

    internal static string RenderTemplate(string template, Tape tape, int jobId, DateTimeOffset now)
    {
        var sb = new StringBuilder(template);
        sb.Replace("{Collection}", tape.Collection);
        sb.Replace("{TapeId}", tape.Id.ToString("D4"));
        sb.Replace("{Label}", tape.Label);
        sb.Replace("{JobId}", jobId.ToString("D5"));
        sb.Replace("{Date}", now.ToString("yyyy-MM-dd"));
        sb.Replace("{Time}", now.ToString("HHmmss"));
        return sb.ToString();
    }

    /// <summary>
    /// Makes one path segment safe: strips illegal characters, collapses
    /// whitespace, refuses "." / ".." (path traversal via a tape label), and
    /// escapes reserved device names.
    /// </summary>
    internal static string Sanitise(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment)) return "";

        var sb = new StringBuilder(segment.Length);
        foreach (var ch in segment)
        {
            if (char.IsControl(ch)) continue;
            sb.Append(Illegal.Contains(ch) ? '_' : ch);
        }

        // Collapse runs of whitespace/underscore, then trim characters that are
        // legal mid-name but problematic at the edges.
        var cleaned = sb.ToString().Trim().Trim('.', ' ');
        while (cleaned.Contains("__")) cleaned = cleaned.Replace("__", "_");

        if (cleaned.Length == 0) return "";
        if (cleaned is "." or "..") return "";

        var stem = Path.GetFileNameWithoutExtension(cleaned);
        if (ReservedNames.Contains(stem)) cleaned = "_" + cleaned;

        // Leave headroom for the _NNN collision suffix within the common 255-byte limit.
        return cleaned.Length > 180 ? cleaned[..180] : cleaned;
    }
}
