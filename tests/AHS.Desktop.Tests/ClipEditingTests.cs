using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using AHS.Desktop.Midi;
using AHS.Server;

namespace AHS.Desktop.Tests;

/// <summary>
/// Clips edited with the mouse and the keys on their track: every edit is in the project's file at once and is one undo step, and
/// each clip can be told from the others afterwards. A bar is 2 s, the grid a quarter of a beat (0.125 s).
/// </summary>
public sealed class ClipEditingTests
{
    private const RawInputModifiers Ctrl = RawInputModifiers.Control;

    /// <summary>A clip with a note on each beat, each of its own pitch and velocity.</summary>
    private static MidiClip Clip(string id, double start, double length, int pitch = 40) =>
        new(id, start, length, [.. Enumerable.Range(0, (int)(length * 2)).Select(i => new MidiNote(i * 0.5, 0.25, pitch + i, 0.3 + 0.05 * i))]);

    private static Desk Open(params MidiClip[] clips)
    {
        PianoRoll.Hearing = false;
        var d = new Desk(height: 1300, midiTracks: 1);
        d.Editing.SetGrid(4, triplets: false, snap: true);
        d.Studio.Midi.SetClips(d.Studio.Midi.Tracks[0].Id, [.. clips]);
        d.Timeline.View.Set(0, 80);
        d.Timeline.Rebuild();
        d.Timeline.SelectTrack(MidiStore.LaneOf(d.Studio.Midi.Tracks[0].Id));
        Ui.Pump(50);
        d.Studio.History.Reset();
        return d;
    }

    private static List<MidiClip> Clips(Desk d) => d.Studio.Midi.Tracks[0].Clips!;

    /// <summary>A time on the track, as a place in the window.</summary>
    private static Point At(Desk d, double time) => d.At(d.Row(MidiStore.LaneOf(d.Studio.Midi.Tracks[0].Id)).Track, d.Timeline.View.X(time), 30);
    private static void Drag(Desk d, Func<Point> from, Func<Point> to, RawInputModifiers keys = 0) => PianoRollTests.Drag(d, from, to, keys);
    private static void Click(Desk d, double time) { Desk.Apart(); d.Click(At(d, time)); }

    private static (double, double)[] Places(IEnumerable<MidiClip> clips) => [.. clips.Select(c => (Math.Round(c.Start, 5), Math.Round(c.Length, 5))).Order()];
    private static (double, double, int, double)[] Played(IEnumerable<MidiClip> clips) =>
        [.. MidiTracks.Played(new MidiTrack("x", "x", [.. clips])).Select(n => (Math.Round(n.Time, 5), Math.Round(n.Length, 5), n.Pitch, Math.Round(n.Velocity, 5))).Order()];

    /// <summary>The clips are at these places now, each with an id of its own, in the file too; one undo brings back the ones before, and a redo these again.</summary>
    private static void OneStep(Desk d, MidiClip[] before, params (double Start, double Length)[] places)
    {
        var after = Clips(d);
        Assert.Equal(places, Places(after));
        void Are(IReadOnlyList<MidiClip> clips)
        {
            foreach (var now in new[] { Clips(d), MidiTracks.Load(d.Project).Tracks[0].Clips! })
            {
                Assert.Equal(clips.Select(c => c.Id).Order(), now.Select(c => c.Id).Order());
                Assert.Equal(now.Count, now.Select(c => c.Id).Distinct().Count());
                Assert.Equal(Places(clips), Places(now));
                Assert.Equal(Played(clips), Played(now));
            }
        }
        Are(after);
        d.Press(Key.Z, Ctrl);
        Are(before);
        Assert.False(d.Studio.History.CanUndo);
        d.Press(Key.Y, Ctrl);
        Are(after);
    }

    // ---- Drawing -------------------------------------------------------------------------------------

    [Fact]
    public void A_double_click_on_an_empty_bar_makes_a_clip_of_that_bar() => Ui.Run(() =>
    {
        var there = Clip("c1", 0, 2);
        using var d = Open(there);
        Desk.Apart();
        var at = At(d, 5.3);
        d.Click(at);
        d.Click(at);
        Assert.Equal(4, d.Studio.Midi.SelectedClip!.Start, 5);
        OneStep(d, [there], (0, 2), (4, 2));
    });

    [Theory]
    [InlineData(4, 7.5)]
    [InlineData(7.5, 4)]
    public void A_drag_over_empty_space_draws_a_clip(double from, double to) => Ui.Run(() =>
    {
        using var d = Open();
        Drag(d, () => At(d, from), () => At(d, to));
        OneStep(d, [], (4, 3.5));
    });

    // ---- Moving --------------------------------------------------------------------------------------

    [Fact]
    public void A_dragged_clip_moves_with_its_notes() => Ui.Run(() =>
    {
        var clip = Clip("c1", 2, 4);
        using var d = Open(clip);
        Drag(d, () => At(d, 3), () => At(d, 6.02));
        Assert.Equal(Played([clip with { Start = 5 }]), Played(Clips(d)));
        OneStep(d, [clip], (5, 4));
    });

    [Fact]
    public void A_clip_that_lands_on_another_cuts_it_back() => Ui.Run(() =>
    {
        MidiClip under = Clip("c1", 4, 4), moved = Clip("c2", 10, 2, 80);
        using var d = Open(under, moved);
        Drag(d, () => At(d, 11), () => At(d, 4));
        Assert.Equal([.. Played([under]).Where(n => n.Item1 >= 5), .. Played([moved with { Start = 3 }])], Played(Clips(d)).OrderBy(n => n.Item3).ToArray());
        // Both are still the clips they were.
        Assert.Equal([("c2", 3), ("c1", 5)], Clips(d).Select(c => (c.Id, Math.Round(c.Start, 5))));
        OneStep(d, [under, moved], (3, 2), (5, 3));
    });

    /// <summary>One in the middle of another leaves two parts; each part, and every other clip, can be opened by a click.</summary>
    [Fact]
    public void A_clip_in_the_middle_of_another_leaves_two_that_can_be_told_apart() => Ui.Run(() =>
    {
        MidiClip under = Clip("c1", 0, 6), right = Clip("c1b", 6, 2, 60), moved = Clip("c2", 10, 2, 80);
        using var d = Open(under, right, moved);
        Drag(d, () => At(d, 11), () => At(d, 3));
        Assert.Equal(Played([under]).Where(n => n.Item1 is < 2 or >= 4), Played(Clips(d)).Where(n => n.Item3 < 60));
        Assert.Equal(6, Clips(d).Single(c => c.Id == "c1b").Start);
        OneStep(d, [under, right, moved], (0, 2), (2, 2), (4, 2), (6, 2));
        foreach (double start in new double[] { 0, 2, 4, 6 })
        {
            Click(d, start + 1);
            Assert.Equal(start, d.Studio.Midi.SelectedClip!.Start, 5);
        }
    });

    // ---- Resizing ------------------------------------------------------------------------------------

    [Fact]
    public void A_clips_end_dragged_hides_its_last_notes_and_brings_them_back() => Ui.Run(() =>
    {
        var clip = Clip("c1", 2, 4);
        using var d = Open(clip);
        Drag(d, () => At(d, 6) - new Vector(2, 0), () => At(d, 4));
        Assert.Equal(Played([clip]).Where(n => n.Item1 < 4), Played(Clips(d)));
        OneStep(d, [clip], (2, 2));
        Drag(d, () => At(d, 4) - new Vector(2, 0), () => At(d, 6));
        Assert.Equal(Played([clip]), Played(Clips(d)));
    });

    [Fact]
    public void A_clips_start_dragged_leaves_its_notes_where_they_sound() => Ui.Run(() =>
    {
        var clip = Clip("c1", 2, 4);
        using var d = Open(clip);
        Drag(d, () => At(d, 2) + new Vector(2, 0), () => At(d, 3.5));
        Assert.Equal(Played([clip]).Where(n => n.Item1 >= 3.5), Played(Clips(d)));
        OneStep(d, [clip], (3.5, 2.5));
        Drag(d, () => At(d, 3.5) + new Vector(2, 0), () => At(d, 2));
        Assert.Equal(Played([clip]), Played(Clips(d)));
    });

    // ---- Copying, splitting and deleting -------------------------------------------------------------

    [Fact]
    public void Ctrl_and_a_drag_leaves_the_clip_and_moves_a_copy() => Ui.Run(() =>
    {
        var clip = Clip("c1", 2, 2);
        using var d = Open(clip);
        Drag(d, () => At(d, 3), () => At(d, 8), Ctrl);
        Assert.Equal(Played([clip, clip with { Start = 7 }]), Played(Clips(d)));
        Assert.Equal(7, d.Studio.Midi.SelectedClip!.Start, 5);
        OneStep(d, [clip], (2, 2), (7, 2));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_clip_copied_or_cut_is_pasted_at_the_start_point(bool cut) => Ui.Run(() =>
    {
        var clip = Clip("c1", 2, 2);
        using var d = Open(clip);
        Click(d, 3);
        d.Press(cut ? Key.X : Key.C, Ctrl);
        Assert.Equal(cut ? 0 : 1, Clips(d).Count);
        d.StartAt(8);
        d.Studio.History.Reset();
        d.Press(Key.V, Ctrl);
        MidiClip[] left = cut ? [] : [clip];
        Assert.Equal(Played([.. left, clip with { Start = 8 }]), Played(Clips(d)));
        OneStep(d, left, cut ? [(8, 2)] : [(2, 2), (8, 2)]);
    });

    [Fact]
    public void Ctrl_E_splits_a_clip_at_the_start_point_and_it_plays_as_before() => Ui.Run(() =>
    {
        MidiClip clip = Clip("c1", 2, 4), other = Clip("c2", 6, 2, 60);
        using var d = Open(clip, other);
        d.StartAt(3);
        Click(d, 5);
        d.Studio.History.Reset();
        d.Press(Key.E, Ctrl);
        Assert.Equal(Played([clip, other]), Played(Clips(d)));
        OneStep(d, [clip, other], (2, 1), (3, 3), (6, 2));
    });

    [Fact]
    public void Delete_takes_the_selected_clip_and_no_other() => Ui.Run(() =>
    {
        MidiClip clip = Clip("c1", 2, 2), other = Clip("c2", 4, 2, 60);
        using var d = Open(clip, other);
        Click(d, 3);
        d.Press(Key.Delete);
        Assert.Equal(Played([other]), Played(Clips(d)));
        OneStep(d, [clip, other], (4, 2));
    });

    // ---- Undo ----------------------------------------------------------------------------------------

    /// <summary>
    /// Edits one after the other, each undone by itself, the last first. The history does not look at the files on its own meanwhile: it
    /// would close a step after a moment, and hide an edit that does not begin one.
    /// </summary>
    private static void OneByOne(Desk d, params Action[] edits)
    {
        d.Studio.History.Stop();
        var states = new List<(double, double)[]> { Places(Clips(d)) };
        foreach (var edit in edits)
        {
            edit();
            Assert.NotEqual(states[^1], Places(Clips(d)));
            states.Add(Places(Clips(d)));
        }
        for (int i = states.Count - 2; i >= 0; i--) { d.Press(Key.Z, Ctrl); Assert.Equal(states[i], Places(Clips(d))); }
        Assert.False(d.Studio.History.CanUndo);
    }

    [Fact]
    public void Clips_dragged_and_made_one_after_the_other_are_undone_one_by_one() => Ui.Run(() =>
    {
        using var d = Open(Clip("c1", 2, 2));
        OneByOne(d,
            () => Drag(d, () => At(d, 3), () => At(d, 6)),                                   // moved to 5
            () => Drag(d, () => At(d, 7) - new Vector(2, 0), () => At(d, 6)),                // shorter
            () => { Desk.Apart(); var at = At(d, 9); d.Click(at); d.Click(at); });          // a new one
    });

    [Fact]
    public void Keys_on_a_clip_one_after_the_other_are_undone_one_by_one() => Ui.Run(() =>
    {
        using var d = Open(Clip("c1", 2, 4));
        d.StartAt(3);
        Click(d, 5);
        d.Studio.History.Reset();
        OneByOne(d, () => d.Press(Key.E, Ctrl), () => d.Press(Key.Delete));
    });

    // ---- Projects saved with two clips of the same id ------------------------------------------------

    [Fact]
    public void Clips_saved_with_the_same_id_open_as_clips_of_their_own() => Ui.Run(() =>
    {
        MidiClip[] saved = [Clip("c1", 0, 2), Clip("c1b", 2, 2, 50), Clip("c1b", 4, 2, 60), Clip("c1b", 6, 2, 70)];
        using var d = Open(saved);
        d.Reopen();
        d.Timeline.View.Set(0, 80);
        Ui.Pump(50);
        Assert.Equal(Played(saved), Played(Clips(d)));
        foreach (var clip in saved)
        {
            Click(d, clip.Start + 1);
            Assert.Equal(clip.Notes, d.Studio.Midi.SelectedClip!.Notes);
        }
        // Moving one of them moves that one and leaves the others.
        Drag(d, () => At(d, 5), () => At(d, 11));
        Assert.Equal(Played([saved[0], saved[1], saved[2] with { Start = 10 }, saved[3]]), Played(Clips(d)));
    });
}
