using Vhs.Api.Orchestration;

namespace Vhs.Api.Tests;

/// <summary>
/// The file operations behind "no job silently overwrites an existing file" and
/// "a master is not filed until it verifies" (build plan §10).
/// </summary>
public class PostProcessorTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("vhs-post-tests").FullName;

    private string Write(string name, string content)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void Move_relocates_the_file()
    {
        var source = Write("staged.mkv", "master bytes");
        var destination = Path.Combine(_dir, "filed.mkv");

        PostProcessor.MoveNoOverwrite(source, destination);

        Assert.False(File.Exists(source));
        Assert.Equal("master bytes", File.ReadAllText(destination));
    }

    [Fact]
    public void Move_refuses_to_overwrite_and_leaves_both_files_intact()
    {
        var source = Write("staged.mkv", "new");
        var destination = Write("filed.mkv", "existing");

        var ex = Assert.Throws<IOException>(() => PostProcessor.MoveNoOverwrite(source, destination));

        Assert.Contains("Refusing to overwrite", ex.Message);
        Assert.Equal("existing", File.ReadAllText(destination));
        Assert.Equal("new", File.ReadAllText(source));
    }

    [Fact]
    public void Quarantine_renames_rather_than_deleting()
    {
        // A file that fails verification may still be the only copy of a tape that
        // has already been played, so it is set aside, never destroyed.
        var suspect = Write("filed.mkv", "corrupt bytes");

        var quarantined = PostProcessor.Quarantine(suspect);

        Assert.False(File.Exists(suspect));
        Assert.True(File.Exists(quarantined));
        Assert.EndsWith(".unverified", quarantined);
        Assert.Equal("corrupt bytes", File.ReadAllText(quarantined));
    }

    [Fact]
    public void Quarantine_does_not_clobber_an_earlier_quarantined_file()
    {
        var first = Write("filed.mkv", "first attempt");
        PostProcessor.Quarantine(first);

        var second = Write("filed.mkv", "second attempt");
        var quarantined = PostProcessor.Quarantine(second);

        Assert.Equal("second attempt", File.ReadAllText(quarantined));
        Assert.Equal("first attempt", File.ReadAllText(Path.Combine(_dir, "filed.mkv.unverified")));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        GC.SuppressFinalize(this);
    }
}
