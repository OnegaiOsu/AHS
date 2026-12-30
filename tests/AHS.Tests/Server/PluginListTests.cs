using System.Text.Json;
using HSAssist.Plugins;

namespace HSAssist.Tests.Server;

/// <summary>A plug-in a project names is looked up among the installed ones, and only a file of that list is loaded.</summary>
public sealed class PluginListTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("hsassist-list-").FullName;
    private string ListFile => Path.Combine(_folder, "plugins.json");
    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Plugin(string name)
    {
        string file = Path.Combine(_folder, "plugins", name + ".vst3");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, name);
        return file;
    }

    private static ScannedModule Module(string file, string? error, params string[] classes) =>
        new(file, 1, DateTime.UnixEpoch, [.. classes.Select(c => new PluginClass(c, "Name of " + c, "Maker", "1", "Audio Module Class", "Fx", false, true))], error, DateTime.UnixEpoch);

    private PluginList List(params ScannedModule[] modules)
    {
        PluginScanner.Save(ListFile, new(PluginScanner.CacheVersion, [_folder], [.. modules]));
        return new PluginList(ListFile);
    }

    [Fact]
    public void One_in_the_list_is_found_by_its_file_however_that_is_written()
    {
        string eq = Plugin("Eq"), synth = Plugin("Synth");
        var list = List(Module(eq, null, "aa"), Module(synth, null, "bb", "cc"));
        Assert.Equal(eq, list.FileOf(eq, "AA"));
        Assert.Equal(synth, list.FileOf(synth.ToUpperInvariant(), "cc"));
        Assert.Equal(synth, list.FileOf(synth.Replace('\\', '/'), "bb"));
        Assert.True(list.Has(eq));
    }

    [Fact]
    public void A_file_that_only_the_project_names_is_not_installed()
    {
        string eq = Plugin("Eq"), stranger = Path.Combine(_folder, "Song", "Eq.vst3");
        Directory.CreateDirectory(Path.GetDirectoryName(stranger)!);
        File.WriteAllText(stranger, "not from the plug-in folders");
        var list = List(Module(eq, null, "aa"));
        Assert.Null(list.FileOf(stranger, "bb"));
        Assert.Null(list.FileOf(stranger, ""));
        Assert.False(list.Has(stranger));
        // Nor by a way round to it from a folder that is one.
        Assert.False(list.Has(Path.Combine(_folder, "plugins", "..", "Song", "Eq.vst3")));
        Assert.Null(list.FileOf(@"\\somewhere\share\Eq.vst3", "bb"));
    }

    [Fact]
    public void One_that_another_computer_has_elsewhere_is_found_by_its_class()
    {
        string bundle = Plugin("Suite"), eq = Plugin("Eq");
        var list = List(Module(bundle, null, "aa", "bb"), Module(eq, null, "aa"));
        Assert.Equal(bundle, list.FileOf(@"E:\VST3\Old name.vst3", "BB"));
        // Two files hold it: the one that is called the same.
        Assert.Equal(eq, list.FileOf(@"E:\VST3\EQ.vst3", "aa"));
        // The file is there and holds others by now.
        Assert.Equal(bundle, list.FileOf(eq, "bb"));
        File.Delete(eq);
        Assert.Equal(bundle, list.FileOf(eq, "aa"));
        Assert.False(list.Has(eq));
    }

    [Fact]
    public void One_the_scan_could_not_look_into_is_tried_all_the_same()
    {
        string odd = Plugin("Odd");
        Assert.Equal(odd, List(Module(odd, "It did not answer within 60 s.")).FileOf(odd, "aa"));
    }

    [Theory, InlineData(null), InlineData(""), InlineData("{ \"version\": 1, \"mod"), InlineData("{ \"version\": 1 }")]
    public void Without_a_list_nothing_is_installed_until_a_scan_has_made_one(string? content)
    {
        string eq = Plugin("Eq");
        if (content is not null) File.WriteAllText(ListFile, content);
        var list = new PluginList(ListFile);
        Assert.Null(list.FileOf(eq, "aa"));
        int before = list.Version;
        PluginScanner.Save(ListFile, new(PluginScanner.CacheVersion, [_folder], [Module(eq, null, "aa")]));
        Assert.Equal(eq, list.FileOf(eq, "aa"));          // at once
        Assert.NotEqual(before, list.Version);
    }

    /// <summary>What was rendered is named by the project's own path: found elsewhere, nothing is rendered again.</summary>
    [Fact]
    public void The_names_of_rendered_sounds_stay_the_same()
    {
        string there = Path.Combine(Path.GetTempPath(), "names", "Eq.vst3");
        Directory.CreateDirectory(Path.GetDirectoryName(there)!);
        File.WriteAllText(there, "");
        var device = new ChainDevice("d1", there, "aa", "Eq", "Maker", "UzE=");
        var rules = new RenderRules();
        string state = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("UzE="u8));
        // As 0.2.1 made them.
        string text = $"chain3|-80/250/5/48000|roll0|{there.ToLowerInvariant()}|aa|{state}";
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..12].ToLowerInvariant(), new LaneChain([device]).Key(rules));
    }

    [Fact]
    public void A_projects_file_has_nothing_of_where_it_was_found()
    {
        string json = JsonSerializer.Serialize(new ChainDevice("d1", "native:utility", "", "Utility", "HSAssist", "{}"));
        Assert.DoesNotContain("\"File\"", json);
    }
}
