using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using AHS.Core.Automation;
using AHS.Desktop.Timeline;
using AHS.Osu.Effects;
using AHS.Plugins;
using AHS.Server;
using AHS.Server.Playback;
using Dot = AHS.Core.Automation.AutomationPoint;

namespace AHS.Desktop.Tests;

/// <summary>A group shows its automation as a track does: its volume and its devices' controls.</summary>
public sealed class GroupAutomationTests
{
    private const string Group = "group:g1";
    private static readonly Dot[] Dip = [new(1, 100), new(2, 40), new(3, 100)];

    /// <summary>The kick and the snare in a group (with a Utility, where a test wants one), and nothing to undo.</summary>
    private static Desk Open(bool folded = false, bool device = true)
    {
        var d = new Desk(height: 1300, midiTracks: 1);
        TrackGroups.Save(d.Project, [new TrackGroup("g1", "Drums", ["kick", "snare"], folded)]);
        if (device) d.PutChain(Group, new LaneChain([Utility()]));
        d.Studio.Changed();
        d.Timeline.Rebuild();
        d.Timeline.View.Set(0, 38);
        Ui.Pump(700);
        d.Studio.History.Reset();
        return d;
    }

    private static ChainDevice Utility() => new("d1", NativeDevices.UtilityPath, "", "Utility", "AHS", NativeDevices.DefaultState(NativeDevices.UtilityPath));

    private static void Select(Desk d, string lane)
    {
        Desk.Apart();
        d.Click(d.Row(lane).Head, 70, 12);
        Assert.Equal(lane, d.Editing.SelectedLane);
    }

    private static AutomationHead Show(Desk d)
    {
        Select(d, Group);
        d.Press(Key.A);
        Ui.Pump(30);
        Assert.True(d.Timeline.ShowsAutomation(Group));
        return d.Timeline.AutomationHeadOf(Group)!;
    }

    private static void Step(Desk d, bool undo)
    {
        Assert.True(undo ? d.Studio.Undo() : d.Studio.Redo());
        d.Window.ProjectView!.Refresh();
        Ui.Pump(600);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_shows_it_and_hides_it_and_the_choosers_offer_the_volume_and_the_devices(bool folded) => Ui.Run(() =>
    {
        using var d = Open(folded);
        double low = d.Height(Group);
        var head = Show(d);
        Assert.Equal(64, d.Height(Group));
        Assert.True(head.Stacked);
        Assert.Equal(["None", "Mixer", "Utility"], head.Device.Items().Select(i => i.Text));
        Assert.Equal(["Volume"], head.Control.Items().Select(i => i.Text));
        head.PickDevice("d1");
        Assert.Equal(NativeDevices.Parameters(NativeDevices.UtilityPath).Select(x => x.Title), head.Control.Items().Select(i => i.Text));
        // All of it is in the head, on the lowest row too.
        d.Timeline.SetRowHeight(Group, 28);
        Ui.Pump(30);
        Assert.Equal(46, d.Height(Group));
        Assert.False(head.Stacked);
        Assert.True(head.TranslatePoint(new(0, head.Bounds.Height), d.Row(Group).Head)!.Value.Y <= 46);
        d.Press(Key.A);
        Ui.Pump(30);
        Assert.Null(d.Timeline.AutomationHeadOf(Group));
        Assert.Equal(28, d.Height(Group));
        Assert.Equal(30, low);
    });

    [Fact]
    public void Without_devices_there_is_the_volume() => Ui.Run(() =>
    {
        using var d = Open(device: false);
        var head = Show(d);
        Assert.Equal(["None", "Mixer"], head.Device.Items().Select(i => i.Text));
        Assert.Equal(["Volume"], head.Control.Items().Select(i => i.Text));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_curve_is_drawn_undone_and_deleted(bool folded) => Ui.Run(() =>
    {
        using var d = Open(folded);
        Show(d);
        var track = d.Row(Group).Track;
        Desk.Apart();
        d.Click(d.At(track, d.Timeline.View.X(4), 20));
        Ui.Pump(600);
        Assert.Single(d.Curve(Group, "Volume"));
        Assert.Empty(d.Curve("kick", "Volume"));
        Assert.Contains((Group, "Volume", "On"), d.Timeline.AutomatedControls);
        Step(d, undo: true);
        Assert.Empty(d.Curve(Group, "Volume"));
        Step(d, undo: false);
        Assert.Single(d.Curve(Group, "Volume"));
        var clear = d.Timeline.AutomationHeadOf(Group)!.Menu().OfType<MenuItem>().Single(i => i.Tag is "Delete all automation of this group");
        Assert.True(clear.IsEnabled);
        clear.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Ui.Pump(600);
        Assert.Empty(d.Curve(Group, "Volume"));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_drawn_curve_is_heard_in_playback_and_in_the_export(bool folded) => Ui.Run(() =>
    {
        using var d = Open(folded, device: false);
        // Each hit's level, by its lane and its time in milliseconds.
        Dictionary<(string Lane, int Ms), double> Played()
        {
            var mix = new MixState("pattern", null, false, 1, 0, 1, [], [], [], null);
            var a = new ArrangementBuilder(d.Project, mix, 44100, ChainEndpoints.Read(d.Project), AutomationEndpoints.Read(d.Project)).Build();
            return a.Hits.ToDictionary(h => (a.Lanes[h.Lane].Id, (int)Math.Round(h.Time * 1000)), h => (double)h.Left * h.PostGain);
        }
        Dictionary<(string Lane, int Ms), double> Exported() => OsuEndpoints.Layers(d.Project, OsuEndpoints.SettingsOf(d.Project), render: false)
            .SelectMany(l => l.TimesMs.Select(t => ((Assert.Single(l.Tracks), (int)Math.Round(t)), l.Volume))).ToDictionary(x => x.Item1, x => x.Volume);
        var (played, exported) = (Played(), Exported());
        Assert.Equal(360, played.Count);
        Assert.Equal(played.Keys.Order(), exported.Keys.Order());

        Show(d);
        foreach (var (time, y) in new[] { (4.0, 16.0), (12.0, 48.0) })
        {
            Desk.Apart();
            d.Click(d.At(d.Row(Group).Track, d.Timeline.View.X(time), y));     // a new row after each edit
            Ui.Pump(600);
        }
        var points = d.Curve(Group, "Volume");
        Assert.Equal(2, points.Count);
        var (from, to) = (points[0], points[1]);
        Assert.True(from.Value - to.Value > 20, $"{from} to {to}");
        double Drawn(string lane, int ms) => lane == "hat" ? 1
            : (from.Value + (to.Value - from.Value) * Math.Clamp((ms / 1000.0 - from.Time) / (to.Time - from.Time), 0, 1)) / 100;
        void Heard(Dictionary<(string Lane, int Ms), double> before, Dictionary<(string Lane, int Ms), double> now, Func<string, int, double> level)
        {
            Assert.Equal(before.Count, now.Count);
            foreach (var (hit, was) in before) Assert.Equal(was * level(hit.Lane, hit.Ms), now[hit], 2e-4);
        }
        Heard(played, Played(), Drawn);
        Heard(exported, Exported(), Drawn);
        Step(d, undo: true);
        Step(d, undo: true);
        Heard(played, Played(), (_, _) => 1);
        Heard(exported, Exported(), (_, _) => 1);
    });

    [Fact]
    public void The_menus_of_its_head_and_of_a_devices_box_show_it() => Ui.Run(() =>
    {
        using var d = Open();
        d.Click(d.Row(Group).Head, 70, 12, MouseButton.Right);
        Ui.Pump(200);
        d.Click(d.Item("Show automation"), 30, 8);
        Ui.Pump(200);
        Assert.True(d.Timeline.ShowsAutomation(Group));
        d.Click(d.Row(Group).Head, 70, 12, MouseButton.Right);
        Ui.Pump(200);
        d.Click(d.Item("Hide automation"), 30, 8);
        Ui.Pump(200);
        Assert.False(d.Timeline.ShowsAutomation(Group));

        d.Editing.AskDetail(true);
        Ui.Pump(200);
        var box = d.Window.ProjectView!.Detail.GetVisualDescendants().OfType<DragBox>().First(b => b.ContextMenu is not null);
        box.ContextMenu!.ItemsSource!.OfType<MenuItem>().Single(i => i.Header is "Show automation").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Ui.Pump(200);
        Assert.True(d.Timeline.ShowsAutomation(Group));
        Assert.StartsWith("d1:", d.Timeline.AutomationOf(Group).DeviceKey!);
    });

    [Fact]
    public void A_tracks_automation_goes_onto_it_without_pan_and_pitch() => Ui.Run(() =>
    {
        using var d = Open();
        d.PutChain("kick", new LaneChain([Utility()]));
        d.PutCurve("kick", "Volume", Dip);
        d.PutCurve("kick", "Pan", new Dot(0, -1), new Dot(5, 1));
        d.PutCurve("kick", "Pitch", new Dot(0, 3));
        d.PutCurve("kick", "d1:0", new Dot(0, 0.2), new Dot(5, 0.7));
        d.Studio.Changed();
        Ui.Pump(600);
        void Menu(string track, string item)
        {
            Desk.Apart();
            d.Click(d.Row(track).Head, 70, 12, MouseButton.Right);
            Ui.Pump(200);
            d.Click(d.Item(item), 30, 8);
            Ui.Pump(200);
        }
        Menu("kick", "Copy all automation");
        Menu(Group, "Paste automation");
        Assert.Equal(Dip, d.Curve(Group, "Volume"));
        Assert.Equal(2, d.Curve(Group, "d1:0").Count);
        Assert.Empty(d.Curve(Group, "Pan"));
        Assert.Empty(d.Curve(Group, "Pitch"));
        Assert.Contains(d.Said, s => s.Contains("Left out, as groups have none: Pan, Pitch."));

        // The pan's curve alone: there is nowhere for it to go.
        d.Editing.SelectedLane = "kick";
        d.Editing.AutomationShown.Add("kick");
        d.Timeline.Rebuild();
        d.Timeline.AutomationOf("kick").Parameter = AutomationParameter.Pan;
        d.Timeline.CurveOf("kick")!.CopyCurve();
        Menu(Group, "Paste automation");
        Assert.Contains(d.Said, s => s.StartsWith("Nothing pasted. Left out, as groups have none: Pan.", StringComparison.Ordinal));
        Assert.Equal(AutomationParameter.Volume, d.Timeline.AutomationOf(Group).Parameter);

        // And back onto a track.
        Menu(Group, "Copy all automation");
        Menu("snare", "Paste automation");
        Assert.Equal(Dip, d.Curve("snare", "Volume"));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_group_that_goes_takes_its_curves_along_and_undo_brings_them_back(bool withItsTracks) => Ui.Run(() =>
    {
        using var d = Open();
        d.PutCurve(Group, "Volume", Dip);
        d.PutCurve(Group, "d1:0", new Dot(0, 0.2), new Dot(5, 0.7));
        AutomationEndpoints.SetOverride(d.Project, Group, AutomationParameter.Volume, true);
        d.Studio.Changed();
        Show(d).PickDevice("d1");
        Ui.Pump(700);
        d.Studio.History.Reset();
        if (withItsTracks) d.Timeline.DeleteTracks(["kick", "snare"]); else d.Timeline.UngroupSelected();
        Ui.Pump(600);
        void Gone()
        {
            Assert.Empty(TrackGroups.Load(d.Project));
            var file = AutomationEndpoints.Read(d.Project);
            Assert.False(file.Lanes.ContainsKey(Group) || file.Devices.ContainsKey(Group));
            Assert.Empty(file.Overridden);
        }
        Gone();
        Step(d, undo: true);
        Assert.Equal("Drums", Assert.Single(TrackGroups.Load(d.Project)).Name);
        Assert.Single(Chains.Read(d.Project).Of(Group).Devices);
        Assert.Equal(Dip, d.Curve(Group, "Volume"));
        Assert.Equal(2, d.Curve(Group, "d1:0").Count);
        Assert.True(AutomationEndpoints.Read(d.Project).IsOverridden(Group, AutomationParameter.Volume));
        Assert.True(d.Timeline.ShowsAutomation(Group));
        Assert.False(d.Studio.History.CanUndo);
        Step(d, undo: false);
        Gone();

        // The next group gets the same key and nothing else of the one before.
        d.Editing.SelectedLane = "hat";
        d.Timeline.GroupSelected();
        Ui.Pump(600);
        Assert.Equal(Group, Assert.Single(TrackGroups.Load(d.Project)).Key);
        Assert.False(d.Timeline.ShowsAutomation(Group));
        Assert.Null(d.Timeline.AutomationOf(Group).DeviceKey);
        Assert.Empty(d.Curve(Group, "Volume"));
    });

    [Fact]
    public void A_deleted_devices_curves_stay_listed_until_they_are_deleted_too() => Ui.Run(() =>
    {
        using var d = Open();
        d.PutCurve(Group, "d1:0", new Dot(0, 0.2), new Dot(5, 0.7));
        d.Studio.Changed();
        Show(d).PickDevice("d1");
        d.PutChain(Group, new LaneChain([]));
        d.Timeline.Rebuild();
        Ui.Pump(30);
        var head = d.Timeline.AutomationHeadOf(Group)!;
        Assert.Equal(["None", "Mixer", "Utility (deleted)"], head.Device.Items().Select(i => i.Text));
        AutomationEndpoints.Change(d.Project, f => AutomationMenu.ClearTrack(f, Group) > 0);
        d.Studio.Changed();
        Ui.Pump(50);
        Assert.Equal(["None", "Mixer"], d.Timeline.AutomationHeadOf(Group)!.Device.Items().Select(i => i.Text));
        Assert.Null(d.Timeline.AutomationOf(Group).DeviceKey);
    });

    [Fact]
    public void Of_two_groups_made_one_the_one_with_automation_stays() => Ui.Run(() =>
    {
        using var d = new Desk(midiTracks: 1);
        TrackGroups.Save(d.Project, [new TrackGroup("g1", "One", ["kick"]), new TrackGroup("g2", "Two", ["snare"])]);
        d.PutCurve("group:g2", "Volume", Dip);
        d.Studio.Changed();
        d.Timeline.Rebuild();
        d.Editing.SelectedLane = "group:g1";
        d.Editing.PickAlso("group:g2");
        d.Timeline.GroupSelected();
        Assert.Equal("Two", Assert.Single(TrackGroups.Load(d.Project)).Name);
        Assert.Equal(Dip, d.Curve("group:g2", "Volume"));
    });

    [Fact]
    public void A_knob_turned_in_a_window_comes_up_and_is_recorded() => Ui.Run(() =>
    {
        using var d = Open(device: false);
        d.PutChain(Group, new LaneChain([d.Plugin("d1", "Pro-Q 3")]));
        KnobMove Move(bool began, double value, double time) => new(Group, "d1", 7, "Drive", 0, true, began, !began, true, 0.2, [new(time, value)]);
        // Not shown: nothing is recorded, and the row opens on that knob.
        d.Timeline.Knobs.Moved(Move(true, 0.8, 4));
        d.Timeline.Knobs.Moved(Move(false, 0.8, 4.5));
        Assert.Empty(d.Curve(Group, "d1:7"));
        Show(d);
        Assert.Equal("d1:7", d.Timeline.AutomationOf(Group).DeviceKey);
        d.Timeline.Knobs.Moved(Move(true, 0.8, 4));
        d.Timeline.Knobs.Moved(Move(false, 0.6, 4.5));
        Assert.NotEmpty(d.Curve(Group, "d1:7"));
        Ui.Pump(600);
        Step(d, undo: true);
        Assert.Empty(d.Curve(Group, "d1:7"));
    });

    [Fact]
    public void The_row_and_its_curve_are_there_after_the_project_opens_again() => Ui.Run(() =>
    {
        using var d = Open();
        d.PutCurve(Group, "Volume", Dip);
        d.Studio.Changed();
        Show(d);
        Ui.Pump(1000);
        d.Reopen();
        Assert.True(d.Timeline.ShowsAutomation(Group));
        Assert.NotNull(d.Timeline.CurveOf(Group));
        Assert.Equal(64, d.Height(Group));
        Assert.Contains((Group, "Volume", "On"), d.Timeline.AutomatedControls);
        Assert.Equal(Dip, d.Curve(Group, "Volume"));
    });

    [Fact]
    public void All_tracks_fitted_to_the_height_leave_it_room() => Ui.Run(() =>
    {
        using var d = Open();
        Show(d);
        d.Press(Key.H);
        Ui.Pump(50);
        Assert.Equal(64, d.Height(Group));
        var scroll = d.Row(Group).Head.GetVisualAncestors().OfType<ScrollViewer>().First();
        Assert.True(scroll.Extent.Height <= scroll.Viewport.Height + 1, $"{scroll.Extent.Height} in {scroll.Viewport.Height}");
    });
}
