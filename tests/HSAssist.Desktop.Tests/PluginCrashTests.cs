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
        desk.AddEffect("kick", "Saturn 2");
        desk.AddEffect("snare", "Pro-Q 3");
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

    /// <summary>What stands in the status bar; the whole of it is in its tip.</summary>
    private static string Shown(Desk desk)
    {
        var text = desk.Seen<StatusBar>().Single().GetVisualDescendants().OfType<TextBlock>().First(t => t.TextTrimming == TextTrimming.CharacterEllipsis);
        Assert.Equal(text.Text, ToolTip.GetTip(text));
        return text.Text ?? "";
    }
    private static bool CanShowReport(Desk desk) => desk.Seen<Button>().Any(b => b.Content is "Show in folder");

    [Fact]
    public void The_message_names_the_plugin_and_playback_goes_on() => Ui.Run(() =>
    {
        foreach (string old in Directory.Exists(PluginCrashes.Folder) ? Directory.GetFiles(PluginCrashes.Folder, "*.txt") : []) File.Delete(old);
        using var desk = Playing();
        desk.OpenWindow("snare");
        Assert.True(desk.Studio.Plugins.HasWindows(desk.Folder));

        Assert.Equal("A plug-in crashed, most likely Pro-Q 3 (Snare). Playback goes on. Settings restored: Pro-Q 3 (Snare) as it was opened.", Crash(desk));
        Ui.Until(() => desk.Studio.Plugins.Host.Generation == 2 && desk.Studio.Status?.Playing == true, "playback again");
        Ui.Pump(600);
        Assert.Equal(desk.Said[^1], Shown(desk));
        Assert.True(CanShowReport(desk));

        string report = File.ReadAllText(Assert.Single(Directory.GetFiles(PluginCrashes.Folder, "*.txt")));
        foreach (string part in new[] { "Pro-Q 3 (Snare), since ", "Saturn 2 (Kick), ", "exit code 0x00000003" }) Assert.Contains(part, report);
    });

    [Fact]
    public void The_windows_come_back_where_they_were_with_the_settings_saved_last() => Ui.Run(() =>
    {
        using var desk = Playing();
        desk.OpenWindow("kick");
        desk.OpenWindow("snare");
        desk.Turn("snare", "UzE=", at: [-40, 50]);
        DateTime? Saved() => desk.Studio.Plugins.Settings.SavedAt(PluginService.EditorKey(desk.Folder, "snare", "d1"));
        Ui.Until(() => Saved() is not null, "the settings");
        Assert.Equal("UzE=", desk.Saved("snare"));
        string at = $"{Saved()!.Value.ToLocalTime():HH:mm:ss}";
        desk.Turn("snare", "UzI=", asked: "tell");             // turned a moment ago: this is what a crash costs

        Assert.EndsWith($" Playback goes on. Settings restored: Saturn 2 (Kick) as it was opened, Pro-Q 3 (Snare) from {at}.", Crash(desk));
        Assert.Equal(["window kick/d1= back at 300,200", "window snare/d1=UzE= back at -40,50"], desk.HostLog().Where(l => l.Contains(" back at ")));
        Assert.Equal([("kick", "d1"), ("snare", "d1")], desk.Studio.Plugins.Windows(desk.Folder).Order());
        Assert.Equal("load kick/d1= snare/d1=UzE=|song", desk.HostLog().Last(l => l.StartsWith("load", StringComparison.Ordinal)));
        Assert.Equal("UzE=", desk.Saved("snare"));

        // It goes down again at once: it may be one of them, so they stay closed.
        Assert.EndsWith(" The windows stay closed this time.", Crash(desk));
        Assert.False(desk.Studio.Plugins.HasWindows(desk.Folder));
        Ui.Until(() => desk.Studio.Status?.Playing == true, "playback again");
    });

    [Fact]
    public void They_come_back_also_when_nothing_plays() => Ui.Run(() =>
    {
        using var desk = new Desk();
        desk.AddEffect("snare", "Pro-Q 3");
        desk.OpenWindow("snare");
        Assert.Equal("A plug-in crashed, most likely Pro-Q 3 (Snare). Settings restored: Pro-Q 3 (Snare) as it was opened.", Crash(desk));
        Assert.True(desk.Studio.Plugins.HasWindows(desk.Folder));
        Assert.False(desk.Studio.PlayingOrStarting);
        // With none open there is nothing to load before the next Play.
        Desk.Done(Task.Run(() => Chains.CloseEditor(desk.Project, desk.Studio.Plugins, "snare", "d1")), "the closed window");
        int generation = desk.Studio.Plugins.Host.Generation, before = desk.Said.Count;
        _ = desk.Studio.Plugins.Host.CallAsync(Ops.DebugCrash, null, TimeSpan.FromSeconds(10)).ContinueWith(t => t.Exception);
        Ui.Until(() => desk.Said.Count > before, "the message about the crash");
        Ui.Pump(500);
        Assert.Equal((before + 1, generation), (desk.Said.Count, desk.Studio.Plugins.Host.Generation));
        Assert.EndsWith("Pro-Q 3 (Snare).", desk.Said[^1]);
    });

    [Fact]
    public void A_window_that_takes_the_plugins_down_as_it_comes_back_is_not_tried_again() => Ui.Run(() =>
    {
        using var desk = new Desk();
        desk.AddEffect("kick", "Saturn 2");
        desk.AddEffect("snare", "Falls over");
        desk.OpenWindow("kick");
        desk.OpenWindow("snare");
        int before = desk.Said.Count;
        _ = desk.Studio.Plugins.Host.CallAsync(Ops.DebugCrash, null, TimeSpan.FromSeconds(10)).ContinueWith(t => t.Exception);
        Ui.Until(() => desk.Said.Count(s => s.EndsWith("this time.", StringComparison.Ordinal)) == 1, "the end of it", 30);
        Ui.Pump(1000);
        // Loaded again after the first, and once more after the second, now without windows.
        Assert.Equal(4, desk.Said.Skip(before).Count(s => s.Contains("crashed")));
        Assert.False(desk.Studio.Plugins.HasWindows(desk.Folder));
        Assert.Equal(1, desk.HostLog().Count(l => l.Contains(" back at ")));
    });

    [Fact]
    public void A_plugin_that_goes_down_over_its_settings_is_asked_for_them_only_at_the_end() => Ui.Run(() =>
    {
        using var desk = new Desk();
        desk.AddEffect("snare", "Pro-Q 3", "UzA=");
        desk.OpenWindow("snare");
        desk.Turn("snare", "UzE=", asked: "crash");
        Assert.False(desk.Studio.Undo());                       // that change went with the crash: the effect added before it stays
        Ui.Until(() => desk.Said.Count(s => s.Contains("crashed")) == 2, "the messages about the crash");
        Assert.DoesNotContain(desk.Said, s => s.Contains("busy"));
        desk.Studio.History.Reset();
        Assert.Contains("It happened as AHS saved the settings of Pro-Q 3: from now on they are saved when its window closes.", desk.Said[^1]);
        Assert.EndsWith(" back at 300,200 asked at the end", desk.HostLog()[^1]);
        // An undo does not ask it; the end of the window does.
        desk.Turn("snare", "UzI=", asked: "tell");
        desk.Studio.Undo();
        Ui.Pump(300);
        Assert.Equal("UzA=", desk.Saved("snare"));
        Desk.Done(Task.Run(() => Chains.CloseEditor(desk.Project, desk.Studio.Plugins, "snare", "d1")), "the closed window");
        Ui.Until(() => desk.Saved("snare") == "UzI=", "the settings");
    });

    [Theory]
    [InlineData("status")]
    [InlineData("window")]
    public void Playback_goes_on_also_when_something_else_starts_the_next_one_first(string first) => Ui.Run(() =>
    {
        using var desk = Playing();
        var (engine, host, project) = (desk.Studio.Engine, desk.Studio.Plugins.Host, desk.Project);
        using var done = new ManualResetEventSlim();
        void Next()
        {
            // Not on this thread: whoever starts the next one already may be waiting for it.
            _ = Task.Run(async () =>
            {
                if (first == "window") engine.Prepare(project);
                else await host.CallAsync(Ops.Hello, null, TimeSpan.FromSeconds(10));
                engine.State();
                done.Set();
            });
            done.Wait(TimeSpan.FromSeconds(5));
        }
        host.HostStopped += Next;
        string said = Crash(desk);
        host.HostStopped -= Next;
        Assert.True(done.IsSet);
        Assert.EndsWith(" Playback goes on.", said);
        Ui.Until(() => desk.Studio.Status?.Playing == true, "playback again");
        Assert.Equal(2, host.Generation);
        Assert.Equal("play", desk.HostLog()[^1]);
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
    public void One_that_goes_down_as_it_is_loaded_again_is_not_loaded_a_third_time_and_the_rest_plays_on() => Ui.Run(() =>
    {
        using var desk = new Desk();
        desk.AddEffect("kick", "Saturn 2");
        desk.AddEffect("snare", "Heavy");
        desk.Studio.Play(0);
        Ui.Until(() => desk.Studio.Status?.Playing == true, "playback");
        desk.OpenWindow("kick");
        _ = desk.Studio.Plugins.Host.CallAsync(Ops.DebugCrash, null, TimeSpan.FromSeconds(10)).ContinueWith(t => t.Exception);
        Ui.Until(() => desk.Said.Any(s => s.Contains("Playback goes on.")), "playback again", 30);
        Assert.Equal("A plug-in crashed, most likely Heavy (Snare). Playback goes without it. Playback goes on. Settings restored: Saturn 2 (Kick) as it was opened.", desk.Said.Last(s => s.Contains("Playback goes on.")));
        Ui.Pump(1500);
        Assert.Equal(3, desk.Studio.Plugins.Host.Generation);
        Assert.True(desk.Studio.Status?.Playing);
        Assert.StartsWith("load kick/d1=|", desk.HostLog().Last(l => l.StartsWith("load ")));
        Assert.Equal([("kick", "d1")], desk.Studio.Plugins.Windows(desk.Folder));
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
