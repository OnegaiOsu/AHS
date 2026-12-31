using Avalonia;
using Avalonia.Input;
using AHS.Desktop.Midi;
using AHS.Desktop.Timeline;
using AHS.Server;

namespace AHS.Desktop.Tests;

/// <summary>
/// Several clips selected together with Ctrl or Shift+click, on one track or two, and what the mouse and the keys then do with them all:
/// one undo step each. A bar is 2 s, the grid a quarter of a beat (0.125 s).
/// </summary>
public sealed class SeveralClipsTests
{
    private const RawInputModifiers Ctrl = RawInputModifiers.Control, Shift = RawInputModifiers.Shift, Alt = RawInputModifiers.Alt;

    private static MidiClip Clip(string id, double start, double length, int pitch = 40) =>
        new(id, start, length, [.. Enumerable.Range(0, (int)(length * 2)).Select(i => new MidiNote(i * 0.5, 0.25, pitch + i, 0.8))]);

    private static Desk Open(MidiClip[] first, MidiClip[]? second = null)
    {
        PianoRoll.Hearing = false;
        var d = new Desk(height: 1300, midiTracks: 2);
        d.Editing.SetGrid(4, triplets: false, snap: true);
        d.Studio.Midi.SetClips(d.Studio.Midi.Tracks[0].Id, [.. first]);
        d.Studio.Midi.SetClips(d.Studio.Midi.Tracks[1].Id, [.. second ?? []]);
        d.Timeline.View.Set(0, 60);
        d.Timeline.Rebuild();
        d.Timeline.SelectTrack(MidiStore.LaneOf(d.Studio.Midi.Tracks[0].Id));
        Ui.Pump(50);
        d.Studio.History.Reset();
        return d;
    }

    private static Point At(Desk d, double time, int track = 0) => d.At(d.Row(MidiStore.LaneOf(d.Studio.Midi.Tracks[track].Id)).Track, d.Timeline.View.X(time), 30);
    private static void Click(Desk d, double time, RawInputModifiers keys = 0, int track = 0) { Desk.Apart(); d.Click(At(d, time, track), keys: keys); }
    private static void Drag(Desk d, double from, double to, RawInputModifiers keys = 0, int track = 0) => PianoRollTests.Drag(d, () => At(d, from, track), () => At(d, to, track), keys);

    /// <summary>A track's clips: which, where.</summary>
    private static (string, double, double)[] Places(IEnumerable<MidiClip> clips) => [.. clips.Select(c => (c.Id, Math.Round(c.Start, 5), Math.Round(c.Length, 5))).OrderBy(c => c.Item2)];
    private static (double, double)[] Times(Desk d, int track = 0) => [.. Places(d.Studio.Midi.Tracks[track].Clips!).Select(c => (c.Item2, c.Item3))];
    private static string[] Selected(Desk d) => [.. d.Studio.Midi.SelectedClips.Select(c => $"{d.Studio.Midi.Tracks.FindIndex(t => t.Id == c.Track)}{c.Clip}").Order()];
    private static double[] SelectedStarts(Desk d) => [.. d.Studio.Midi.SelectedClips.Select(c => Math.Round(d.Studio.Midi.Clip(c.Track, c.Clip)!.Start, 5)).Order()];

    /// <summary>The edit changes the clips, in the file too, each keeps an id of its own, and one undo brings back what was; a redo does it again.</summary>
    private static void OneStep(Desk d, Action edit)
    {
        (string, double, double)[][] Now() => [.. d.Studio.Midi.Tracks.Select(t => Places(t.Clips!))];
        (string, double, double)[][] Saved() => [.. MidiTracks.Load(d.Project).Tracks.Select(t => Places(t.Clips!))];
        var before = Now();
        d.Studio.History.Reset();
        edit();
        var after = Now();
        Assert.NotEqual(before, after);
        Assert.Equal(after, Saved());
        Assert.All(after, clips => Assert.Equal(clips.Length, clips.Select(c => c.Item1).Distinct().Count()));
        d.Press(Key.Z, Ctrl);
        Assert.Equal(before, Now());
        Assert.Equal(before, Saved());
        Assert.False(d.Studio.History.CanUndo);
        d.Press(Key.Y, Ctrl);
        Assert.Equal(after, Now());
    }

    private static string Press(Desk d, Key key, RawInputModifiers keys = 0)
    {
        d.Said.Clear();
        d.Press(key, keys);
        return d.Said.LastOrDefault() ?? "";
    }

    // ---- Selecting -----------------------------------------------------------------------------------

    [Fact]
    public void Ctrl_and_a_click_adds_a_clip_or_takes_it_out_and_a_click_selects_one() => Ui.Run(() =>
    {
        using var d = Open([Clip("c1", 0, 2), Clip("c2", 2, 2), Clip("c3", 6, 2)], [Clip("c1", 4, 2)]);
        Click(d, 1);
        Assert.Equal(["0c1"], Selected(d));
        Click(d, 7, Ctrl);
        Click(d, 5, Ctrl, track: 1);
        Assert.Equal(["0c1", "0c3", "1c1"], Selected(d));
        Assert.Equal(MidiStore.LaneOf(d.Studio.Midi.Tracks[1].Id), d.Editing.SelectedLane);      // the one clicked last is the open one
        Click(d, 5, Ctrl, track: 1);
        Assert.Equal(["0c1", "0c3"], Selected(d));
        Assert.Equal(MidiStore.LaneOf(d.Studio.Midi.Tracks[0].Id), d.Editing.SelectedLane);
        Click(d, 7);
        Assert.Equal(["0c3"], Selected(d));
        Assert.Equal("c3", d.Studio.Midi.SelectedClip!.Id);
        Assert.False(d.Studio.History.CanUndo);
    });

    [Fact]
    public void Shift_and_a_click_selects_every_clip_up_to_there() => Ui.Run(() =>
    {
        using var d = Open([Clip("c1", 0, 2), Clip("c2", 2, 2), Clip("c3", 6, 2), Clip("c4", 10, 2)], [Clip("c1", 4, 2), Clip("c2", 12, 2)]);
        Click(d, 3);
        Click(d, 11, Shift);
        Assert.Equal(["0c2", "0c3", "0c4"], Selected(d));
        Click(d, 7, Shift);                                       // from the same start, not so far
        Assert.Equal(["0c2", "0c3"], Selected(d));
        Click(d, 5, Shift, track: 1);
        Assert.Equal(["0c2", "1c1"], Selected(d));
        Assert.Equal("c2", d.Studio.Midi.SelectedClip!.Id);
    });

    [Theory]
    [InlineData("empty")]
    [InlineData("escape")]
    [InlineData("track")]
    public void Several_are_let_go_again(string how) => Ui.Run(() =>
    {
        using var d = Open([Clip("c1", 0, 2), Clip("c2", 2, 2)]);
        Click(d, 1);
        Click(d, 3, Ctrl);
        Assert.Equal(2, Selected(d).Length);
        if (how == "empty") Click(d, 9);
        else if (how == "escape") d.Press(Key.Escape);
        else { Desk.Apart(); d.Click(d.Row("kick").Head, 60, 10); }
        Assert.Equal(["0c2"], Selected(d));
        Assert.Equal(2, d.Studio.Midi.Tracks[0].Clips!.Count);
    });

    // ---- Moving --------------------------------------------------------------------------------------

    [Fact]
    public void One_dragged_takes_the_others_along_on_every_track() => Ui.Run(() =>
    {
        using var d = Open([Clip("c1", 2, 2), Clip("c2", 6, 2), Clip("c3", 10, 2)], [Clip("c1", 4, 1), Clip("c2", 5, 1)]);
        Click(d, 3);
        Click(d, 7, Ctrl);
        Click(d, 4.5, Ctrl, track: 1);
        OneStep(d, () => Drag(d, 7, 8.02));
        Assert.Equal([("c1", 3, 2), ("c2", 7, 2), ("c3", 10, 2)], Places(d.Studio.Midi.Tracks[0].Clips!));
        Assert.Equal([("c1", 5, 1)], Places(d.Studio.Midi.Tracks[1].Clips!));                  // it lies where c2 was
        Assert.Equal(["0c1", "0c2", "1c1"], Selected(d));
        // Not before the song's start: together they stop there.
        OneStep(d, () => Drag(d, 8, 0.5));
        Assert.Equal([(0, 2), (4, 2), (10, 2)], Times(d));
        Assert.Equal([(2, 1)], Times(d, 1));
    });

    [Fact]
    public void Dropped_in_the_middle_of_another_clip_they_leave_parts_with_ids_of_their_own() => Ui.Run(() =>
    {
        using var d = Open([Clip("c1", 12, 1), Clip("c2", 14, 1), Clip("c3", 0, 8, 60)]);
        Click(d, 12.5);
        Click(d, 14.5, Ctrl);
        OneStep(d, () => Drag(d, 12.5, 2.5));
        Assert.Equal([(0, 2), (2, 1), (3, 1), (4, 1), (5, 3)], Times(d));
        Assert.Equal([2, 4], SelectedStarts(d));
    });

    [Fact]
    public void Ctrl_and_a_drag_copies_them_all() => Ui.Run(() =>
    {
        using var d = Open([Clip("c1", 0, 2), Clip("c2", 3, 1)], [Clip("c1", 1, 1)]);
        Click(d, 1);
        Click(d, 3.5, Ctrl);
        Click(d, 1.5, Ctrl, track: 1);
        OneStep(d, () => Drag(d, 1, 9, Ctrl));
        Assert.Equal([(0, 2), (3, 1), (8, 2), (11, 1)], Times(d));
        Assert.Equal([(1, 1), (9, 1)], Times(d, 1));
        Click(d, 1);
        // One that is not selected is copied by itself.
        Click(d, 3.5, Ctrl);
        OneStep(d, () => Drag(d, 9, 15, Ctrl));
        Assert.Equal([(0, 2), (3, 1), (8, 2), (11, 1), (14, 2)], Times(d));
    });

    [Fact]
    public void A_clip_that_is_not_selected_and_an_end_are_dragged_by_themselves() => Ui.Run(() =>
    {
        using var d = Open([Clip("c1", 0, 2), Clip("c2", 2, 2), Clip("c3", 6, 2)]);
        Click(d, 1);
        Click(d, 3, Ctrl);
        OneStep(d, () => Drag(d, 7, 9));
        Assert.Equal([(0, 2), (2, 2), (8, 2)], Times(d));
        Click(d, 1);
        Click(d, 3, Ctrl);
        OneStep(d, () => PianoRollTests.Drag(d, () => At(d, 4) - new Vector(2, 0), () => At(d, 5)));
        Assert.Equal([(0, 2), (2, 3), (8, 2)], Times(d));
    });

    [Fact]
    public void Alt_and_an_arrow_nudges_them_all() => Ui.Run(() =>
    {
        using var d = Open([Clip("c1", 2, 2), Clip("c2", 6, 2)], [Clip("c1", 4, 1)]);
        Click(d, 3);
        Click(d, 4.5, Ctrl, track: 1);
        OneStep(d, () => Assert.Equal("2 clips moved +5.0 ms.", Press(d, Key.Right, Alt)));
        Assert.Equal([(2.005, 2), (6, 2)], Times(d));
        Assert.Equal([(4.005, 1)], Times(d, 1));
        Click(d, 7);
        OneStep(d, () => Assert.Equal("Clip moved -1.0 ms (now at 5.999 s).", Press(d, Key.Left, Alt | Shift)));
    });

    // ---- Copying, duplicating and deleting ------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Clips_of_one_track_are_pasted_onto_the_selected_one(bool cut) => Ui.Run(() =>
    {
        using var d = Open([Clip("c1", 2, 2), Clip("c2", 5, 1), Clip("c3", 8, 1)], [Clip("c1", 9, 6)]);
        Click(d, 5.5);
        Click(d, 3, Ctrl);
        if (cut) OneStep(d, () => Assert.Equal("2 clips cut.", Press(d, Key.X, Ctrl)));
        else Assert.Equal("2 clips copied.", Press(d, Key.C, Ctrl));
        Assert.Equal(cut ? [(8, 1)] : [(2, 2), (5, 1), (8, 1)], Times(d));
        d.StartAt(10);
        d.Timeline.SelectTrack(MidiStore.LaneOf(d.Studio.Midi.Tracks[1].Id));
        OneStep(d, () => { Assert.StartsWith("2 clips pasted", Press(d, Key.V, Ctrl)); Assert.Equal([10, 13], SelectedStarts(d)); });
        Assert.Equal([(9, 1), (10, 2), (12, 1), (13, 1), (14, 1)], Times(d, 1));
    });

    [Fact]
    public void Clips_of_several_tracks_are_pasted_onto_the_same_ones() => Ui.Run(() =>
    {
        using var d = Open([Clip("c1", 2, 2)], [Clip("c1", 3, 2)]);
        Click(d, 3);
        Click(d, 4.5, Ctrl, track: 1);
        Press(d, Key.C, Ctrl);
        d.StartAt(8);
        OneStep(d, () => Assert.StartsWith("2 clips pasted", Press(d, Key.V, Ctrl)));
        Assert.Equal([(2, 2), (8, 2)], Times(d));
        Assert.Equal([(3, 2), (9, 2)], Times(d, 1));
        // A track that is gone since: its clip is left out, and that is said.
        d.Studio.Midi.Remove(d.Studio.Midi.Tracks[1].Id);
        d.Timeline.SelectTrack(MidiStore.LaneOf(d.Studio.Midi.Tracks[0].Id));
        d.StartAt(12);
        Assert.Equal("Clip pasted. Left out, as the track is not there: 1.", Press(d, Key.V, Ctrl));
        Assert.Equal([(2, 2), (8, 2), (12, 2)], Times(d));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Duplicated_and_deleted_together_by_the_keys_and_the_menu(bool menu) => Ui.Run(() =>
    {
        using var d = Open([Clip("c1", 0, 2), Clip("c2", 3, 1), Clip("c3", 14, 1)]);
        void Do(string item, Key key, RawInputModifiers keys, double over)
        {
            if (!menu) { d.Press(key, keys); return; }
            Desk.Apart();
            d.Click(At(d, over), MouseButton.Right);
            Ui.Pump(150);
            var entry = d.Item(item);
            d.Click(d.At(entry, 30, entry.Bounds.Height / 2));
            Ui.Pump(150);
        }
        Click(d, 1);
        Click(d, 3.5, Ctrl);
        OneStep(d, () => { Do("Duplicate", Key.D, Ctrl, 1); Assert.Equal([4, 7], SelectedStarts(d)); });
        Assert.Equal([(0, 2), (3, 1), (4, 2), (7, 1), (14, 1)], Times(d));
        // The copies were selected; undone and made again they are not.
        Click(d, 5);
        Click(d, 7.5, Ctrl);
        OneStep(d, () => Do("Delete", Key.Delete, 0, 7.5));
        Assert.Equal([(0, 2), (3, 1), (14, 1)], Times(d));
        // The menu on another clip is for that one.
        if (!menu) return;
        Click(d, 1);
        Click(d, 3.5, Ctrl);
        OneStep(d, () => Do("Delete", Key.Delete, 0, 14.5));
        Assert.Equal([(0, 2), (3, 1)], Times(d));
    });
}
