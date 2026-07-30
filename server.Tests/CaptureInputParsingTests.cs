using Vhs.Api.Capture;

namespace Vhs.Api.Tests;

public class CaptureInputParsingTests
{
    // Verbatim from the cx231xx on the capture host.
    private const string RealOutput = """
        ioctl: VIDIOC_ENUMINPUT
        	Input       : 0
        	Name        : Composite1
        	Type        : 0x00000002 (Camera)
        	Audioset    : 0x00000000
        	Tuner       : 0x00000000
        	Standard    : 0x0000000000FFFFFF (PAL-B/B1/G/H/I/D/D1/K/M/N/Nc/60)
        	Status      : 0x00000002 (no signal)
        	Capabilities: 0x00000004 (SDTV standards)

        	Input       : 1
        	Name        : S-Video
        	Type        : 0x00000002 (Camera)
        	Audioset    : 0x00000000
        	Tuner       : 0x00000000
        	Standard    : 0x0000000000FFFFFF (PAL-B/B1/G/H/I/D/D1/K/M/N/Nc/60)
        	Status      : 0x00000000 (ok)
        	Capabilities: 0x00000004 (SDTV standards)
        """;

    [Fact]
    public void Both_inputs_are_found_with_their_names()
    {
        var inputs = CaptureInputService.ParseInputs(RealOutput);

        Assert.Equal(2, inputs.Count);
        Assert.Equal((0, "Composite1"), inputs[0]);
        Assert.Equal((1, "S-Video"), inputs[1]);
    }

    [Fact]
    public void The_per_input_status_lines_are_ignored()
    {
        // This output claims S-Video is "ok" and Composite has "no signal". Those
        // flags are only meaningful for the *currently selected* input — the
        // others report a stale default, and it flips the moment you switch. If
        // the parser surfaced them, the UI would confidently label whichever
        // input is not in use as the one with a picture.
        var inputs = CaptureInputService.ParseInputs(RealOutput);

        Assert.All(inputs, i => Assert.DoesNotContain("signal", i.Name, StringComparison.OrdinalIgnoreCase));
        Assert.All(inputs, i => Assert.DoesNotContain("ok", i.Name, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Windows_line_endings_parse_the_same()
    {
        var inputs = CaptureInputService.ParseInputs(RealOutput.Replace("\n", "\r\n"));
        Assert.Equal(2, inputs.Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("VIDIOC_ENUMINPUT: Inappropriate ioctl for device")]
    public void Unusable_output_yields_no_inputs(string output) =>
        Assert.Empty(CaptureInputService.ParseInputs(output));
}
