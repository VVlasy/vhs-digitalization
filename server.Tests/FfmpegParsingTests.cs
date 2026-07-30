using Vhs.Api.Capture;
using Vhs.Api.Domain;

namespace Vhs.Api.Tests;

/// <summary>
/// Parsing ffmpeg's output. The detector lines are the input to layer 2 of the
/// tape-end arbiter, so a parsing miss here silently disables that whole layer.
/// </summary>
public class FfmpegLogParserTests
{
    [Fact]
    public void Parses_a_blackdetect_line_with_start_end_and_duration()
    {
        var signals = FfmpegLogParser.Parse(
            "[blackdetect @ 0x55d1c8] black_start:12.5 black_end:20.3 black_duration:7.8").ToList();

        Assert.Equal(2, signals.Count);

        var start = signals.Single(s => s.Started);
        Assert.Equal(DetectorKind.Black, start.Kind);
        Assert.Equal(12.5, start.AtSeconds);

        var end = signals.Single(s => !s.Started);
        Assert.Equal(20.3, end.AtSeconds);
        Assert.Equal(7.8, end.DurationSeconds);
    }

    [Fact]
    public void Parses_the_lavfi_prefixed_freezedetect_form()
    {
        var signal = Assert.Single(FfmpegLogParser.Parse(
            "[freezedetect @ 0x7f9] lavfi.freezedetect.freeze_start: 5.2"));

        Assert.Equal(DetectorKind.Freeze, signal.Kind);
        Assert.True(signal.Started);
        Assert.Equal(5.2, signal.AtSeconds);
    }

    [Fact]
    public void Parses_freeze_end_and_duration()
    {
        var signals = FfmpegLogParser.Parse(
            "[freezedetect @ 0x7f9] lavfi.freezedetect.freeze_duration: 3.1 " +
            "lavfi.freezedetect.freeze_end: 8.3").ToList();

        var end = Assert.Single(signals);
        Assert.False(end.Started);
        Assert.Equal(8.3, end.AtSeconds);
        Assert.Equal(3.1, end.DurationSeconds);
    }

    [Fact]
    public void Parses_the_piped_silencedetect_end_form()
    {
        var signals = FfmpegLogParser.Parse(
            "[silencedetect @ 0x55] silence_end: 20.3 | silence_duration: 7.8").ToList();

        var end = Assert.Single(signals);
        Assert.Equal(DetectorKind.Silence, end.Kind);
        Assert.False(end.Started);
        Assert.Equal(20.3, end.AtSeconds);
        Assert.Equal(7.8, end.DurationSeconds);
    }

    [Fact]
    public void Parses_silence_start()
    {
        var start = Assert.Single(FfmpegLogParser.Parse("[silencedetect @ 0x55] silence_start: 61.44"));

        Assert.Equal(DetectorKind.Silence, start.Kind);
        Assert.True(start.Started);
        Assert.Equal(61.44, start.AtSeconds);
    }

    [Theory]
    [InlineData("frame= 1234 fps= 25 q=-0.0 size=  102400kB time=00:00:49.36 bitrate=16994.2kbits/s")]
    [InlineData("[matroska @ 0x1] writing header")]
    [InlineData("")]
    public void Ignores_lines_that_are_not_detector_output(string line)
    {
        Assert.Empty(FfmpegLogParser.Parse(line));
    }

    [Theory]
    [InlineData("Cannot open video device /dev/video0", true)]
    [InlineData("[v4l2 @ 0x1] ioctl(VIDIOC_STREAMON): Device or resource busy", true)]
    [InlineData("Error while decoding stream", true)]
    [InlineData("[alsa @ 0x1] ALSA buffer underflow", true)]
    [InlineData("Past duration 0.9 too large", true)]
    [InlineData("Permission denied", true)]
    [InlineData("Stream mapping:", false)]
    [InlineData("", false)]
    public void Flags_the_stderr_lines_worth_auditing(string line, bool expected)
    {
        Assert.Equal(expected, FfmpegLogParser.IsNoteworthy(line));
    }
}

public class FfmpegProgressParserTests
{
    [Fact]
    public void Emits_a_snapshot_only_when_a_block_closes()
    {
        var parser = new FfmpegProgressParser();

        Assert.Null(parser.Feed("frame=1500"));
        Assert.Null(parser.Feed("fps=25.00"));
        Assert.Null(parser.Feed("drop_frames=3"));
        Assert.Null(parser.Feed("dup_frames=7"));
        Assert.Null(parser.Feed("total_size=104857600"));
        Assert.Null(parser.Feed("out_time_ms=60000000"));

        var snapshot = parser.Feed("progress=continue");

        Assert.NotNull(snapshot);
        Assert.Equal(1500, snapshot!.Value.Frame);
        Assert.Equal(25.0, snapshot.Value.Fps);
        Assert.Equal(3, snapshot.Value.DropFrames);
        Assert.Equal(7, snapshot.Value.DupFrames);
        Assert.Equal(104857600, snapshot.Value.TotalSizeBytes);
        // out_time_ms is microseconds despite the name.
        Assert.Equal(TimeSpan.FromSeconds(60), snapshot.Value.OutTime);
        Assert.False(snapshot.Value.Ended);
    }

    [Fact]
    public void Marks_the_final_block()
    {
        var parser = new FfmpegProgressParser();
        parser.Feed("frame=10");

        Assert.True(parser.Feed("progress=end")!.Value.Ended);
    }

    [Fact]
    public void Carries_values_forward_across_blocks()
    {
        var parser = new FfmpegProgressParser();
        parser.Feed("drop_frames=5");
        parser.Feed("progress=continue");

        parser.Feed("frame=99");
        var second = parser.Feed("progress=continue");

        // ffmpeg omits unchanged keys; the last known value must persist.
        Assert.Equal(5, second!.Value.DropFrames);
        Assert.Equal(99, second.Value.Frame);
    }

    [Theory]
    [InlineData("")]
    [InlineData("no-equals-sign")]
    [InlineData("=leading")]
    public void Ignores_malformed_lines(string line)
    {
        Assert.Null(new FfmpegProgressParser().Feed(line));
    }

    [Fact]
    public void Ignores_the_negative_out_time_ffmpeg_emits_before_the_first_frame()
    {
        var parser = new FfmpegProgressParser();
        parser.Feed("out_time_ms=-1000000");

        Assert.Equal(TimeSpan.Zero, parser.Feed("progress=continue")!.Value.OutTime);
    }
}
