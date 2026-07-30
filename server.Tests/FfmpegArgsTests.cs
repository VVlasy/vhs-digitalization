using Vhs.Api.Capture;
using Vhs.Api.Deck;
using Vhs.Api.Domain;

namespace Vhs.Api.Tests;

/// <summary>
/// The capture graph. These assertions encode the build plan's non-negotiables
/// about what ffmpeg is actually told to do (§2.2, §4, §10).
/// </summary>
public class FfmpegArgsTests
{
    private static CaptureOptions Options() => new();

    private static DestinationProfile Profile() => new()
    {
        Name = "Test",
        MasterCodecArgs = "-c:v ffv1 -level 3 -g 1 -slices 24 -slicecrc 1 -c:a flac",
        DerivativeCodecArgs = "-c:v libsvtav1 -crf 30 -preset 6 -vf bwdif=mode=send_field -c:a libopus",
    };

    private static string Line(IEnumerable<string> args) => string.Join(" ", args);

    [Fact]
    public void Master_output_is_ffv1_intra_only_with_slice_checksums()
    {
        var args = FfmpegArgs.BuildCapture(Options(), Profile(), "/out/master.mkv", null);
        var line = Line(args);

        Assert.Contains("-c:v ffv1", line);
        Assert.Contains("-level 3", line);
        // -g 1 defeats the long-GOP default, which is unsuitable for capture.
        Assert.Contains("-g 1", line);
        Assert.Contains("-slicecrc 1", line);
        Assert.Contains("-c:a flac", line);
        Assert.Contains("/out/master.mkv", line);
    }

    [Fact]
    public void Master_output_carries_no_deinterlacing_filter()
    {
        // Deinterlacing at capture is irreversible and forbidden (§10). bwdif may
        // appear only on the preview branch, never on the master output.
        var args = FfmpegArgs.BuildCapture(Options(), Profile(), "/out/master.mkv", null);
        var masterIndex = args.IndexOf("[vmaster]");
        var masterTail = Line(args.Skip(masterIndex));

        Assert.DoesNotContain("bwdif", masterTail);
        Assert.DoesNotContain("yadif", masterTail);
    }

    [Fact]
    public void Master_output_declares_the_field_order()
    {
        // Without this the file carries no interlace signalling and a later tool
        // will treat the fields as progressive.
        var line = Line(FfmpegArgs.BuildCapture(Options(), Profile(), "/out/m.mkv", null));

        Assert.Contains("-field_order bb", line);
    }

    [Fact]
    public void Field_order_can_be_left_to_ffmpeg()
    {
        var options = Options();
        options.MasterFieldOrder = "";

        Assert.DoesNotContain("-field_order", Line(FfmpegArgs.BuildCapture(options, Profile(), "/o/m.mkv", null)));
    }

    [Fact]
    public void Both_inputs_get_an_explicit_thread_queue()
    {
        // Audio arrives on a separate ALSA device; an unset queue on either input
        // starves it and drifts (§3).
        var args = FfmpegArgs.BuildCapture(Options(), Profile(), "/o/m.mkv", null);

        Assert.Equal(2, args.Count(a => a == "-thread_queue_size"));
    }

    [Fact]
    public void Video_and_audio_queues_are_sized_independently()
    {
        // A raw 720x576 YUYV frame is ~830 KB, so a queue of 1024 would reserve
        // most of a gigabyte for video alone. Audio packets are tiny, so that
        // queue can be — and needs to be — much deeper.
        var options = Options();
        options.VideoThreadQueueSize = 64;
        options.AudioThreadQueueSize = 512;

        var args = FfmpegArgs.BuildCapture(options, Profile(), "/o/m.mkv", null);
        var queues = args
            .Select((a, i) => (a, i))
            .Where(x => x.a == "-thread_queue_size")
            .Select(x => args[x.i + 1])
            .ToList();

        Assert.Equal(new[] { "64", "512" }, queues);
    }

    [Fact]
    public void A_muxed_audio_device_produces_a_single_input()
    {
        var options = Options();
        options.AudioDevice = "";

        var args = FfmpegArgs.BuildCapture(options, Profile(), "/o/m.mkv", null);

        Assert.Single(args, a => a == "-i");
        Assert.Equal(1, args.Count(a => a == "-thread_queue_size"));
        Assert.Contains("[0:a]", Line(args));
    }

    [Fact]
    public void Detectors_run_on_the_monitor_tee_not_the_master()
    {
        var graph = FfmpegArgs.BuildFilterGraph(Options(), "1:a", withPreview: false);

        Assert.Contains("[vmon_raw]scale=", graph);
        Assert.Contains("blackdetect", graph);
        Assert.Contains("freezedetect", graph);
        Assert.Contains("silencedetect", graph);

        // The master branch is a bare split output with no filters attached.
        var masterBranch = graph.Split(';')[0];
        Assert.Contains("[vmaster]", masterBranch);
        Assert.DoesNotContain("blackdetect", masterBranch);
    }

    [Fact]
    public void Detector_thresholds_come_from_configuration()
    {
        var options = Options();
        options.BlackDetectSeconds = 7;
        options.BlackDetectPixelThreshold = 0.2;
        options.FreezeDetectNoise = 0.005;
        options.SilenceDetectDb = -45;

        var graph = FfmpegArgs.BuildFilterGraph(options, "1:a", withPreview: false);

        Assert.Contains("blackdetect=d=7:pix_th=0.2", graph);
        Assert.Contains("freezedetect=n=0.005", graph);
        Assert.Contains("silencedetect=n=-45dB", graph);
    }

    [Fact]
    public void Preview_branch_appears_only_when_requested()
    {
        var withoutPreview = FfmpegArgs.BuildFilterGraph(Options(), "1:a", withPreview: false);
        Assert.Contains("split=2", withoutPreview);
        Assert.DoesNotContain("[vprev]", withoutPreview);

        var withPreview = FfmpegArgs.BuildFilterGraph(Options(), "1:a", withPreview: true);
        Assert.Contains("split=3", withPreview);
        Assert.Contains("asplit=3", withPreview);
        // Deinterlacing is fine here: the preview is a monitor, not an artefact.
        Assert.Contains("bwdif", withPreview);
    }

    [Fact]
    public void Hls_preview_deletes_old_segments()
    {
        // A three-hour tape would otherwise leave thousands of .ts files behind.
        var line = Line(FfmpegArgs.BuildCapture(Options(), Profile(), "/o/m.mkv", "/prev/stream.m3u8"));

        Assert.Contains("-f hls", line);
        Assert.Contains("delete_segments", line);
    }

    [Fact]
    public void Capture_keeps_stdin_open_for_a_graceful_stop()
    {
        // -nostdin would make "q" impossible, and killing ffmpeg truncates the master.
        Assert.DoesNotContain("-nostdin", FfmpegArgs.BuildCapture(Options(), Profile(), "/o/m.mkv", null));
    }

    [Fact]
    public void Capture_requests_machine_readable_progress()
    {
        var args = FfmpegArgs.BuildCapture(Options(), Profile(), "/o/m.mkv", null);

        Assert.Contains("-progress", args);
        Assert.Contains("pipe:1", args);
        // Detector filters report at info level; anything quieter silences layer 2.
        Assert.Equal("info", args[args.IndexOf("-loglevel") + 1]);
    }

    [Fact]
    public void Derivative_deinterlaces_and_targets_av1()
    {
        var line = Line(FfmpegArgs.BuildDerivative(Profile(), "/o/m.mkv", "/o/m_av1.mkv"));

        Assert.Contains("libsvtav1", line);
        Assert.Contains("bwdif=mode=send_field", line);
        Assert.Contains("libopus", line);
    }

    [Fact]
    public void Framemd5_maps_every_stream()
    {
        var args = FfmpegArgs.BuildFrameMd5("/o/m.mkv", "/o/m.framemd5");

        Assert.Contains("-f", args);
        Assert.Contains("framemd5", args);
        Assert.Equal("0", args[args.IndexOf("-map") + 1]);
    }

    [Theory]
    [InlineData("-c:v ffv1 -level 3", new[] { "-c:v", "ffv1", "-level", "3" })]
    // Quoted values survive as one argv entry, so a filter containing spaces is
    // not split into pieces ffmpeg would reject.
    [InlineData("-vf \"scale=1:2, fps=5\"", new[] { "-vf", "scale=1:2, fps=5" })]
    [InlineData("   ", new string[0])]
    [InlineData("", new string[0])]
    public void Tokenises_configured_argument_strings(string input, string[] expected)
    {
        Assert.Equal(expected, FfmpegArgs.Tokenize(input));
    }
}

public class DeckOptionsTests
{
    // There is no IR code table on this side to test any more. The frames are
    // captured off the LG VC9700's remote and live only in esphome/vhs-deck.yaml,
    // so what matters here is that every command the orchestrator can send resolves
    // to something — an unmapped command must never become a quiet no-op.
    [Theory]
    [InlineData(TransportCommand.Stop)]
    [InlineData(TransportCommand.Pause)]
    [InlineData(TransportCommand.Play)]
    [InlineData(TransportCommand.Rewind)]
    [InlineData(TransportCommand.FastForward)]
    [InlineData(TransportCommand.Record)]
    [InlineData(TransportCommand.SelectVhs)]
    public void Ships_a_default_entity_for_every_transport_command(TransportCommand command)
    {
        Assert.False(string.IsNullOrWhiteSpace(new DeckOptions().EntityFor(command)));
    }

    [Fact]
    public void Covers_the_whole_transport_enum()
    {
        // Adding a command to the enum without adding an entity for it would
        // otherwise only surface at runtime, mid-tape.
        var mapped = new DeckOptions().CommandEntities.Keys;
        var declared = Enum.GetNames<TransportCommand>();

        Assert.Empty(declared.Except(mapped));
    }


    [Theory]
    [InlineData("button.vhs_play", "button", "press")]
    [InlineData("input_button.x", "input_button", "press")]
    [InlineData("script.vhs_play", "script", "turn_on")]
    [InlineData("switch.vhs_mains", "switch", "turn_on")]
    [InlineData("weird.entity", "homeassistant", "turn_on")]
    public void Maps_an_entity_to_its_activating_service(string entity, string domain, string service)
    {
        Assert.Equal((domain, service), DeckOptions.ServiceFor(entity));
    }

    [Fact]
    public void Missing_entity_configuration_fails_loudly()
    {
        var options = new DeckOptions { CommandEntities = new Dictionary<string, string>() };

        var ex = Assert.Throws<InvalidOperationException>(
            () => options.EntityFor(TransportCommand.Play));

        Assert.Contains("Deck:CommandEntities:Play", ex.Message);
    }
}
