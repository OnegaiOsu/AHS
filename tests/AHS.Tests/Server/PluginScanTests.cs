using AHS.Plugins;

namespace AHS.Tests.Server;

/// <summary>The plug-in scan: every module is looked at, whatever some of them do to the process that looks. Alone: a module has three seconds to answer.</summary>
[Collection("Alone")]
public sealed class PluginScanTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ahs-scan-").FullName;
    private string Cache => Path.Combine(_folder, "plugins.json");
    private string Log => Path.Combine(_folder, "scan.log");
    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private async Task<PluginCache> Scan(bool full = false, params string[] names)
    {
        foreach (string name in names) File.WriteAllText(Path.Combine(_folder, name + ".vst3"), "");
        using var host = new PluginHostClient(Path.Combine(AppContext.BaseDirectory, "AHS.StandInHost.exe"));
        return await PluginScanner.ScanAsync(host, [_folder], Cache, full, null, limit: TimeSpan.FromSeconds(3));
    }

    /// <summary>Which modules each process looked at, in order.</summary>
    private string[] Processes() => [.. File.ReadAllLines(Log).Select(l => l.Split(' ', 2)).GroupBy(l => l[0]).Select(g => string.Join(' ', g.Select(l => l[1])))];

    private static string[] Of(PluginCache cache) => [.. cache.Modules.Select(m => $"{Path.GetFileNameWithoutExtension(m.Path)}: {m.Error ?? m.Classes.Single().Name}")];

    [Fact]
    public async Task A_fresh_process_goes_on_after_a_number_of_modules()
    {
        string[] names = [.. Enumerable.Range(10, 60).Select(n => $"p{n}")];
        var cache = await Scan(names: names);
        Assert.Equal(names.Select(n => $"{n}: {n}"), Of(cache));
        Assert.Equal([25, 25, 10], Processes().Select(p => p.Split(' ').Length));

        File.Delete(Log);
        await Scan();                           // nothing new
        Assert.False(File.Exists(Log));
        await Scan(names: "p99");
        Assert.Equal(["p99"], Processes());
        await Scan(full: true);
        Assert.Equal(62, File.ReadAllLines(Log).Length);
    }

    [Fact]
    public async Task One_that_crashes_fails_or_never_answers_does_not_stop_the_rest()
    {
        var cache = await Scan(names: ["a", "b", "fails", "falls", "g", "hangs", "z"]);
        var found = Of(cache);
        Assert.Equal(["a: a", "b: b", "fails: not a plug-in"], found[..3]);
        Assert.StartsWith("falls: The plug-ins stopped.", found[3]);
        Assert.Equal(["g: g", "hangs: It did not answer within 3 s.", "z: z"], found[4..]);
        // The one that crashed was tried once more in a process of its own; the one that hangs was not.
        Assert.Equal(["a b fails falls", "falls", "g hangs", "z"], Processes());
    }

    [Fact]
    public async Task A_crash_that_another_one_brought_about_is_not_put_on_it()
    {
        Assert.Equal(["a: a", "falls-later: falls-later", "z: z"], Of(await Scan(names: ["a", "falls-later", "z"])));
        Assert.Equal(["a falls-later", "falls-later z"], Processes());
    }
}
