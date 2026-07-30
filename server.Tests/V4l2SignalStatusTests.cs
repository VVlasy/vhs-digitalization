using Vhs.Api.Capture;

namespace Vhs.Api.Tests;

/// <summary>
/// The driver's signal status is what VERIFY_LOCK actually trusts, because a
/// frame grab cannot tell "locked" from "flat grey with no sync" (§5).
/// </summary>
public class V4l2SignalStatusTests
{
    [Theory]
    // Real output from the cx231xx on the capture host.
    [InlineData("Video input : 0 (Composite1: no signal)")]
    [InlineData("Video input : 0 (Composite1: no signal, no hsync lock)")]
    [InlineData("Video input : 1 (S-Video: no h-sync lock)")]
    [InlineData("Video input : 0 (Composite1: no power)")]
    public void No_signal_is_reported_as_no_signal(string output) =>
        Assert.False(FfmpegCaptureEngine.ParseV4l2SignalStatus(output));

    [Theory]
    [InlineData("Video input : 1 (S-Video: ok)")]
    [InlineData("Video input : 0 (Composite1: ok)")]
    public void A_locked_input_is_reported_as_locked(string output) =>
        Assert.True(FfmpegCaptureEngine.ParseV4l2SignalStatus(output));

    [Theory]
    [InlineData("")]
    [InlineData("something entirely unexpected")]
    [InlineData("Video input : 0 (Composite1)")]
    [InlineData("Video input : 0 (Composite1: wobbling)")]
    public void Anything_unrecognised_is_unknown_not_a_verdict(string output) =>
        // Null sends the caller to its fallback. Guessing "true" here would let a
        // capture start against a dead input; guessing "false" would strand a
        // working one.
        Assert.Null(FfmpegCaptureEngine.ParseV4l2SignalStatus(output));

    [Fact]
    public void The_input_name_is_never_mistaken_for_the_status()
    {
        // A device whose input is *named* something containing "no signal" must
        // not be read as reporting one. Only the text after the colon counts.
        Assert.True(FfmpegCaptureEngine.ParseV4l2SignalStatus(
            "Video input : 0 (No Signal Detector Input: ok)"));
    }

    [Fact]
    public void A_negative_wins_over_ok_in_a_mixed_list()
    {
        // The driver comma-separates flags; one bad flag means it is not locked.
        Assert.False(FfmpegCaptureEngine.ParseV4l2SignalStatus(
            "Video input : 0 (Composite1: ok, no hsync lock)"));
    }
}
