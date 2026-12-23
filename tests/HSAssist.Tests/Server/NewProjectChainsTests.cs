using HSAssist.Core.IO;
using HSAssist.Plugins;

namespace HSAssist.Tests.Server;

/// <summary>A new project has no chains.json yet: playback must read that as "no devices", not fail with file not found.</summary>
public sealed class NewProjectChainsTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "hsassist-newchains-" + Guid.NewGuid().ToString("N"));

    public NewProjectChainsTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private readonly FileCache<ChainFile> _files = new(ChainFile.Load, version: ChainFile.Saves);

    [Fact]
    public void A_project_without_chains_json_reads_as_empty_chains()
    {
        string path = Path.Combine(_folder, ChainFile.DefaultName);
        var chains = _files.Get(path);
        Assert.Empty(chains.Lanes);
        Assert.Empty(chains.Of("kick").Devices);
        Assert.False(File.Exists(path));        // reading never creates it
    }

    [Fact]
    public void The_chains_are_cached_once_the_file_exists_and_re_read_when_it_changes()
    {
        string path = Path.Combine(_folder, ChainFile.DefaultName);
        _files.Get(path);
        ChainFile.Empty().Save(path);
        var first = _files.Get(path);
        Assert.Same(first, _files.Get(path));
        ChainFile.Empty().Save(Path.Combine(_folder, "another project.json"));
        Assert.Same(first, _files.Get(path));       // another project's file is not this one
        new ChainFile(new() { ["kick"] = new([]) }).Save(path);
        Assert.Single(_files.Get(path).Lanes);
        File.Delete(path);
        Assert.Empty(_files.Get(path).Lanes);
    }
}
