using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using HSAssist.Plugins;
using HSAssist.Server;

namespace HSAssist.Desktop.Tests;

/// <summary>The plug-in process goes down while the song plays: what is read then, and that it stays there to be read.</summary>
public sealed class PluginCrashTests
{
    /// <summary>A project that plays, with an effect on the kick and one on the snare.</summary>
    private static Desk Playing()
    {
        var desk = new Desk();
        var chains = Chains.Load(desk.Project);
        foreach (var (lane, name) in new[] { ("kick", "Saturn 2"), ("snare", "Pro-Q 3") })
        {
            string file = Path.Combine(desk.Folder, name + ".vst3");
            File.WriteAllText(file, "");
            chains.Lanes[lane] = new LaneChain([new ChainDevice("d1", file, "c", name, "", "")]);
        }
        chains.Save(ChainEndpoints.PathOf(desk.Project));
        desk.Studio.Changed();
        desk.Studio.Play(0);
        Ui.Until(() => desk.Studio.Status?.Playing == true, "playback");
        return desk;
    }

    /// <summary>The plug-in process goes down now; what is said about it in the end.</summary>
    private static string Crash(Desk desk)
    {
        int before = desk.Said.Count;
        _ = desk.Studio.Plugins.Host.CallAsync(Ops.DebugCrash, null, TimeSpan.FromSeconds(10)).ContinueWith(t => t.Exception);
        Ui.Until(() => desk.Said.Skip(before).Count(s => s.Contains("crashed")) == 2, "the messages about the crash");
        Assert.EndsWith("Loading the plug-ins again.", desk.Said[before]);
        return desk.Said[^1];
    }

    /// <summary>What stands in the status bar.</summary>
    private static string Shown(Desk desk) => desk.Seen<StatusBar>().Single().GetVisualDescendants().OfType<TextBlock>().First(t => t.TextTrimming == TextTrimming.CharacterEllipsis).Text ?? "";
    private static bool CanShowReport(Desk desk) => desk.Seen<Button>().Any(b => b.Content is "Show in folder");

    [Fact]
    public void The_message_names_the_plugin_and_playback_goes_on() => Ui.Run(() =>
    {
        foreach (string old in Directory.Exists(PluginCrashes.Folder) ? Directory.GetFiles(PluginCrashes.Folder, "*.txt") : []) File.Delete(old);
        using var desk = Playing();
        var device = Chains.Read(desk.Project).Of("snare").Devices[0];
        var opened = Task.Run(() => Chains.OpenEditor(desk.Project, desk.Studio.Plugins, desk.Studio.Engine, "snare", device.Id));
        Ui.Until(() => opened.IsCompletedSuccessfully, "the plug-in's window");
        Assert.True(desk.Studio.Plugins.HasWindows(desk.Folder));

        Assert.Equal("A plug-in crashed, most likely Pro-Q 3 (Snare). Playback goes on.", Crash(desk));
        Assert.False(desk.Studio.Plugins.HasWindows(desk.Folder));
        Ui.Until(() => desk.Studio.Plugins.Host.Generation == 2 && desk.Studio.Status?.Playing == true, "playback again");
        Ui.Pump(600);
        Assert.Equal(desk.Said[^1], Shown(desk));
        Assert.True(CanShowReport(desk));

        string report = File.ReadAllText(Assert.Single(Directory.GetFiles(PluginCrashes.Folder, "*.txt")));
        foreach (string part in new[] { "Pro-Q 3 (Snare), since ", "Saturn 2 (Kick), ", "exit code 0x00000003" }) Assert.Contains(part, report);
    });

    [Fact]
    public void After_several_in_a_row_playback_stops_and_says_so() => Ui.Run(() =>
    {
        using var desk = Playing();
        for (int i = 1; i <= 3; i++)
        {
            Assert.EndsWith("Playback goes on.", Crash(desk));
            Ui.Until(() => desk.Studio.Plugins.Host.Generation == i + 1 && desk.Studio.Status?.Playing == true, "playback again");
        }
        Assert.EndsWith("That was 4 times in a row, so playback stopped: turn a plug-in off, then press Play.", Crash(desk));
        Ui.Until(() => desk.Studio.Status?.Playing == false, "the end of playback");
        Ui.Pump(600);
        Assert.Equal(4, desk.Studio.Plugins.Host.Generation);
        // Play starts it again, and the count.
        desk.Studio.Play(0);
        Ui.Until(() => desk.Studio.Status?.Playing == true, "playback after Play");
        Assert.EndsWith("Playback goes on.", Crash(desk));
    });

    [Fact]
    public void Closing_and_changing_the_project_is_no_crash() => Ui.Run(() =>
    {
        var desk = Playing();
        desk.Studio.Plugins.Host.Terminate();
        Ui.Pump(800);
        desk.Dispose();
        Ui.Pump(800);
        Assert.DoesNotContain(desk.Said, s => s.Contains("crashed") || s.Contains("stopped responding"));
    });

    [Fact]
    public void An_error_of_the_engine_does_not_cover_what_is_said_after_it() => Ui.Run(() =>
    {
        using var desk = new Desk();
        var bar = desk.Seen<StatusBar>().Single();
        var fine = desk.Studio.Engine.State();
        var failing = fine with { Error = "The output could not be opened." };
        bar.Show(failing);
        Assert.Equal(failing.Error, Shown(desk));
        bar.Say("Saved.");
        bar.Show(failing);
        Assert.Equal("Saved.", Shown(desk));
        // A new one, or the same once more after it was gone, is said again.
        bar.Show(fine);
        bar.Show(failing);
        Assert.Equal(failing.Error, Shown(desk));
    });
}
