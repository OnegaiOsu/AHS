using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using AHS.Core.Automation;
using AHS.Desktop.Timeline;
using AHS.Plugins;
using AHS.Server;
using Dot = AHS.Core.Automation.AutomationPoint;

namespace AHS.Desktop.Tests;

/// <summary>Ctrl+C, X, V and D on automation, and what the tracks' menus copy, with the keys and the mouse of the window.</summary>
public sealed class CopyAutomationTests
{
    private const RawInputModifiers Ctrl = RawInputModifiers.Control;
    private static readonly Dot[] Dip = [new(1, 100), new(2, 40), new(3, 100)];
    private static readonly Dot[] Sweep = [new(1, 0.2), new(3, 0.9)];

    private static Dot[] At(double time, params Dot[] points) => [.. points.Select(p => p with { Time = p.Time + time })];
    private static double Value(IReadOnlyList<Dot> curve, double time, double without = 100) => Math.Round(new AutomationCurve(curve, 0).At(time, without), 6);

    /// <summary>A desk with 30 s in view and room for every track, and nothing to undo.</summary>
    private static Desk Open(int midiTracks = 0, Action<Desk>? with = null)
    {
        var d = new Desk(height: 1300, midiTracks: midiTracks);
        with?.Invoke(d);
        d.Timeline.View.Set(0, 38);
        d.Timeline.Rebuild();
        Ui.Pump(30);
        d.Studio.History.Reset();
        return d;
    }

    private static string Midi(Desk d, int track) => Desktop.Midi.MidiStore.LaneOf(d.Studio.Midi.Tracks[track].Id);

    /// <summary>Clicks a track's name, and rests the mouse below the tracks: no head's tooltip opens over them (here it would be in the window).</summary>
    private static void Select(Desk d, string lane)
    {
        Desk.Apart();
        d.Click(d.Row(lane).Head, 60, 10);
        d.Move(new Point(900, 1100));
        Assert.Equal(lane, d.Editing.SelectedLane);
    }

    /// <summary>Selects a track and shows its automation (the key A).</summary>
    private static void Show(Desk d, string lane, AutomationParameter mixer = AutomationParameter.Volume)
    {
        Select(d, lane);
        d.Press(Key.A);
        d.Timeline.AutomationOf(lane).Parameter = mixer;
        Ui.Pump(20);
        Assert.NotNull(d.Timeline.AutomationHeadOf(lane));
    }

    /// <summary>Ctrl+drag over a track's points.</summary>
    private static void Band(Desk d, string lane, double from, double to)
    {
        var track = d.Row(lane).Track;
        double y = track.Bounds.Height / 2;
        d.Drag(d.At(track, d.Timeline.View.X(from), y), d.At(track, d.Timeline.View.X(to), y), Ctrl);
    }

    private static string Press(Desk d, Key key, RawInputModifiers keys = Ctrl)
    {
        d.Said.Clear();
        d.Press(key, keys);
        return d.Said.LastOrDefault() ?? "";
    }

    private static string Pick(Desk d, string lane, string item)
    {
        Desk.Apart();
        d.Click(d.Row(lane).Head, 60, 10, MouseButton.Right);
        Ui.Pump(150);
        var entry = d.Item(item);
        Assert.True(entry.IsEnabled, item);
        d.Said.Clear();
        d.Click(d.At(entry, 30, entry.Bounds.Height / 2));
        Ui.Pump(150);
        return d.Said.LastOrDefault() ?? "";
    }

    /// <summary>One Ctrl+Z brings everything back to how it was, and no step is left.</summary>
    private static void OneStep(Desk d, Action before)
    {
        d.Press(Key.Z, Ctrl);
        before();
        Assert.False(d.Studio.History.CanUndo);
    }

    // ---- Selected points ----------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Selected_points_go_onto_the_curve_another_track_shows_at_the_start_point(bool midi) => Ui.Run(() =>
    {
        using var d = Open(midi ? 2 : 0, d => d.PutCurve(midi ? Midi(d, 0) : "kick", "Volume", [.. Dip, new(6, 70)]));
        var (from, to) = midi ? (Midi(d, 0), Midi(d, 1)) : ("kick", "snare");
        Show(d, to);
        Show(d, from);
        Band(d, from, 0.4, 4);
        Assert.Equal("Copied 3 points.", Press(d, Key.C));
        d.StartAt(10);
        Select(d, to);
        Assert.Null(d.Editing.PickedPoints);
        Assert.Equal($"Pasted 3 points on {d.Studio.NameOf(to)} Volume.", Press(d, Key.V));
        Assert.Equal(At(9, Dip), d.Curve(to, "Volume"));
        Assert.Equal([.. At(9, Dip)], d.Editing.PickedPoints!.Points);      // the pasted ones are selected: they can be moved on
        Assert.Equal([.. Dip, new(6, 70)], d.Curve(from, "Volume"));
        OneStep(d, () => Assert.Empty(d.Curve(to, "Volume")));
    });

    [Fact]
    public void Points_onto_another_control_keep_their_shape_and_what_is_around_them_stays() => Ui.Run(() =>
    {
        using var d = Open(with: d => { d.PutCurve("kick", "Volume", new(1, 100), new(2, 52.5), new(3, 5)); d.PutCurve("snare", "Pan", new Dot(0, 0.5)); });
        Show(d, "snare", AutomationParameter.Pan);
        Show(d, "kick");
        Band(d, "kick", 0.4, 4);
        Press(d, Key.C);
        d.StartAt(10);
        Select(d, "snare");
        Assert.Equal("Pasted 3 points on Snare Pan.", Press(d, Key.V));
        var pan = d.Curve("snare", "Pan");
        Assert.Equal([0.5, 0.5, 1, 0, -1, 0.5, 0.5], new[] { 5, 9.99, 10, 11, 12, 12.01, 20 }.Select(t => Value(pan, t)));
        OneStep(d, () => Assert.Equal([new(0, 0.5)], d.Curve("snare", "Pan")));
    });

    [Fact]
    public void Ctrl_X_takes_the_points_out_and_Ctrl_V_puts_them_elsewhere_on_the_curve() => Ui.Run(() =>
    {
        using var d = Open(with: d => d.PutCurve("kick", "Volume", [new(0, 100), .. Dip, new(20, 100)]));
        Show(d, "kick");
        Band(d, "kick", 1.6, 2.4);
        Assert.Equal("Cut 1 point.", Press(d, Key.X));
        Assert.Equal([new(0, 100), new(1, 100), new(3, 100), new(20, 100)], d.Curve("kick", "Volume"));
        d.StartAt(8);
        Assert.Equal("Pasted 1 point on Kick Volume.", Press(d, Key.V));
        var curve = d.Curve("kick", "Volume");
        Assert.Contains(new Dot(8, 40), curve);
        Assert.Equal([100, 100, 100, 100], new[] { 2, 7.9, 8.1, 15 }.Select(t => Value(curve, t)));
        d.Press(Key.Z, Ctrl);
        Assert.Equal(4, d.Curve("kick", "Volume").Count);
        OneStep(d, () => Assert.Equal([new(0, 100), .. Dip, new(20, 100)], d.Curve("kick", "Volume")));
    });

    [Fact]
    public void Ctrl_D_puts_the_points_again_right_after_themselves_each_time() => Ui.Run(() =>
    {
        using var d = Open(with: d => d.PutCurve("kick", "Volume", Dip));
        Show(d, "kick");
        Band(d, "kick", 0.4, 4);
        Assert.Equal("Duplicated 3 points.", Press(d, Key.D));
        Press(d, Key.D);
        Assert.Equal([100, 40, 100, 40, 100, 40, 100, 100], Enumerable.Range(1, 8).Select(t => Value(d.Curve("kick", "Volume"), t)));
        Assert.Equal(3, d.Project.Instruments.Count);       // no track was duplicated
        d.Press(Key.Z, Ctrl);
        Assert.Equal(5, d.Curve("kick", "Volume").Count);
        OneStep(d, () => Assert.Equal(Dip, d.Curve("kick", "Volume")));
    });

    // ---- One curve ----------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void With_nothing_selected_the_curve_that_is_shown_is_copied(bool midi) => Ui.Run(() =>
    {
        using var d = Open(midi ? 2 : 0, d => d.PutCurve(midi ? Midi(d, 0) : "kick", "Volume", Dip));
        var (from, to) = midi ? (Midi(d, 0), Midi(d, 1)) : ("kick", "snare");
        d.PutCurve(to, "Volume", new Dot(0, 20), new Dot(30, 80));
        d.PutCurve(to, "Pan", new Dot(0, -1));
        d.Studio.History.Reset();
        Show(d, from);
        d.StartAt(12);
        Assert.Equal($"Copied {d.Studio.NameOf(from)} Volume (3 points).", Press(d, Key.C));
        // The other track shows none: its volume comes up, and the curve lands where it was, not at the start point.
        Select(d, to);
        Assert.Equal($"Pasted {d.Studio.NameOf(from)} Volume onto {d.Studio.NameOf(to)} Volume.", Press(d, Key.V));
        Assert.NotNull(d.Timeline.AutomationHeadOf(to));
        Assert.Equal(Dip, d.Curve(to, "Volume"));
        Assert.Equal([new(0, -1)], d.Curve(to, "Pan"));
        OneStep(d, () => Assert.Equal([new(0, 20), new(30, 80)], d.Curve(to, "Volume")));
    });

    [Fact]
    public void A_plugins_curve_goes_to_the_same_plugin_and_nowhere_else() => Ui.Run(() =>
    {
        using var d = Open(with: d =>
        {
            d.PutChain("kick", new LaneChain([d.Plugin("a", "EQ")]));
            d.PutChain("snare", new LaneChain([d.Plugin("r", "Reverb"), d.Plugin("b", "EQ")]));
            d.PutChain("hat", new LaneChain([d.Plugin("a", "Reverb")]));     // the same id, another plug-in
            d.PutCurve("kick", "a:7", Sweep);
        });
        d.Timeline.ShowDeviceAutomation("kick", "a:7");
        Ui.Pump(30);
        Select(d, "kick");
        Assert.Equal("Copied Kick EQ: Gain (2 points).", Press(d, Key.C));
        Select(d, "hat");
        Assert.Equal("Nothing pasted. Left out, as Closed hat does not have the plug-in: EQ: Gain.", Press(d, Key.V));
        Assert.Null(d.Timeline.AutomationHeadOf("hat"));
        Assert.False(d.Studio.History.CanUndo);
        Select(d, "snare");
        Assert.Equal("Pasted Kick EQ: Gain onto Snare EQ: Gain.", Press(d, Key.V));
        Assert.Equal(Sweep, d.Curve("snare", "b:7"));
        Assert.Equal("b:7", d.Timeline.AutomationOf("snare").DeviceKey);
        OneStep(d, () => Assert.Empty(d.Curve("snare", "b:7")));
    });

    // ---- A whole track --------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void All_automation_of_a_track_goes_onto_another_through_their_menus(bool midi) => Ui.Run(() =>
    {
        using var d = Open(midi ? 3 : 0, d =>
        {
            string[] tracks = midi ? [Midi(d, 0), Midi(d, 1), Midi(d, 2)] : ["kick", "snare", "hat"];
            LaneChain With(string plugin) => midi ? new LaneChain([]) { Instrument = d.Plugin("instrument", plugin) } : new LaneChain([d.Plugin("d1", plugin)]);
            d.PutChain(tracks[0], With("Synth"));
            d.PutChain(tracks[1], With("Synth"));
            d.PutChain(tracks[2], With("Piano"));
            d.PutCurve(tracks[0], "Volume", Dip);
            d.PutCurve(tracks[0], midi ? "instrument:7" : "d1:7", Sweep);
            d.PutCurve(tracks[2], "Volume", new Dot(0, 50));
            d.PutCurve(tracks[2], "Pitch", new Dot(0, 3));
        });
        var (from, same, other) = midi ? (Midi(d, 0), Midi(d, 1), Midi(d, 2)) : ("kick", "snare", "hat");
        string key = midi ? "instrument:7" : "d1:7";
        Assert.Equal($"Copied 2 automation curves of {d.Studio.NameOf(from)}.", Pick(d, from, "Copy all automation"));
        Assert.Equal($"Pasted 2 automation curves onto {d.Studio.NameOf(same)}.", Pick(d, same, "Paste automation"));
        Assert.Equal(Dip, d.Curve(same, "Volume"));
        Assert.Equal(Sweep, d.Curve(same, key));
        OneStep(d, () => Assert.Empty(d.Curve(same, "Volume").Concat(d.Curve(same, key))));
        d.Studio.History.Reset();
        // Another plug-in there: its curve stays behind and is named, the rest goes, and what was not copied stays.
        Assert.Equal($"Pasted 1 automation curve onto {d.Studio.NameOf(other)}. Left out, as {d.Studio.NameOf(other)} does not have the plug-in: Synth: Gain.", Pick(d, other, "Paste automation"));
        Assert.Equal(Dip, d.Curve(other, "Volume"));
        Assert.Empty(d.Curve(other, key));
        Assert.Equal([new(0, 3)], d.Curve(other, "Pitch"));
        OneStep(d, () => Assert.Equal([new(0, 50)], d.Curve(other, "Volume")));
        // By the key too: it was the last thing copied.
        Select(d, same);
        Assert.Equal($"Pasted 2 automation curves onto {d.Studio.NameOf(same)}.", Press(d, Key.V));
    });

    [Fact]
    public void A_track_without_automation_has_none_to_copy_and_Main_takes_some() => Ui.Run(() =>
    {
        using var d = Open(with: d => d.PutCurve("kick", "Volume", Dip));
        d.Click(d.Row("snare").Head, 60, 10, MouseButton.Right);
        Ui.Pump(150);
        Assert.False(d.Item("Copy all automation").IsEnabled);
        d.Press(Key.Escape);
        Ui.Pump(150);
        Pick(d, "kick", "Copy all automation");
        Assert.Equal("Pasted 1 automation curve onto Main.", Pick(d, Server.Playback.MainTrack.Id, "Paste automation"));
        Assert.Equal(Dip, d.Curve(Server.Playback.MainTrack.Id, "Volume"));
    });

    [Fact]
    public void The_curves_own_menu_copies_and_pastes_the_same_things() => Ui.Run(() =>
    {
        using var d = Open(with: d => d.PutCurve("kick", "Volume", Dip));
        Show(d, "snare", AutomationParameter.Pan);
        Show(d, "kick");
        void Menu(string lane, string item)
        {
            Desk.Apart();
            d.Click(d.Row(lane).Track, d.Timeline.View.X(5), d.Row(lane).Track.Bounds.Height / 2, MouseButton.Right);
            Ui.Pump(150);
            var entry = d.Item(item);
            d.Click(d.At(entry, 30, entry.Bounds.Height / 2));
            Ui.Pump(150);
        }
        Menu("kick", "Copy this curve (3 points)");
        Menu("snare", "Paste Kick Volume here");
        Assert.Equal([1, Math.Round(-1 + 35 / 95.0 * 2, 6), 1], new[] { 1.0, 2, 3 }.Select(t => Value(d.Curve("snare", "Pan"), t)));
        OneStep(d, () => Assert.Empty(d.Curve("snare", "Pan")));
    });

    // ---- What a key is for --------------------------------------------------------------------------

    [Fact]
    public void Points_come_first_then_a_time_range_then_the_curve_and_what_was_copied_last_is_pasted() => Ui.Run(() =>
    {
        using var d = Open(with: d => d.PutCurve("kick", "Volume", Dip));
        Show(d, "kick");
        Assert.Equal("Copied Kick Volume (3 points).", Press(d, Key.C));
        d.Editing.Select(new Span(4, 6), ["kick"]);
        Assert.Equal("Copied 2 hits from 1 lane and 1 automation curve.", Press(d, Key.C));
        d.Editing.Select(null, null);
        d.StartAt(10.5);
        Select(d, "snare");
        Assert.StartsWith("Pasted 2 hits", Press(d, Key.V));
        d.Editing.Select(null, null);
        Band(d, "kick", 0.4, 4);
        Assert.Equal("Copied 3 points.", Press(d, Key.C));
        d.StartAt(20);
        Select(d, "kick");
        Assert.Equal("Pasted 3 points on Kick Volume.", Press(d, Key.V));
        // Nothing but the curve: there are no points to cut.
        Select(d, "kick");
        d.Editing.PickedPoints = null;
        var before = d.Curve("kick", "Volume");
        Assert.Equal("Select automation points first: Ctrl+drag over them.", Press(d, Key.X));
        Assert.Equal(before, d.Curve("kick", "Volume"));
    });

    [Fact]
    public void On_a_MIDI_track_the_selected_clip_comes_before_the_curve() => Ui.Run(() =>
    {
        using var d = Open(1, d =>
        {
            d.Studio.Midi.SetClips(d.Studio.Midi.Tracks[0].Id, [new MidiClip("c1", 4, 2, [new MidiNote(0, 0.5, 60, 0.8)])]);
            d.PutCurve(Midi(d, 0), "Volume", Dip);
        });
        string track = Midi(d, 0);
        Show(d, track);
        d.Studio.Midi.Selected = (d.Studio.Midi.Tracks[0].Id, "c1");
        Assert.Equal("Clip copied.", Press(d, Key.C));
        d.StartAt(12);
        Press(d, Key.V);
        Assert.Equal([4, 12], d.Studio.Midi.Tracks[0].Clips!.Select(c => c.Start));
        d.Studio.Midi.Selected = null;
        Assert.StartsWith("Copied ", Press(d, Key.C));
        Assert.Contains("Volume (3 points)", d.Said[^1]);
        Band(d, track, 0.4, 4);
        d.Studio.Midi.Selected = (d.Studio.Midi.Tracks[0].Id, "c1");
        Assert.Equal("Copied 3 points.", Press(d, Key.C));
    });

    [Fact]
    public void A_time_range_takes_its_automation_along_to_the_same_plugin_only() => Ui.Run(() =>
    {
        using var d = Open(with: d =>
        {
            d.PutChain("kick", new LaneChain([d.Plugin("d1", "EQ")]));
            d.PutChain("snare", new LaneChain([d.Plugin("d1", "Reverb")]));
            d.PutCurve("kick", "Volume", new Dot(0, 100, true), new Dot(2, 50, true), new Dot(4, 80));
            d.PutCurve("kick", "d1:7", Sweep);
        });
        Select(d, "kick");
        d.Editing.Select(new Span(1, 3), ["kick"]);
        Assert.Equal("Duplicated 2 hits and 2 automation curves.", Press(d, Key.D));
        var volume = d.Curve("kick", "Volume");
        Assert.Equal([100, 50, 100, 50, 80], new[] { 1.5, 2.5, 3.5, 4.5, 5 }.Select(t => Value(volume, t)));       // steps, not slides
        OneStep(d, () => Assert.Equal(3, d.Curve("kick", "Volume").Count));
        d.Studio.History.Reset();
        d.Editing.Select(new Span(1, 3), ["kick"]);
        Press(d, Key.C);
        d.Editing.Select(null, null);
        d.StartAt(10);
        Select(d, "snare");
        Assert.Equal("Pasted 2 hits and 1 automation curve. Left out, as Snare does not have the plug-in: EQ: Gain.", Press(d, Key.V));
        Assert.Empty(d.Curve("snare", "d1:7"));
        Assert.Equal([100, 50, 100], new[] { 10.5, 11.5, 12 }.Select(t => Value(d.Curve("snare", "Volume"), t)));
        OneStep(d, () => Assert.Empty(d.Curve("snare", "Volume")));
    });

    // ---- Ctrl+D on a MIDI clip ------------------------------------------------------------------------

    private static readonly Dot[] Fade = [new(0, 100), new(4, 100), new(5, 30), new(6, 90, true), new(20, 60)];
    private static readonly Dot[] Cutoff = [new(3, 0.1), new(6, 0.7)];

    private static Desk WithClips(params MidiClip[] clips) => Open(1, d =>
    {
        string track = Midi(d, 0);
        d.PutChain(track, new LaneChain([]) { Instrument = d.Plugin("instrument", "Synth") });
        d.Studio.Midi.SetClips(d.Studio.Midi.Tracks[0].Id, [.. clips]);
        d.PutCurve(track, "Volume", Fade);
        d.PutCurve(track, "instrument:7", Cutoff);
        d.Studio.Midi.Selected = (d.Studio.Midi.Tracks[0].Id, clips[0].Id);
    });

    /// <summary>A curve after a piece of it was put at another place: there as it was where it comes from, everywhere else as it was.</summary>
    private static void Landed(IReadOnlyList<Dot> before, IReadOnlyList<Dot> now, double from, double length, double at, (double Start, double End)? but = null)
    {
        for (double t = 0; t < 30; t += 0.05)
        {
            bool inside = t > at + 0.001 && t < at + length - 0.002;
            if (!inside && but is { } old && t > old.Start - 0.002 && t < old.End + 0.001) continue;
            if (!inside && t > at - 0.002 && t < at + length + 0.001) continue;
            Assert.Equal(Value(before, inside ? t - at + from : t), Value(now, t), 5);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_duplicated_clip_brings_its_automation_and_one_undo_takes_both_back(bool menu) => Ui.Run(() =>
    {
        using var d = WithClips(new MidiClip("c1", 4, 2, [new MidiNote(0, 0.5, 60, 0.8)]));
        string track = Midi(d, 0);
        Select(d, track);
        d.Studio.Midi.Selected = (d.Studio.Midi.Tracks[0].Id, "c1");
        if (menu)
        {
            // Its automation is not shown: it comes along all the same.
            var row = d.Row(track).Track;
            d.Click(row, d.Timeline.View.X(5), row.Bounds.Height / 2, MouseButton.Right);
            Ui.Pump(150);
            var entry = d.Item("Duplicate");
            d.Click(d.At(entry, 30, entry.Bounds.Height / 2));
            Ui.Pump(150);
        }
        else Assert.Equal("Clip duplicated with 2 automation curves.", Press(d, Key.D));
        var clips = d.Studio.Midi.Tracks[0].Clips!;
        Assert.Equal([(4, 2), (6, 2)], clips.Select(c => (c.Start, c.Length)));
        Assert.Equal(clips[1].Id, d.Studio.Midi.Selected?.Clip);
        Landed(Fade, d.Curve(track, "Volume"), 4, 2, 6);
        Landed(Cutoff, d.Curve(track, "instrument:7"), 4, 2, 6);
        OneStep(d, () =>
        {
            Assert.Equal("c1", Assert.Single(d.Studio.Midi.Tracks[0].Clips!).Id);
            Assert.Equal(Fade, d.Curve(track, "Volume"));
            Assert.Equal(Cutoff, d.Curve(track, "instrument:7"));
        });
    });

    [Fact]
    public void Onto_another_clip_it_takes_the_place_of_that_ones_automation() => Ui.Run(() =>
    {
        using var d = WithClips(new MidiClip("c1", 4, 2, [new MidiNote(0, 0.5, 60, 0.8)]), new MidiClip("c2", 6, 4, [new MidiNote(3, 0.5, 64, 0.8)]));
        string track = Midi(d, 0);
        Dot[] busy = [.. Fade.Take(3), new(6, 90), new(6.5, 10), new(7.5, 95), new(9, 20), new(12, 60)];
        d.PutCurve(track, "Volume", busy);
        d.Studio.History.Reset();
        Select(d, track);
        d.Studio.Midi.Selected = (d.Studio.Midi.Tracks[0].Id, "c1");
        Press(d, Key.D);
        // The clip that was there is cut back, and goes on after the copy with its own curve.
        Assert.Equal([(4, 2), (6, 2), (8, 2)], d.Studio.Midi.Tracks[0].Clips!.OrderBy(c => c.Start).Select(c => (c.Start, c.Length)));
        Landed(busy, d.Curve(track, "Volume"), 4, 2, 6);
        // And once more: the copy is the selected one.
        var once = d.Curve(track, "Volume");
        Press(d, Key.D);
        Assert.Equal([4, 6, 8], d.Studio.Midi.Tracks[0].Clips!.Select(c => c.Start).Order());
        Landed(once, d.Curve(track, "Volume"), 6, 2, 8);
        Assert.Equal([100, 65, 30, 60], new[] { 8, 8.5, 9, 9.5 }.Select(t => Math.Round(Value(d.Curve(track, "Volume"), t))));
        d.Press(Key.Z, Ctrl);
        Assert.Equal(once, d.Curve(track, "Volume"));
        OneStep(d, () => Assert.Equal(busy, d.Curve(track, "Volume")));
    });

    // ---- Moved, cut and pasted clips ------------------------------------------------------------------

    /// <summary>A curve after a piece of it was moved: there as it was where it was, everywhere else but in the old place as before.</summary>
    private static void Moved(IReadOnlyList<Dot> before, IReadOnlyList<Dot> now, double from, double length, double at) =>
        Landed([.. before], now, from, length, at, but: (from, from + length));

    private static void Everything(Desk d, string track, params MidiClip[] clips)
    {
        Assert.Equal(clips.Select(c => (c.Id, c.Start, c.Length)), d.Studio.Midi.Tracks[0].Clips!.Select(c => (c.Id, c.Start, c.Length)));
        Assert.Equal(Fade, d.Curve(track, "Volume"));
        Assert.Equal(Cutoff, d.Curve(track, "instrument:7"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_dragged_clip_takes_its_automation_along(bool copy) => Ui.Run(() =>
    {
        var clip = new MidiClip("c1", 4, 2, [new MidiNote(0, 0.5, 60, 0.8)]);
        using var d = WithClips(clip);
        d.Editing.SetGrid(4, triplets: false, snap: true);
        d.Studio.History.Reset();
        string track = Midi(d, 0);
        Point At(double time) => d.At(d.Row(track).Track, d.Timeline.View.X(time), 30);
        d.Said.Clear();
        PianoRollTests.Drag(d, () => At(5), () => At(13), copy ? Ctrl : 0);
        Assert.Equal(copy ? [4, 12] : [12.0], d.Studio.Midi.Tracks[0].Clips!.Select(c => c.Start));
        Assert.Contains($"Clip {(copy ? "copied" : "moved")} with 2 automation curves.", d.Said);
        foreach (var (control, was) in new[] { ("Volume", Fade), ("instrument:7", Cutoff) })
            if (copy) Landed(was, d.Curve(track, control), 4, 2, 12);
            else Moved(was, d.Curve(track, control), 4, 2, 12);
        // Where it was: from the 100 before it to the 90 after it, without the dip.
        if (!copy) Assert.Equal(95, Value(d.Curve(track, "Volume"), 5), 1);
        OneStep(d, () => Everything(d, track, clip));
        d.Press(Key.Y, Ctrl);
        Assert.Equal(30, Value(d.Curve(track, "Volume"), 13), 1);
    });

    [Fact]
    public void A_cut_clip_takes_its_automation_out_and_brings_it_where_it_is_pasted() => Ui.Run(() =>
    {
        var clip = new MidiClip("c1", 4, 2, [new MidiNote(0, 0.5, 60, 0.8)]);
        using var d = WithClips(clip);
        string track = Midi(d, 0);
        Select(d, track);
        d.Studio.Midi.Selected = (d.Studio.Midi.Tracks[0].Id, "c1");
        Assert.Equal("Clip cut with 1 automation curve.", Press(d, Key.X));        // the other has no point there
        Assert.Empty(d.Studio.Midi.Tracks[0].Clips!);
        Assert.Equal(95, Value(d.Curve(track, "Volume"), 5), 1);
        Assert.Equal(Cutoff, d.Curve(track, "instrument:7"));
        OneStep(d, () => Everything(d, track, clip));
        d.Press(Key.Y, Ctrl);
        d.StartAt(12);
        d.Studio.History.Reset();
        var cut = d.Curve(track, "Volume");
        Assert.Equal("Clip pasted with 2 automation curves.", Press(d, Key.V));
        Moved(Fade, d.Curve(track, "Volume"), 4, 2, 12);
        OneStep(d, () => { Assert.Empty(d.Studio.Midi.Tracks[0].Clips!); Assert.Equal(cut, d.Curve(track, "Volume")); });
    });

    [Fact]
    public void Onto_another_track_a_clip_brings_what_that_one_has_a_control_for() => Ui.Run(() =>
    {
        using var d = Open(2, d =>
        {
            d.PutChain(Midi(d, 0), new LaneChain([]) { Instrument = d.Plugin("instrument", "Synth") });
            d.PutChain(Midi(d, 1), new LaneChain([]) { Instrument = d.Plugin("instrument", "Piano") });
            d.Studio.Midi.SetClips(d.Studio.Midi.Tracks[0].Id, [new MidiClip("c1", 4, 2, [])]);
            d.PutCurve(Midi(d, 0), "Volume", Fade);
            d.PutCurve(Midi(d, 0), "instrument:7", Cutoff);
            d.PutCurve(Midi(d, 1), "Volume", new Dot(0, 20), new Dot(30, 80));
        });
        var (from, to) = (Midi(d, 0), Midi(d, 1));
        Select(d, from);
        d.Studio.Midi.Selected = (d.Studio.Midi.Tracks[0].Id, "c1");
        Press(d, Key.C);
        d.StartAt(10);
        Select(d, to);
        Assert.Equal($"Clip pasted with 1 automation curve. Left out, as {d.Studio.NameOf(to)} does not have the plug-in: Synth: Gain.", Press(d, Key.V));
        var now = d.Curve(to, "Volume");
        Assert.Equal([38, 100, 30, 44.1, 60], new[] { 9, 10, 11, 12.05, 20 }.Select(t => Value(now, t)));      // as it was, but for the clip's two seconds
        Assert.Equal(Fade, d.Curve(from, "Volume"));
        OneStep(d, () => { Assert.Equal([new(0, 20), new(30, 80)], d.Curve(to, "Volume")); Assert.Empty(d.Studio.Midi.Tracks[1].Clips!); });
    });

    [Fact]
    public void Several_clips_move_with_the_automation_of_each_and_what_is_between_stays() => Ui.Run(() =>
    {
        MidiClip one = new("c1", 4, 2, []), two = new("c2", 8, 2, []);
        using var d = WithClips(one, two);
        string track = Midi(d, 0), id = d.Studio.Midi.Tracks[0].Id;
        Dot[] busy = [new(0, 100), new(4, 100), new(5, 30), new(6, 100), new(7, 55), new(8, 100), new(9, 10), new(10, 100), new(16, 70), new(20, 70)];
        d.PutCurve(track, "Volume", busy);
        d.Studio.History.Reset();
        Select(d, track);
        d.Studio.Midi.Pick([(id, "c1"), (id, "c2")], (id, "c1"));
        Assert.Equal("2 clips cut with 1 automation curve.", Press(d, Key.X));
        Assert.Equal([100, 55, 100], new double[] { 5, 7, 9 }.Select(t => Math.Round(Value(d.Curve(track, "Volume"), t), 1)));
        d.StartAt(14);
        Assert.Equal("2 clips pasted with 2 automation curves.", Press(d, Key.V));
        // 16 to 18 lies between them: the track's own curve there.
        Assert.Equal([30, 70, 10, 70], new double[] { 15, 17, 19, 21 }.Select(t => Math.Round(Value(d.Curve(track, "Volume"), t), 1)));
        d.Press(Key.Z, Ctrl);
        OneStep(d, () => Assert.Equal(busy, d.Curve(track, "Volume")));
    });

    [Fact]
    public void A_deleted_clip_leaves_the_automation_and_a_nudged_one_takes_it_along() => Ui.Run(() =>
    {
        var clip = new MidiClip("c1", 4, 2, []);
        using var d = WithClips(clip);
        string track = Midi(d, 0);
        Select(d, track);
        d.Studio.Midi.Selected = (d.Studio.Midi.Tracks[0].Id, "c1");
        Press(d, Key.Right, RawInputModifiers.Alt);
        Assert.Equal(4.005, Assert.Single(d.Studio.Midi.Tracks[0].Clips!).Start);
        Moved(Fade, d.Curve(track, "Volume"), 4, 2, 4.005);
        OneStep(d, () => Everything(d, track, clip));
        d.Press(Key.Delete);
        Assert.Empty(d.Studio.Midi.Tracks[0].Clips!);
        Everything(d, track);
    });

    [Fact]
    public void A_clip_without_automation_on_its_track_makes_none() => Ui.Run(() =>
    {
        using var d = Open(1, d => d.Studio.Midi.SetClips(d.Studio.Midi.Tracks[0].Id, [new MidiClip("c1", 4, 2, [])]));
        Select(d, Midi(d, 0));
        d.Studio.Midi.Selected = (d.Studio.Midi.Tracks[0].Id, "c1");
        Assert.Equal("Clip duplicated.", Press(d, Key.D));
        Assert.Empty(d.Curve(Midi(d, 0), "Volume"));
        Assert.Equal(2, d.Studio.Midi.Tracks[0].Clips!.Count);
    });
}
