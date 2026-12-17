using HSAssist.Plugins;
using HSAssist.Server;
using HSAssist.Server.Playback;

namespace HSAssist.Tests.Server;

/// <summary>A new project has no chains.json yet: playback must read that as "no devices", not fail with file not found.</summary>
public sealed class NewProjectChainsTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "hsassist-newchains-" + Guid.NewGuid().ToString("N"));

    public NewProjectChainsTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void A_project_without_chains_json_reads_as_empty_chains()
    {
        string path = Path.Combine(_folder, ChainFile.DefaultName);
        (string Stamp, ChainFile File)? cache = null;
        var chains = NativeEngine.CachedChains(path, ref cache);
        Assert.Empty(chains.Lanes);
        Assert.Empty(chains.Of("kick").Devices);
        Assert.Null(cache);
        Assert.False(File.Exists(path));        // reading never creates it
    }

    [Fact]
    public void The_chains_are_cached_once_the_file_exists_and_re_read_when_it_changes()
    {
        string path = Path.Combine(_folder, ChainFile.DefaultName);
        (string Stamp, ChainFile File)? cache = null;
        NativeEngine.CachedChains(path, ref cache);
        ChainFile.Empty().Save(path);
        var first = NativeEngine.CachedChains(path, ref cache);
        Assert.NotNull(cache);
        Assert.Same(first, NativeEngine.CachedChains(path, ref cache));
        File.Delete(path);
        Assert.Empty(NativeEngine.CachedChains(path, ref cache).Lanes);
        Assert.Null(cache);
    }
}
