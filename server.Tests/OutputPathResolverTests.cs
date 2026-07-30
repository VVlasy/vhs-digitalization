using Vhs.Api.Domain;
using Vhs.Api.Storage;

namespace Vhs.Api.Tests;

/// <summary>
/// Path safety and the never-overwrite rule (build plan §6, §10).
/// </summary>
public class OutputPathResolverTests
{
    private static readonly DateTimeOffset When = new(2026, 3, 14, 9, 26, 53, TimeSpan.Zero);

    private static DestinationProfile Profile(string template = "{Collection}/{TapeId}_{Date}_{Label}.mkv") =>
        new()
        {
            Name = "Test",
            RootPath = Path.Combine(Path.GetTempPath(), "vhs-test-root"),
            PathTemplate = template,
            Container = "mkv",
        };

    private static Tape Tape(string label = "Christmas 1994", string collection = "Family") =>
        new() { Id = 7, Label = label, Collection = collection };

    [Fact]
    public void Renders_every_template_token()
    {
        var rendered = OutputPathResolver.RenderTemplate(
            "{Collection}/{TapeId}_{Date}_{Time}_{JobId}_{Label}.mkv", Tape(), 42, When);

        Assert.Equal("Family/0007_2026-03-14_092653_00042_Christmas 1994.mkv", rendered);
    }

    [Fact]
    public void Produces_the_expected_path_when_nothing_collides()
    {
        var resolved = OutputPathResolver.Resolve(Profile(), Tape(), 1, When, _ => false);

        Assert.False(resolved.Collided);
        Assert.EndsWith(Path.Combine("Family", "0007_2026-03-14_Christmas 1994.mkv"), resolved.Path);
    }

    [Fact]
    public void Collides_to_002_rather_than_overwriting()
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var first = OutputPathResolver.Resolve(Profile(), Tape(), 1, When, taken.Contains);
        taken.Add(first.Path);

        var second = OutputPathResolver.Resolve(Profile(), Tape(), 2, When, taken.Contains);

        Assert.True(second.Collided);
        Assert.NotEqual(first.Path, second.Path);
        Assert.Contains("_002", second.Path);
    }

    [Fact]
    public void Keeps_counting_past_the_first_collision()
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? last = null;

        for (var i = 0; i < 4; i++)
        {
            var resolved = OutputPathResolver.Resolve(Profile(), Tape(), i, When, taken.Contains);
            taken.Add(resolved.Path);
            last = resolved.Path;
        }

        Assert.Contains("_004", last);
    }

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("..\\..\\Windows\\System32")]
    public void Refuses_path_traversal_through_a_tape_label(string label)
    {
        var profile = Profile();
        var resolved = OutputPathResolver.Resolve(profile, Tape(label, ""), 1, When, _ => false);

        var root = Path.GetFullPath(profile.RootPath);
        Assert.StartsWith(root, resolved.Path);
        Assert.DoesNotContain("..", resolved.Path);
    }

    [Fact]
    public void Strips_characters_that_are_illegal_in_a_filename()
    {
        var resolved = OutputPathResolver.Resolve(
            Profile(), Tape("Holiday: 1998 <best> \"bits\"?", "Fam/ily"), 1, When, _ => false);

        var name = Path.GetFileName(resolved.Path);
        Assert.DoesNotContain(':', name);
        Assert.DoesNotContain('<', name);
        Assert.DoesNotContain('"', name);
        Assert.DoesNotContain('?', name);
    }

    [Fact]
    public void Escapes_reserved_device_names()
    {
        // A tape labelled "CON" would otherwise be unwritable on Windows.
        Assert.Equal("_CON", OutputPathResolver.Sanitise("CON"));
        Assert.Equal("_nul.mkv", OutputPathResolver.Sanitise("nul.mkv"));
        Assert.Equal("CONTACT", OutputPathResolver.Sanitise("CONTACT"));
    }

    [Fact]
    public void Forces_the_profile_container_extension()
    {
        var profile = Profile("{Label}.mp4");
        var resolved = OutputPathResolver.Resolve(profile, Tape(), 1, When, _ => false);

        // FFV1 in an .mp4 wrapper is not a thing; a mistyped template must not
        // produce one.
        Assert.EndsWith(".mkv", resolved.Path);
        Assert.DoesNotContain(".mp4", resolved.Path);
    }

    [Fact]
    public void Falls_back_to_a_generated_name_when_the_template_renders_empty()
    {
        var resolved = OutputPathResolver.Resolve(Profile("{Collection}"), Tape("", ""), 9, When, _ => false);

        Assert.Contains("tape_7_job_9", resolved.Path);
        Assert.EndsWith(".mkv", resolved.Path);
    }

    [Fact]
    public void Truncates_absurdly_long_segments()
    {
        var resolved = OutputPathResolver.Resolve(
            Profile("{Label}.mkv"), Tape(new string('x', 400), ""), 1, When, _ => false);

        Assert.True(Path.GetFileName(resolved.Path).Length <= 190);
    }

    [Fact]
    public void Sibling_path_swaps_suffix_and_extension()
    {
        var master = Path.Combine("root", "Family", "0007_tape.mkv");

        Assert.Equal(Path.Combine("root", "Family", "0007_tape.framemd5"),
            OutputPathResolver.SiblingPath(master, "", ".framemd5"));
        Assert.Equal(Path.Combine("root", "Family", "0007_tape_av1.mkv"),
            OutputPathResolver.SiblingPath(master, "_av1", ".mkv"));
    }
}
