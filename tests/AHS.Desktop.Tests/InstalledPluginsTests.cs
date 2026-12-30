using AHS.Plugins;

namespace AHS.Desktop.Tests;

/// <summary>A project opened with plug-ins that the list of installed ones does not have: the user's plug-in folders are looked through again, and only what is there plays.</summary>
public sealed class InstalledPluginsTests
{
    private const string S0 = "UzA=";

    private static string Loaded(Desk desk) => desk.HostLog().LastOrDefault(l => l.StartsWith("load", StringComparison.Ordinal)) ?? "";

    [Fact]
    public void One_that_only_the_project_names_is_not_installed_and_never_looked_into() => Ui.Run(() =>
    {
        using var desk = new Desk();
        string strange = Directory.CreateDirectory(Path.Combine(desk.Folder, "unlisted")).FullName, file = Path.Combine(strange, "Eq.vst3");
        File.WriteAllText(file, "");
        desk.AddEffect("hat", "Pro-Q 3", S0);
        desk.PutChain("kick", new LaneChain([new ChainDevice("d1", file, "a class of its own", "Strange Eq", "", S0)]));
        desk.Said.Clear();
        desk.Reopen();
        Ui.Until(() => desk.Said.Any(s => s.Contains("Not installed: Strange Eq")), "the message about it");
        Ui.Until(() => desk.HostLog().Any(l => l.StartsWith("load", StringComparison.Ordinal)), "the arrangement");
        Ui.Pump(300);
        Assert.All(desk.HostLog(), l => Assert.DoesNotContain("kick/", l));
        Assert.Contains($"hat/d1={S0}", Loaded(desk));
        Assert.Equal([file], Directory.GetFiles(strange));          // the scan writes down what it looks at beside it
        // It stays in the project, for when it is installed.
        Assert.Equal(file, AHS.Server.Chains.Read(desk.Project).Of("kick").Devices[0].Path);
    });

    /// <summary>For 250 ms the list is taken for the one from before, which has another test's "Eq".</summary>
    private static void ListIsLookedAtAgain() => Ui.Pump(300);

    [Theory]
    [InlineData("")]
    [InlineData("{ \"version\": 1, \"modules\": [ {")]
    public void With_the_list_gone_or_damaged_the_plug_in_folders_are_looked_through_and_then_it_plays(string list) => Ui.Run(() =>
    {
        using var desk = new Desk();
        Directory.CreateDirectory(Path.GetDirectoryName(PluginList.Installed.File)!);          // no test before this one may have made it
        File.WriteAllText(PluginList.Installed.File, list);
        ListIsLookedAtAgain();
        string file = Path.Combine(desk.PluginFolder, "Eq.vst3");
        File.WriteAllText(file, "");
        desk.AddEffect("hat", "Pro-Q 3", S0);
        desk.PutChain("kick", new LaneChain([new ChainDevice("d1", file, "00", "Eq", "", S0)]));
        desk.Said.Clear();
        desk.Reopen();
        Ui.Until(() => desk.Said.Contains("All plug-ins found."), "the scan");
        Ui.Until(() => Loaded(desk).Contains($"kick/d1={S0}"), "the plug-in in playback");
    });

    [Fact]
    public void One_that_is_elsewhere_on_this_computer_is_played_from_there() => Ui.Run(() =>
    {
        using var desk = new Desk();
        File.Delete(PluginList.Installed.File);
        ListIsLookedAtAgain();
        string file = Path.Combine(desk.PluginFolder, "Eq.vst3");
        File.WriteAllText(file, "");
        desk.AddEffect("hat", "Pro-Q 3", S0);
        desk.PutChain("kick", new LaneChain([new ChainDevice("d1", @"E:\Another computer\Eq.vst3", "00", "Eq", "", S0)]));
        desk.Reopen();
        Desk.Done(Task.Run(() => desk.Studio.Engine.Prepare(desk.Project)), "the arrangement");
        Ui.Until(() => Loaded(desk).Contains($"kick/d1={S0}"), "the plug-in in playback");
        Assert.Equal(file, AHS.Server.Chains.Read(desk.Project).Of("kick").Devices[0].File);
    });
}
