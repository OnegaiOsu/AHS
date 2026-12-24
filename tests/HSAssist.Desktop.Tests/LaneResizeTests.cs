using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.VisualTree;
using HSAssist.Desktop.Timeline;
using HSAssist.Osu.Effects;
using HSAssist.Server.Playback;
using HSAssist.Server;

namespace HSAssist.Desktop.Tests;

/// <summary>A track's height is changed at the bottom edge of its head and nowhere else: not from a list or a menu that hangs below it (issue 12).</summary>
public sealed class LaneResizeTests
{
    private const string Kick = "kick";

    private static Dictionary<string, double> Heights(Desk d) => d.Timeline.RowKeys.ToDictionary(k => k, d.Height);

    /// <summary>A track with its automation open at a height, on its volume, with so many built-in devices.</summary>
    private static AutomationHead Automation(Desk d, string lane, double height, int devices = 0)
    {
        for (int i = 0; i < devices; i++)
            Assert.True(Chains.AddDevice(d.Project, d.Studio.Plugins, lane, i % 2 == 0 ? NativeDevices.UtilityPath : NativeDevices.LimiterPath, "", null).IsCompletedSuccessfully);
        d.Editing.AutomationShown.Add(lane);
        d.Timeline.Rebuild();
        d.Timeline.SetRowHeight(lane, height);
        Ui.Pump(30);
        Assert.Equal(height, d.Height(lane));
        return d.Timeline.AutomationHeadOf(lane)!;
    }

    private static void OnVolume(AutomationHead head, AutomationTarget target)
    {
        if (target.AutomatedOnly) head.ToggleAutomatedOnly();
        head.PickDevice(AutomationMenu.Mixer);
        Ui.Pump();
    }

    /// <summary>Opens a list by a click on its button; its rows, then the command under them.</summary>
    private static List<(ChooserRows Rows, int Index)> Open(Desk d, Chooser chooser)
    {
        d.Click(chooser, chooser.Bounds.Width / 2, chooser.Bounds.Height / 2);
        Ui.Pump(30);
        Assert.True(chooser.IsOpen, "A click on the button opens the list.");
        return [.. chooser.List.GetVisualDescendants().OfType<ChooserRows>().SelectMany(r => Enumerable.Range(0, r.Items.Count).Select(i => (r, i)))];
    }

    private static Point Middle(Desk d, (ChooserRows Rows, int Index) row) => d.At(row.Rows, 50, (row.Index + 0.5) * Chooser.RowHeight);

    [Theory]
    [InlineData(46, false)]
    [InlineData(64, false)]
    [InlineData(46, true)]
    [InlineData(64, true)]
    public void A_click_on_any_row_of_either_list_picks_it_and_every_track_keeps_its_height(double height, bool up) => Ui.Run(() =>
    {
        // Upwards: a list too long for the room under a track at the bottom.
        using var d = new Desk(midiTracks: up ? 5 : 0);
        string lane = up ? Midi.MidiStore.LaneOf(d.Studio.Midi.Tracks[^1].Id) : Kick;
        var head = Automation(d, lane, height, devices: 11);
        if (up) { d.Timeline.ScrollToEnd(); Ui.Pump(30); }
        var target = d.Timeline.AutomationOf(lane);
        var heights = Heights(d);
        foreach (var chooser in new[] { head.Device, head.Control })
        {
            // The mixer's controls are too few to need the room above: more of them, for the list alone.
            if (chooser == head.Control) { var mixer = chooser.Items; chooser.Items = () => [.. Enumerable.Repeat(mixer(), 13 / mixer().Count).SelectMany(m => m)]; }
            ChooserItem? picked = null;
            chooser.Picked += i => picked = i;
            OnVolume(head, target);
            int rows = Open(d, chooser).Count;
            chooser.Close();
            Assert.True(rows > 10);
            for (int i = 0; i < rows; i++)
            {
                OnVolume(head, target);
                var list = Open(d, chooser);
                Assert.Equal(up, d.At(chooser.List, 0, 0).Y < d.At(chooser, 0, 0).Y);
                var (row, index) = list[i];
                var item = row.Items[index];
                bool command = i == rows - 1, only = target.AutomatedOnly;
                picked = null;
                var at = Middle(d, (row, index));
                d.Click(at);
                Assert.False(chooser.IsOpen, $"Row {i} of {chooser} at {at} was clicked and the list is still open.");
                if (command) Assert.NotEqual(only, target.AutomatedOnly); else Assert.Same(item, picked);
                // Nothing is in the hand after it either.
                d.Move(at + new Vector(0, 25));
                d.Move(at - new Vector(0, 25));
                Assert.Equal(heights, Heights(d));
            }
        }
    });

    [Fact]
    public void A_press_that_slips_to_the_next_row_picks_that_one_and_moves_no_track() => Ui.Run(() =>
    {
        using var d = new Desk();
        var head = Automation(d, Kick, 64, devices: 6);
        var order = d.Studio.TrackOrder();
        var heights = Heights(d);
        ChooserItem? picked = null;
        head.Device.Picked += i => picked = i;
        for (int i = 0; i < 5; i++)
        {
            OnVolume(head, d.Timeline.AutomationOf(Kick));
            var list = Open(d, head.Device);
            var wanted = list[i + 1].Rows.Items[list[i + 1].Index];
            d.Drag(Middle(d, list[i]), Middle(d, list[i + 1]));
            Assert.Same(wanted, picked);
            Assert.False(head.Device.IsOpen);
        }
        Assert.Equal(order, d.Studio.TrackOrder());
        Assert.Equal(heights, Heights(d));
    });

    [Fact]
    public void A_long_list_scrolls_by_its_bar_and_by_the_wheel_and_the_arrangement_stays() => Ui.Run(() =>
    {
        using var d = new Desk();
        var head = Automation(d, Kick, 64);
        head.Control.Items = () => [.. Enumerable.Range(0, 60).Select(i => new ChooserItem($"Control {i}", i))];
        var order = d.Studio.TrackOrder();
        var heights = Heights(d);
        var (start, zoom) = (d.Timeline.View.Start, d.Timeline.View.PxPerSec);
        Open(d, head.Control);
        var scroll = head.Control.List.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Content is ChooserRows);
        var bar = scroll.GetVisualDescendants().OfType<ScrollBar>().First(b => b.Orientation == Avalonia.Layout.Orientation.Vertical);
        d.Move(d.At(bar, bar.Bounds.Width / 2, 10));
        Ui.Pump(400);       // the bar grows under the pointer
        var thumb = bar.GetVisualDescendants().OfType<Thumb>().First();
        var from = d.At(thumb, thumb.Bounds.Width / 2, thumb.Bounds.Height / 2);
        d.Drag(from, from + new Vector(0, 120));
        Assert.True(scroll.Offset.Y > 100, $"The bar was dragged and the list is at {scroll.Offset.Y}.");
        double now = scroll.Offset.Y;
        d.Wheel(d.At(scroll, 40, 60), 1);
        Assert.True(scroll.Offset.Y < now);
        // The keys that zoom and scroll the arrangement do nothing to it from in here.
        foreach (var keys in new[] { RawInputModifiers.Control, RawInputModifiers.Shift, RawInputModifiers.Alt }) d.Wheel(d.At(scroll, 40, 60), 1, keys);
        Assert.True(head.Control.IsOpen);
        head.Control.Close();
        Ui.Pump();
        Assert.Equal(order, d.Studio.TrackOrder());
        Assert.Equal(heights, Heights(d));
        Assert.Equal((start, zoom), (d.Timeline.View.Start, d.Timeline.View.PxPerSec));
    });

    [Fact]
    public void The_list_keeps_the_keys_after_a_press_beside_its_rows() => Ui.Run(() =>
    {
        using var d = new Desk();
        var head = Automation(d, Kick, 64);
        head.Control.Items = () => [.. Enumerable.Range(0, 60).Select(i => new ChooserItem($"Control {i}", i))];
        head.Control.Every = null;
        Open(d, head.Control);
        Assert.True(head.Control.Filter.IsFocused);
        // On the list's own edge, above the filter.
        d.Click(head.Control.List, 60, 2);
        Assert.True(head.Control.IsOpen);
        d.Type("59");
        Assert.Equal("59", head.Control.Filter.Text);
        Assert.Equal("Control 59", Assert.Single(head.Control.Listed).Text);
    });

    [Theory]
    [InlineData("kick", 64, false)]
    [InlineData("kick", 28, false)]
    [InlineData("kick", 64, true)]
    [InlineData("kick", 46, true)]
    [InlineData("song", 70, false)]
    [InlineData(MainTrack.Id, 52, false)]
    [InlineData("midi", 64, false)]
    [InlineData("midi", 28, false)]
    public void The_bottom_edge_of_a_head_changes_its_track_until_it_is_let_go(string key, double height, bool automation) => Ui.Run(() =>
    {
        using var d = new Desk(midiTracks: 1);
        if (key == "midi") key = Midi.MidiStore.LaneOf(d.Studio.Midi.Tracks[0].Id);
        if (automation) Automation(d, key, height); else { d.Timeline.SetRowHeight(key, height); d.Timeline.Rebuild(); }
        Ui.Pump(30);
        var others = Heights(d);
        Assert.Equal(height, others[key]);
        others.Remove(key);
        // Every place across the edge does it, whatever lies above it.
        int grabbed = 0;
        for (double x = 4; x < TimelinePanel.HeadWidth - 2; x += 12)
        {
            var head = d.Row(key).Head;
            var at = d.At(head, x, head.Bounds.Height - 1.5);
            d.Drag(at, at + new Vector(0, 40));
            Assert.Equal(height + 40, d.Height(key));
            // Let go: the pointer moves on alone.
            d.Move(at + new Vector(0, 90));
            Assert.Equal(height + 40, d.Height(key));
            at = d.At(d.Row(key).Head, x, d.Height(key) - 1.5);
            d.Drag(at, at - new Vector(0, 40));
            Assert.Equal(height, d.Height(key));
            grabbed++;
        }
        Assert.True(grabbed > 15);
        Assert.All(others, o => Assert.Equal(o.Value, d.Height(o.Key)));
    });

    [Fact]
    public void The_choosers_are_theirs_to_the_last_pixel() => Ui.Run(() =>
    {
        using var d = new Desk();
        foreach (double height in new[] { 46.0, 64.0 })
        {
            var head = Automation(d, Kick, height);
            foreach (var chooser in new[] { head.Device, head.Control })
            {
                d.Click(chooser, 30, chooser.Bounds.Height - 0.5);
                Assert.True(chooser.IsOpen, $"The last line of the {(chooser == head.Device ? "device" : "control")} button on a track {height} high.");
                chooser.Close();
                Ui.Pump();
                Assert.Equal(height, d.Height(Kick));
            }
        }
    });

    [Fact]
    public void A_resize_ends_when_the_mouse_is_taken_away() => Ui.Run(() =>
    {
        using var d = new Desk();
        IPointer? pointer = null;
        d.Timeline.AddHandler(InputElement.PointerMovedEvent, (_, e) => pointer = e.Pointer, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        var head = d.Row(Kick).Head;
        var at = d.At(head, 60, head.Bounds.Height - 1.5);
        d.Drag(at, at + new Vector(0, 20), letGo: false);
        Assert.Equal(84, d.Height(Kick));
        pointer!.Capture(null);
        Ui.Pump();
        d.Move(at + new Vector(0, 10), pressed: true);
        d.Move(at + new Vector(0, -10));
        d.Move(at + new Vector(0, 60));
        Assert.Equal(84, d.Height(Kick));
        d.Up(at + new Vector(0, 60));
        // And the next one works.
        at = d.At(d.Row(Kick).Head, 60, d.Height(Kick) - 1.5);
        d.Drag(at, at - new Vector(0, 20));
        Assert.Equal(64, d.Height(Kick));
    });

    [Fact]
    public void A_track_drag_ends_when_the_mouse_is_taken_away() => Ui.Run(() =>
    {
        using var d = new Desk();
        IPointer? pointer = null;
        d.Timeline.AddHandler(InputElement.PointerMovedEvent, (_, e) => pointer = e.Pointer, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        var order = d.Studio.TrackOrder();
        var at = d.At(d.Row(Kick).Head, 60, 36);
        d.Drag(at, at + new Vector(0, 100), letGo: false);
        pointer!.Capture(null);
        Ui.Pump();
        d.Move(at + new Vector(0, 150));
        d.Up(at + new Vector(0, 150));
        Assert.Equal(order, d.Studio.TrackOrder());
        // The drag itself still works.
        d.Drag(at, at + new Vector(0, 100));
        Assert.Equal(["snare", "kick", "hat"], d.Studio.TrackOrder());
    });

    [Theory]
    [InlineData("kick", "Duplicate")]
    [InlineData("kick", "Delete")]
    [InlineData("kick", "Group")]
    [InlineData("midi", "Duplicate")]
    [InlineData("midi", "Delete")]
    [InlineData(MainTrack.Id, "Show automation")]
    public void An_item_of_a_heads_menu_does_what_it_says_and_resizes_nothing(string key, string item) => Ui.Run(() =>
    {
        using var d = new Desk(midiTracks: 1);
        if (key == "midi") key = Midi.MidiStore.LaneOf(d.Studio.Midi.Tracks[0].Id);
        int tracks = d.Studio.TrackOrder().Count;
        var heights = Heights(d);
        d.Click(d.Row(key).Head, 60, 30, MouseButton.Right);
        Ui.Pump(200);
        var entry = d.Item(item);
        var at = d.At(entry, 30, entry.Bounds.Height / 2);
        d.Click(at);
        Ui.Pump(200);
        switch (item)
        {
            case "Duplicate": Assert.Equal(tracks + 1, d.Studio.TrackOrder().Count); break;
            case "Delete": Assert.Equal(tracks - 1, d.Studio.TrackOrder().Count); break;
            case "Group": Assert.Contains(d.Timeline.RowKeys, k => k.StartsWith("group:", StringComparison.Ordinal)); break;
            default: Assert.NotNull(d.Timeline.AutomationHeadOf(key)); heights[key] = 64; break;
        }
        d.Move(at + new Vector(0, 30));
        Assert.All(heights.Where(h => d.Timeline.RowKeys.Contains(h.Key)), h => Assert.Equal(h.Value, d.Height(h.Key)));
    });

    [Fact]
    public void Dragging_on_the_curve_draws_and_resizes_nothing() => Ui.Run(() =>
    {
        using var d = new Desk();
        Automation(d, Kick, 64);
        var heights = Heights(d);
        foreach (double y in new[] { 1.0, 20, 40, 58, 61, 63 })
        {
            // The first point makes the heads anew, and the curve with them.
            Point On(double x) => d.At(d.Timeline.CurveOf(Kick)!, x, y);
            Desk.Apart();
            d.Drag(On(100), On(300) + new Vector(0, 80));
            Desk.Apart();
            d.Drag(On(400), On(600) - new Vector(0, 80), RawInputModifiers.Shift);
        }
        Assert.True(AutomationEndpoints.Read(d.Project).Has(Kick, HSAssist.Core.Automation.AutomationParameter.Volume));
        Assert.Equal(heights, Heights(d));
    });
}
