using System.Globalization;
using System.Text;
using Vhs.Api.Domain;

namespace Vhs.Api.Capture;

/// <summary>
/// Builds the ffmpeg command lines. This is the only place that knows the shape of
/// the capture graph, and it exists so the graph is reviewable and testable without
/// hardware.
///
/// The graph is one ffmpeg process with three outputs off a single capture:
///
///   input 0 (video) ──split──┬─► [master]  FFV1/MKV, interlaced, untouched
///                            ├─► [monitor] downscaled ─► black/freeze detectors
///                            └─► [preview] downscaled ─► HLS for the browser
///   input 1 (audio) ─asplit──┬─► master (FLAC)
///                            ├─► silencedetect
///                            └─► preview (AAC)
///
/// The detectors and the preview never touch the archival stream (§4).
/// </summary>
public static class FfmpegArgs
{
    /// <summary>
    /// Full argument list for a capture run.
    /// </summary>
    /// <param name="masterPath">Absolute path of the FFV1/MKV master.</param>
    /// <param name="previewPlaylist">
    /// Absolute path of the HLS playlist, or null to omit the preview output.
    /// </param>
    public static List<string> BuildCapture(
        CaptureOptions capture,
        DestinationProfile profile,
        string masterPath,
        string? previewPlaylist)
    {
        var muxedAudio = string.IsNullOrWhiteSpace(capture.AudioDevice);
        var withPreview = previewPlaylist is not null && capture.EnableHlsPreview;

        var args = new List<string>
        {
            "-hide_banner",
            // Deliberately NOT -nostdin: stdin is redirected to a pipe we own, and
            // writing "q" to it is the only way to stop ffmpeg such that it flushes
            // and finalises the Matroska container. Killing the process instead
            // leaves a truncated master, which for a one-shot capture off a
            // degrading tape means re-running the whole tape.
            // Detector filters report at info level. Lower than this and layer 2
            // goes silent without any error to show for it.
            "-loglevel", "info",
            // Machine-readable progress on stdout, so frame/drop/dup counts do not
            // have to be scraped out of the human-readable stats line.
            "-progress", "pipe:1",
            "-nostats",
        };

        // ----- video input -----
        args.AddRange(new[] { "-f", capture.VideoInputFormat });
        if (capture.VideoInputFormat == "v4l2")
            args.AddRange(new[] { "-input_format", capture.PixelFormat });
        args.AddRange(new[] { "-video_size", capture.VideoSize });
        args.AddRange(new[] { "-framerate", capture.FrameRate });
        args.AddRange(new[] { "-thread_queue_size", capture.VideoThreadQueueSize.ToString(CultureInfo.InvariantCulture) });
        args.AddRange(new[] { "-i", capture.VideoDevice });

        // ----- audio input (separate device unless muxed) -----
        if (!muxedAudio)
        {
            args.AddRange(new[] { "-f", capture.AudioInputFormat });
            args.AddRange(new[] { "-ac", capture.AudioChannels.ToString(CultureInfo.InvariantCulture) });
            args.AddRange(new[] { "-ar", capture.AudioSampleRate.ToString(CultureInfo.InvariantCulture) });
            args.AddRange(new[] { "-thread_queue_size", capture.AudioThreadQueueSize.ToString(CultureInfo.InvariantCulture) });
            args.AddRange(new[] { "-i", capture.AudioDevice });
        }

        var audioIn = muxedAudio ? "0:a" : "1:a";
        args.AddRange(new[] { "-filter_complex", BuildFilterGraph(capture, audioIn, withPreview) });

        // ----- output 1: the master. Interlaced, no filters, nothing lossy. -----
        args.AddRange(new[] { "-map", "[vmaster]", "-map", "[amaster]" });
        args.AddRange(Tokenize(profile.MasterCodecArgs));
        if (!string.IsNullOrWhiteSpace(capture.MasterFieldOrder))
            args.AddRange(new[] { "-field_order", capture.MasterFieldOrder });
        args.AddRange(new[] { "-f", "matroska", masterPath });

        // ----- output 2: detector sink. Discards frames; we only want the log. -----
        args.AddRange(new[] { "-map", "[vmon]", "-map", "[amon]", "-f", "null", "-" });

        // ----- output 3: HLS preview -----
        if (withPreview)
        {
            args.AddRange(new[] { "-map", "[vprev]", "-map", "[aprev]" });
            args.AddRange(new[]
            {
                "-c:v", "libx264", "-preset", "veryfast", "-tune", "zerolatency",
                "-pix_fmt", "yuv420p", "-g", "25", "-b:v", "800k",
                "-c:a", "aac", "-b:a", "96k",
                "-f", "hls",
                "-hls_time", capture.PreviewSegmentSeconds.ToString(CultureInfo.InvariantCulture),
                "-hls_list_size", capture.PreviewSegmentCount.ToString(CultureInfo.InvariantCulture),
                // delete_segments keeps the directory bounded over a 3-hour tape;
                // without it a single capture leaves thousands of .ts files behind.
                "-hls_flags", "delete_segments+omit_endlist+independent_segments",
                previewPlaylist!,
            });
        }

        return args;
    }

    internal static string BuildFilterGraph(CaptureOptions o, string audioIn, bool withPreview)
    {
        var inv = CultureInfo.InvariantCulture;
        var (mw, mh) = ParseSize(o.MonitorSize);
        var sb = new StringBuilder();

        // Video: one split feeding master, detectors and (optionally) preview.
        sb.Append("[0:v]split=").Append(withPreview ? 3 : 2)
          .Append("[vmaster][vmon_raw]");
        if (withPreview) sb.Append("[vprev_raw]");
        sb.Append(';');

        // Detector branch. Downscale and drop the frame rate first — running
        // freezedetect at full PAL resolution costs far more CPU than the signal
        // is worth, and the whole point is to stay out of the archival stream's way.
        sb.Append("[vmon_raw]scale=").Append(mw).Append(':').Append(mh)
          .Append(",fps=").Append(o.MonitorFrameRate)
          .Append(",blackdetect=d=").Append(o.BlackDetectSeconds.ToString(inv))
          .Append(":pix_th=").Append(o.BlackDetectPixelThreshold.ToString(inv))
          .Append(",freezedetect=n=").Append(o.FreezeDetectNoise.ToString(inv))
          .Append(":d=").Append(o.FreezeDetectSeconds.ToString(inv))
          .Append("[vmon];");

        if (withPreview)
        {
            var (pw, ph) = ParseSize(o.PreviewSize);
            sb.Append("[vprev_raw]scale=").Append(pw).Append(':').Append(ph)
              .Append(",fps=").Append(o.PreviewFrameRate)
              // The preview is the one place deinterlacing is fine: it is a
              // monitor, never an archival artefact.
              .Append(",bwdif=mode=send_frame")
              .Append("[vprev];");
        }

        // Audio: master, detector and preview branches.
        sb.Append('[').Append(audioIn).Append(']')
          .Append("asplit=").Append(withPreview ? 3 : 2)
          .Append("[amaster][amon_raw]");
        if (withPreview) sb.Append("[aprev]");
        sb.Append(';');

        sb.Append("[amon_raw]silencedetect=n=").Append(o.SilenceDetectDb.ToString(inv))
          .Append("dB:d=").Append(o.SilenceDetectSeconds.ToString(inv))
          .Append("[amon]");

        return sb.ToString();
    }

    /// <summary>
    /// A standalone HLS monitor of the capture device, for when no job is running.
    ///
    /// Nothing is archived here — it exists so the device can be watched while
    /// lining up the deck, checking the S-Video lead or confirming the audio path,
    /// which is most of what phase 0 involves. V4L2 gives exclusive access, so
    /// this must be stopped before a capture can open the device.
    /// </summary>
    public static List<string> BuildIdlePreview(CaptureOptions o, string playlistPath)
    {
        var muxedAudio = string.IsNullOrWhiteSpace(o.AudioDevice);
        var (pw, ph) = ParseSize(o.PreviewSize);
        var inv = CultureInfo.InvariantCulture;

        var args = new List<string>
        {
            "-hide_banner", "-nostdin", "-loglevel", "error",
            "-f", o.VideoInputFormat,
        };
        if (o.VideoInputFormat == "v4l2")
            args.AddRange(new[] { "-input_format", o.PixelFormat });
        args.AddRange(new[]
        {
            "-video_size", o.VideoSize,
            "-framerate", o.FrameRate,
            "-thread_queue_size", o.VideoThreadQueueSize.ToString(inv),
            "-i", o.VideoDevice,
        });

        if (!muxedAudio)
            args.AddRange(new[]
            {
                "-f", o.AudioInputFormat,
                "-ac", o.AudioChannels.ToString(inv),
                "-ar", o.AudioSampleRate.ToString(inv),
                "-thread_queue_size", o.AudioThreadQueueSize.ToString(inv),
                "-i", o.AudioDevice,
            });

        args.AddRange(new[]
        {
            // Deinterlaced, because this is a monitor and interlaced fields look
            // like combing on a progressive display. Nothing here is archival.
            "-vf", $"bwdif=mode=send_frame,scale={pw}:{ph},fps={o.PreviewFrameRate}",
            "-c:v", "libx264", "-preset", "veryfast", "-tune", "zerolatency",
            "-pix_fmt", "yuv420p", "-g", "25", "-b:v", "800k",
            "-c:a", "aac", "-b:a", "96k",
            "-f", "hls",
            "-hls_time", o.PreviewSegmentSeconds.ToString(inv),
            "-hls_list_size", o.PreviewSegmentCount.ToString(inv),
            "-hls_flags", "delete_segments+omit_endlist+independent_segments",
            playlistPath,
        });

        return args;
    }

    /// <summary>
    /// Per-frame MD5 sidecar for the master. This is what makes bit rot on the NAS
    /// detectable at frame granularity rather than "the file changed" (§6, §10).
    /// </summary>
    public static List<string> BuildFrameMd5(string masterPath, string outputPath) => new()
    {
        "-hide_banner", "-nostdin", "-loglevel", "error",
        "-i", masterPath,
        "-map", "0",
        "-f", "framemd5",
        "-y", outputPath,
    };

    /// <summary>
    /// The AV1 derivative. Deinterlacing lives here and only here — it is
    /// irreversible, so it never touches the master (§2.2).
    /// </summary>
    public static List<string> BuildDerivative(
        DestinationProfile profile, string masterPath, string outputPath)
    {
        var args = new List<string>
        {
            "-hide_banner", "-nostdin", "-loglevel", "error",
            "-progress", "pipe:1", "-nostats",
            "-i", masterPath,
        };
        args.AddRange(Tokenize(profile.DerivativeCodecArgs));
        args.AddRange(new[] { "-y", outputPath });
        return args;
    }

    /// <summary>Reads back a written file to confirm it decodes and is non-empty.</summary>
    public static List<string> BuildVerifyProbe(string path) => new()
    {
        "-v", "error",
        "-show_entries", "format=duration,size",
        "-show_entries", "stream=codec_name,width,height,field_order",
        "-of", "json",
        path,
    };

    private static (int Width, int Height) ParseSize(string size)
    {
        var parts = size.Split('x', 'X');
        if (parts.Length == 2
            && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var w)
            && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var h))
            return (w, h);

        throw new ArgumentException($"Malformed size '{size}'; expected WIDTHxHEIGHT.", nameof(size));
    }

    /// <summary>
    /// Splits a configured argument string into argv entries, honouring double
    /// quotes so a filter expression containing spaces survives.
    /// </summary>
    internal static List<string> Tokenize(string args)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(args)) return result;

        var current = new StringBuilder();
        var inQuotes = false;

        foreach (var ch in args)
        {
            if (ch == '"') { inQuotes = !inQuotes; continue; }

            if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0) { result.Add(current.ToString()); current.Clear(); }
                continue;
            }

            current.Append(ch);
        }

        if (current.Length > 0) result.Add(current.ToString());
        return result;
    }
}
