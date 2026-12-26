using Avalonia.Controls;
using Avalonia.VisualTree;
using HSAssist.Core.Automation;
using HSAssist.Desktop.Timeline;
using HSAssist.Plugins;
using HSAssist.Server;
using HSAssist.Server.Playback;

namespace HSAssist.Desktop.Tests;

/// <summary>One plug-in that cannot be loaded, or that nobody wants to wait for, does not silence the others, and it is said which one it is.</summary>
public sealed class LeftOutPluginsTests
{
    /// <summary>The mark in a track's head, and what it says (null: there is none).</summary>
    private static string? Mark(Desk desk, string key) =>
        desk.Row(key).Head.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Classes.Contains(TimelinePanel.NotHeardClass)) is { } mark ? ToolTip.GetTip(mark) as string : null;

    private static void ShowDevices(Desk desk, string lane)
    {
        desk.Editing.SelectedLane = lane;
        desk.Window.ProjectView!.Detail.Show(device: true);
        Ui.Pump();
    }

    private static void Click(Desk desk, string button)
    {
        var b = desk.Seen<Button>().Single(b => b.Content as string == button);
        Ui.Until(() => b.Bounds.Width > 0, "its place");
        ToolTip.SetServiceEnabled(b, false);        // without a screen a tip lies in the same window, over the button
        desk.Click(b, b.Bounds.Width / 2, b.Bounds.Height / 2);
    }

    private static bool Says(Desk desk, string text) => desk.Seen<TextBlock>().Any(t => t.Text == text);
    private static string LastLoad(Desk desk) => desk.HostLog().Last(l => l.StartsWith("load "));

    /// <summary>A group of the kick and the snare: its key.</summary>
    private static string Group(Desk desk)
    {
        TrackGroups.Save(desk.Project, [new TrackGroup("g1", "Drums", ["kick", "snare"])]);
        desk.Window.ProjectView!.Refresh();
        return TrackGroups.Load(desk.Project)[0].Key;
    }

    [Theory]
    [InlineData("effect")]
    [InlineData("instrument")]
    [InlineData("group")]
    [InlineData("main")]
    public void The_others_play_and_the_track_and_the_card_say_which_one_does_not(string where) => Ui.Run(() =>
    {
        using var desk = new Desk();
        string key = where switch { "group" => Group(desk), "main" => MainTrack.Id, _ => "snare" };
        desk.AddEffect("hat", "Saturn 2");
        desk.PutChain(key, where == "instrument" ? new LaneChain([]) { Instrument = desk.Plugin("instrument", "Broken") } : new LaneChain([desk.Plugin("d1", "Broken"), desk.Plugin("d2", "Pro-Q 3")]));
        ShowDevices(desk, key);
        Assert.Null(Mark(desk, key));

        desk.Studio.Play(0);
        Ui.Until(() => desk.Studio.Status?.Playing == true, "playback");
        string track = where switch { "group" => "Drums", "main" => "Main", _ => "Snare" };
        Ui.Until(() => Mark(desk, key) is not null, "the mark");
        Assert.Equal("Broken could not be loaded: it is broken.", Mark(desk, key));
        Assert.Contains($"Broken ({track}) could not be loaded: it is broken. Playback goes without it.", desk.Said);
        Assert.True(Says(desk, "Playback goes without it: it could not be loaded: it is broken."));
        Assert.Null(Mark(desk, "hat"));

        // The next arrangements do not ask for it, and it is not said again.
        int said = desk.Said.Count;
        desk.AddEffect("hat", "Saturn 2", "UzE=");
        Ui.Until(() => LastLoad(desk).Contains("hat/d1=UzE="), "the next load");
        Assert.DoesNotContain(where == "instrument" ? $"{key}/instrument=" : $"{key}/d1=", LastLoad(desk));
        if (where != "instrument") Assert.Contains($"{key}/d2=", LastLoad(desk));
        Assert.Equal(said, desk.Said.Count);

        // Once it is well, it plays without anything else done but the click.
        File.WriteAllText(Path.Combine(desk.Folder, "Broken.vst3.mended"), "");
        Click(desk, "Try again");
        Ui.Until(() => Mark(desk, key) is null && desk.Said[^1] == $"Broken ({track}) is loaded.", "the plug-in");
        Assert.Contains(where == "instrument" ? $"{key}/instrument=" : $"{key}/d1=", LastLoad(desk));
        Assert.DoesNotContain(desk.Seen<Button>(), b => b.Content is "Try again");
    });

    [Fact]
    public void Another_try_that_fails_says_so_again() => Ui.Run(() =>
    {
        using var desk = new Desk();
        desk.AddEffect("snare", "Broken");
        ShowDevices(desk, "snare");
        desk.Studio.Play(0);
        Ui.Until(() => Mark(desk, "snare") is not null, "the mark");
        int Told() => desk.Said.Count(s => s.StartsWith("Broken (Snare) could not be loaded"));
        Assert.Equal(1, Told());
        Click(desk, "Try again");
        Ui.Until(() => Told() == 2, "the answer");
        Ui.Until(() => desk.Seen<Button>().Any(b => b.Content is "Try again" && b.IsEnabled), "another try");
        Assert.True(desk.Studio.Status?.Playing);
    });

    [Fact]
    public void With_other_settings_it_is_tried_again_by_itself() => Ui.Run(() =>
    {
        using var desk = new Desk();
        desk.AddEffect("snare", "Broken", "UzE=");
        desk.Studio.Play(0);
        Ui.Until(() => Mark(desk, "snare") is not null, "the mark");
        File.WriteAllText(Path.Combine(desk.Folder, "Broken.vst3.mended"), "");
        desk.AddEffect("snare", "Broken", "UzI=");
        Ui.Until(() => LastLoad(desk).Contains("snare/d1=UzI="), "the plug-in");
        desk.Window.ProjectView!.Refresh();
        Assert.Null(Mark(desk, "snare"));
    });

    [Fact]
    public void A_project_opened_again_tries_every_plug_in() => Ui.Run(() =>
    {
        using var desk = new Desk();
        desk.AddEffect("snare", "Broken");
        Desk.Done(Task.Run(() => desk.Studio.Engine.Prepare(desk.Project)), "the plug-ins");
        Assert.Equal(1, desk.Studio.Engine.LeftOut.Count);
        File.WriteAllText(Path.Combine(desk.Folder, "Broken.vst3.mended"), "");
        desk.Reopen();
        Desk.Done(Task.Run(() => desk.Studio.Engine.Prepare(desk.Project)), "the plug-ins");
        Assert.Equal(0, desk.Studio.Engine.LeftOut.Count);
        Assert.Contains("snare/d1=", LastLoad(desk));
    });

    [Fact]
    public void A_plug_in_that_is_not_installed_is_marked_too_unless_it_is_off() => Ui.Run(() =>
    {
        using var desk = new Desk();
        var gone = desk.Plugin("d1", "Gone");
        File.Delete(gone.Path);
        desk.PutChain("snare", new LaneChain([gone]));
        desk.Window.ProjectView!.Refresh();
        Assert.Equal("Gone is not installed on this computer.", Mark(desk, "snare"));
        desk.PutChain("snare", new LaneChain([gone with { Bypass = true }]));
        desk.Window.ProjectView!.Refresh();
        Assert.Null(Mark(desk, "snare"));
    });

    [Fact]
    public void One_that_takes_long_is_named_and_stopped_by_a_click_and_the_rest_plays() => Ui.Run(() =>
    {
        using var desk = new Desk();
        desk.AddEffect("kick", "Saturn 2");
        desk.AddEffect("snare", "Endless");
        desk.Studio.Play(0);
        Ui.Until(() => Says(desk, "Endless (Snare) has been loading for 30 s."), "the message");
        Assert.NotEqual(true, desk.Studio.Status?.Playing);
        Click(desk, "Stop it");
        Ui.Until(() => desk.Studio.Status?.Playing == true, "playback without it", 30);
        Assert.DoesNotContain(desk.Seen<Button>(), b => b.Content is "Stop it");
        Ui.Until(() => desk.Said.Any(s => s.StartsWith("Endless (Snare) was stopped after 30 s of loading. Playback goes without it.")), "what is said about it", 30);
        Assert.Equal("Endless was stopped after 30 s of loading.", Mark(desk, "snare"));
        Assert.StartsWith("load kick/d1=|", LastLoad(desk));
        Assert.Equal(2, desk.Studio.Plugins.Host.Generation);
        // Nothing is given up, and nothing is loaded over and over.
        Ui.Pump(1000);
        Assert.Equal(2, desk.Studio.Plugins.Host.Generation);
        Assert.True(desk.Studio.Status?.Playing);
    });

    [Fact]
    public void Added_while_the_song_plays_it_can_be_stopped_as_well() => Ui.Run(() =>
    {
        using var desk = new Desk();
        desk.AddEffect("kick", "Saturn 2");
        desk.Studio.Play(0);
        Ui.Until(() => desk.Studio.Status?.Playing == true, "playback");
        desk.AddEffect("snare", "Endless");
        Ui.Until(() => desk.Seen<Button>().Any(b => b.Content is "Stop it"), "the message");
        Click(desk, "Stop it");
        Ui.Until(() => desk.Studio.Plugins.Host.Generation == 2 && desk.Studio.Status?.Playing == true && desk.Said.Any(s => s.EndsWith("Playback goes on.")), "playback without it", 30);
        Assert.Equal("Endless was stopped after 30 s of loading.", Mark(desk, "snare"));
    });

    [Fact]
    public void Loading_is_waited_for_past_the_limit_for_everything_else() => Ui.Run(() =>
    {
        using var desk = new Desk();
        var host = desk.Studio.Plugins.Host;
        var limit = PluginHostClient.BusyLimit;
        PluginHostClient.BusyLimit = TimeSpan.FromSeconds(1);
        try
        {
            var endless = desk.Plugin("d1", "Endless");
            var load = host.CallAsync(Ops.LiveLoad, new LiveArrangement(null, [], [new("snare", [new("d1", endless.Path, endless.ClassId, "", false)])], [], [], 4, 1), TimeSpan.FromMilliseconds(400));
            Ui.Pump(3000);
            Assert.False(load.IsCompleted);
            Assert.True(host.Stop(new PluginSlow(HostStep.SettingsIn, "Endless", "snare", "d1", 30)));      // it went from one part of loading to the next
            Ui.Until(() => load.IsCompleted, "the end of it");
            Assert.IsType<PluginHostCrashedException>(load.Exception?.InnerException);
        }
        finally { PluginHostClient.BusyLimit = limit; }
    });

    /// <summary>An export's plug-in that is slow to load is waited for as well; only the user ends that.</summary>
    [Fact]
    public void A_render_waits_for_its_plugin_until_the_user_cancels_it() => Ui.Run(() =>
    {
        using var desk = new Desk();
        var host = desk.Studio.Plugins.Host;
        var limit = PluginHostClient.BusyLimit;
        PluginHostClient.BusyLimit = TimeSpan.FromSeconds(1);
        try
        {
            var never = desk.Plugin("i", "Never");
            var render = host.CallAsync(Ops.RenderNote, new RenderNoteArgs(new(never.Path, never.ClassId, ""), 60, 0.8, 0.1, Path.Combine(desk.Folder, "note.wav"), new RenderRules(), Name: "one"), TimeSpan.FromMilliseconds(400));
            Ui.Pump(3000);
            Assert.False(render.IsCompleted);
            Assert.True(host.EndRender("another"));             // that one is over: nothing is done
            Assert.True(host.Running);
            Assert.False(host.EndedByUser);
            Assert.True(host.EndRender("one"));
            Ui.Until(() => render.IsCompleted, "the end of it");
            Assert.IsType<PluginHostCrashedException>(render.Exception?.InnerException);
            Assert.True(host.EndedByUser);
        }
        finally { PluginHostClient.BusyLimit = limit; }
    });

    [Fact]
    public void One_that_is_through_by_then_is_not_stopped() => Ui.Run(() =>
    {
        using var desk = new Desk();
        desk.AddEffect("snare", "Saturn 2");
        desk.Studio.Play(0);
        Ui.Until(() => desk.Studio.Status?.Playing == true, "playback");
        Assert.False(desk.Studio.Plugins.Host.Stop(new PluginSlow(HostStep.Load, "Saturn 2", "snare", "d1", 30), () => Assert.Fail("it is not in that step")));
        Assert.Equal(1, desk.Studio.Plugins.Host.Generation);
    });

    [Fact]
    public void An_arrangement_loses_only_what_is_left_out()
    {
        LiveDevice Device(string id, string state = "") => new(id, id + ".vst3", "class", state, false);
        var left = new LeftOutPlugins();
        var whole = new LiveArrangement(null, [], [new("a", [Device("x"), Device("y")], Device("i")), new("b", [Device("x")])], [], [], 4, 1, [new("group:1", [Device("z")])], new("main", [Device("m")]));
        Assert.Same(whole, left.Without(whole));
        foreach (var (lane, d) in new[] { ("a", "x"), ("a", "i"), ("group:1", "z"), ("main", "m") }) Assert.True(left.Add(lane, LeftOutPlugins.Find(whole, lane, d)!, "failed"));
        Assert.False(left.Add("a", Device("x"), "failed"));
        var rest = left.Without(whole);
        Assert.Equal(["y"], rest.Lanes[0].Devices.Select(d => d.Id));
        Assert.Null(rest.Lanes[0].Instrument);
        Assert.Same(whole.Lanes[1], rest.Lanes[1]);
        Assert.Empty(rest.Groups![0].Devices);
        Assert.Empty(rest.Main!.Devices);
        // Other settings: another try.
        var other = whole with { Lanes = [whole.Lanes[0] with { Devices = [Device("x", "UzE=")] }] };
        Assert.Equal(["x"], left.Without(other).Lanes[0].Devices.Select(d => d.Id));
    }
}
