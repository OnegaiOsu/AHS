using Avalonia;
using Avalonia.Input;
using AHS.Desktop.Midi;
using AHS.Desktop.Timeline;
using AHS.Plugins;
using AHS.Server;
using Dot = AHS.Core.Automation.AutomationPoint;

namespace AHS.Desktop.Tests;

/// <summary>
/// A time selection over lanes and MIDI tracks: its hits, clips and automation are copied, moved, cut and deleted together, one undo
/// step each. A bar is 2 s, the grid a quarter of a beat (0.125 s).
/// </summary>
public sealed class SectionTests
{
    private const RawInputModifiers Ctrl = RawInputModifiers.Control;

    /// <summary>Clips with a note every half second, each of another pitch.</summary>
    private static MidiClip Clip(string id, double start, double length, int pitch = 40) =>
        new(id, start, length, [.. Enumerable.Range(0, (int)(length * 2)).Select(i => new MidiNote(i * 0.5, 0.25, pitch + i, 0.8))]);

    private static Desk Open(MidiClip[] first, MidiClip[]? second = null, Action<Desk>? with = null)
    {
        PianoRoll.Hearing = false;
        var d = new Desk(height: 1300, midiTracks: 2);
        d.Editing.SetGrid(4, triplets: false, snap: true);
        d.Studio.Midi.SetClips(d.Studio.Midi.Tracks[0].Id, [.. first]);
        d.Studio.Midi.SetClips(d.Studio.Midi.Tracks[1].Id, [.. second ?? []]);
        with?.Invoke(d);
        d.Timeline.View.Set(0, 60);
        d.Timeline.Rebuild();
        Ui.Pump(50);
        d.Studio.History.Reset();
        return d;
    }

    private static string Lane(Desk d, int track) => MidiStore.LaneOf(d.Studio.Midi.Tracks[track].Id);
    private static (double, double)[] Times(Desk d, int track = 0) => [.. d.Studio.Midi.Tracks[track].Clips!.Select(c => (Math.Round(c.Start, 5), Math.Round(c.Length, 5))).Order()];
    private static double[] Hits(Desk d, string lane, double from, double to) =>
        [.. d.Project.Hits.Where(h => h.Instrument == lane && !h.Silent && h.OutputTime >= from - 0.0005 && h.OutputTime < to - 0.0005).Select(h => Math.Round(h.OutputTime - from, 4)).Order()];

    /// <summary>What a track plays from one time to another, from there on.</summary>
    private static (double, double, int)[] Notes(Desk d, int track, double from, double to) => [.. MidiTracks.Played(d.Studio.Midi.Tracks[track])
        .Where(n => n.Time >= from - 0.0005 && n.Time < to - 0.0005).Select(n => (Math.Round(n.Time - from, 4), Math.Round(n.Length, 4), n.Pitch))];

    private static string Press(Desk d, Key key, RawInputModifiers keys = 0)
    {
        d.Said.Clear();
        d.Press(key, keys);
        return d.Said.LastOrDefault() ?? "";
    }

    private static void DragLane(Desk d, string lane, double from, double to, RawInputModifiers keys = 0, string? down = null) => PianoRollTests.Drag(d,
        () => d.At(d.Row(lane).Track, d.Timeline.View.X(from), 20), () => d.At(d.Row(down ?? lane).Track, d.Timeline.View.X(to), 20), keys);

    /// <summary>The files that a time selection changes.</summary>
    private static string Files(Desk d) => string.Join('\n', new[] { MidiTracks.FileName, AHS.Core.Automation.AutomationFile.DefaultName }
        .Select(f => Path.Combine(d.Folder, f)).Select(f => File.Exists(f) ? File.ReadAllText(f) : ""));
    private static string State(Desk d) =>
        string.Join(' ', d.Project.Hits.Where(h => !h.Silent).Select(h => $"{h.Instrument}{h.OutputTime:0.0000}").Order()) + System.Text.Json.JsonSerializer.Serialize(d.Studio.Midi.Tracks) + Files(d);

    /// <summary>One undo brings back everything, one redo does it all again; every clip keeps an id of its own, and what is shown is what is saved.</summary>
    private static void OneStep(Desk d, Action edit)
    {
        d.Studio.History.Reset();
        string before = State(d);
        edit();
        string after = State(d);
        Assert.NotEqual(before, after);
        foreach (var (track, saved) in d.Studio.Midi.Tracks.Zip(MidiTracks.Load(d.Project).Tracks))
        {
            Assert.Equal(track.Clips!.Count, track.Clips.Select(c => c.Id).Distinct().Count());
            Assert.Equal(track.Clips.Select(c => (c.Id, c.Start, c.Length)), saved.Clips!.Select(c => (c.Id, c.Start, c.Length)));
        }
        d.Press(Key.Z, Ctrl);
        Assert.Equal(before, State(d));
        Assert.False(d.Studio.History.CanUndo);
        d.Press(Key.Y, Ctrl);
        Assert.Equal(after, State(d));
    }

    // ---- Selecting ------------------------------------------------------------------------------------

    [Fact]
    public void A_drag_down_from_a_lane_selects_the_MIDI_tracks_too() => Ui.Run(() =>
    {
        using var d = Open([Clip("c1", 4, 2)]);
        DragLane(d, "hat", 4.17, 6, down: Lane(d, 0));
        Assert.Equal(["hat", Lane(d, 0)], d.Editing.SelectionLanes!);
        DragLane(d, "kick", 8.3, 10, down: "snare");
        Assert.Equal(["kick", "snare"], d.Editing.SelectionLanes!);
        Assert.False(d.Editing.Covers(Lane(d, 0)));
        Assert.False(d.Studio.History.CanUndo);
    });

    // ---- Copying --------------------------------------------------------------------------------------

    [Fact]
    public void A_section_is_duplicated_with_its_melody() => Ui.Run(() =>
    {
        using var d = Open([Clip("c1", 4, 2), Clip("c2", 6, 2, 60), Clip("c3", 9, 4, 80)], [Clip("c1", 5, 1)]);
        d.Editing.Select(new Span(4, 8), null);
        var (melody, second, kick) = (Notes(d, 0, 4, 8), Notes(d, 1, 4, 8), Hits(d, "kick", 4, 8));
        OneStep(d, () => Assert.Equal("Duplicated 24 hits and 3 clips.", Press(d, Key.D, Ctrl)));
        // What was there is replaced, as hits are: the third clip begins where the section ends.
        Assert.Equal([(4, 2), (6, 2), (8, 2), (10, 2), (12, 1)], Times(d));
        Assert.Equal([(5, 1), (9, 1)], Times(d, 1));
        Assert.Equal(melody, Notes(d, 0, 8, 12));
        Assert.Equal(second, Notes(d, 1, 8, 12));
        Assert.Equal(kick, Hits(d, "kick", 8, 12));
        Assert.Equal([86, 87], Notes(d, 0, 12, 14).Select(n => n.Item3));
        Assert.Equal(new Span(8, 12), d.Editing.Selection);
    });

    [Fact]
    public void A_copied_section_goes_onto_the_same_tracks_whatever_is_selected() => Ui.Run(() =>
    {
        using var d = Open([Clip("c1", 4, 2)], [Clip("c1", 16, 1, 90)]);
        // A clip was copied before: not what is pasted.
        d.Click(d.At(d.Row(Lane(d, 1)).Track, d.Timeline.View.X(16.5), 30));
        Assert.Equal("Clip copied.", Press(d, Key.C, Ctrl));
        d.Editing.Select(new Span(4, 6), ["kick", Lane(d, 0)]);
        Assert.Equal("Copied 2 hits from 1 lane and 1 clip.", Press(d, Key.C, Ctrl));
        d.Editing.Select(null, null);
        d.StartAt(10);
        d.Timeline.SelectTrack(Lane(d, 1));
        OneStep(d, () => Assert.Equal("Pasted 2 hits and 1 clip.", Press(d, Key.V, Ctrl)));
        Assert.Equal([(4, 2), (10, 2)], Times(d));
        Assert.Equal([(16, 1)], Times(d, 1));
        Assert.Equal(["kick", Lane(d, 0)], d.Editing.SelectionLanes!);
        // The clip copied last goes first again.
        Desk.Apart();
        d.Click(d.At(d.Row(Lane(d, 1)).Track, d.Timeline.View.X(16.5), 30));
        Press(d, Key.C, Ctrl);
        d.StartAt(14);
        d.Timeline.SelectTrack(Lane(d, 0));
        Assert.Equal("Clip pasted.", Press(d, Key.V, Ctrl));
        Assert.Equal([(4, 2), (10, 2), (14, 1)], Times(d));
    });

    /// <summary>A clip was copied, and after it a section: Ctrl+V on a MIDI track is for the section.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_section_copied_last_is_pasted_also_with_an_empty_MIDI_track_or_after_opening_the_project_again(bool reopened) => Ui.Run(() =>
    {
        using var d = Open([Clip("c1", 4, 2), Clip("c2", 12, 1, 70)]);
        void Copy(double from, string said)
        {
            Desk.Apart();
            d.Click(d.At(d.Row(Lane(d, 0)).Track, d.Timeline.View.X(12.5), 30));
            Assert.Equal("Clip copied.", Press(d, Key.C, Ctrl));
            d.Editing.Select(new Span(from, from + 2), ["kick", Lane(d, 0)]);
            Assert.Equal(said, Press(d, Key.C, Ctrl));
            d.Editing.Select(null, null);
        }
        if (reopened) Copy(4, "Copied 2 hits from 1 lane and 1 clip."); else Copy(8, "Copied 2 hits from 1 lane.");
        if (reopened) { d.Reopen(); d.Timeline.View.Set(0, 60); d.Timeline.Rebuild(); Ui.Pump(50); }
        d.StartAt(12);
        d.Timeline.SelectTrack(Lane(d, 0));
        Assert.Equal(reopened ? "Pasted 2 hits and 1 clip." : "Pasted 2 hits.", Press(d, Key.V, Ctrl));
        Assert.Equal(reopened ? [(4, 2), (12, 2)] : [(4, 2)], Times(d));
    });

    [Fact]
    public void A_section_of_another_project_is_not_pasted() => Ui.Run(() =>
    {
        using (var d = Open([Clip("c1", 4, 2)]))
        {
            d.Editing.Select(new Span(4, 6), null);
            Press(d, Key.C, Ctrl);
        }
        using var other = Open([Clip("c1", 8, 2, 70)]);
        other.StartAt(8);
        other.Timeline.SelectTrack(Lane(other, 0));
        Assert.Equal("Nothing pasted. What was copied is from another project.", Press(other, Key.V, Ctrl));
        Assert.Equal([(8, 2)], Times(other));
        Assert.False(other.Studio.History.CanUndo);
    });

    [Fact]
    public void Only_hits_are_copied_as_before() => Ui.Run(() =>
    {
        using var d = Open([Clip("c1", 4, 8)]);
        d.Editing.Select(new Span(4, 6), ["kick"]);
        Assert.Equal("Copied 2 hits from 1 lane.", Press(d, Key.C, Ctrl));
        d.Editing.Select(null, null);
        d.StartAt(10.125);
        d.Timeline.SelectTrack("snare");
        Assert.Equal("Pasted 2 hits.", Press(d, Key.V, Ctrl));
        Assert.Equal([0, 1], Hits(d, "snare", 10.125, 12.125));
        Assert.Equal([(4, 8)], Times(d));
        d.Editing.Select(new Span(4, 6), ["kick", "snare", "hat"]);
        Assert.Equal("Duplicated 12 hits.", Press(d, Key.D, Ctrl));
        Assert.Equal([(4, 8)], Times(d));
    });

    [Fact]
    public void A_track_that_is_gone_is_left_out() => Ui.Run(() =>
    {
        using var d = Open([Clip("c1", 4, 2)], [Clip("c1", 4, 2)]);
        d.Editing.Select(new Span(4, 6), null);
        Press(d, Key.C, Ctrl);
        d.Editing.Select(null, null);
        d.Studio.Midi.Remove(d.Studio.Midi.Tracks[1].Id);
        d.StartAt(10);
        Assert.Equal("Pasted 12 hits and 1 clip. Clips left out, as the track is not there: 1.", Press(d, Key.V, Ctrl));
        Assert.Equal([(4, 2), (10, 2)], Times(d));
    });

    // ---- Clips partly inside --------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Of_a_clip_partly_inside_the_part_inside_goes_along(bool copy) => Ui.Run(() =>
    {
        using var d = Open([Clip("c1", 2, 8)]);
        var (all, inside) = (Notes(d, 0, 0, 64), Notes(d, 0, 4, 6));
        d.Editing.Select(new Span(4, 6), ["hat", Lane(d, 0)]);
        // From between two hits of the lane, over to 14.
        OneStep(d, () => DragLane(d, "hat", 4.17, 14.17, copy ? Ctrl : 0));
        Assert.Contains($"{(copy ? "Copied" : "Moved")} 8 hits and 1 clip.", d.Said);
        Assert.Equal(copy ? [(2, 8), (14, 2)] : [(2, 2), (6, 4), (14, 2)], Times(d));
        Assert.Equal(inside, Notes(d, 0, 14, 16));
        // The rest plays as it did.
        Assert.Equal(all.Where(n => copy || n.Item1 is < 4 or >= 6), Notes(d, 0, 0, 14));
        Assert.Equal(8, Hits(d, "hat", 14, 16).Length);
        Assert.Equal(copy ? 8 : 0, Hits(d, "hat", 4, 6).Length);
    });

    [Fact]
    public void A_looped_clip_keeps_its_place_in_the_loop() => Ui.Run(() =>
    {
        using var d = Open([Clip("c1", 2, 1.5) with { Length = 9, Loop = 1.5 }]);
        var (inside, after) = (Notes(d, 0, 4, 6), Notes(d, 0, 6, 11));
        Assert.Equal(4, inside.Length);
        d.Editing.Select(new Span(4, 6), ["kick", Lane(d, 0)]);
        OneStep(d, () => Assert.Equal("Cut 2 hits and 1 clip.", Press(d, Key.X, Ctrl)));
        Assert.Empty(Notes(d, 0, 4, 6));
        Assert.Equal(after, Notes(d, 0, 6, 11));
        d.Editing.Select(null, null);
        d.StartAt(16);
        Press(d, Key.V, Ctrl);
        Assert.Equal(inside, Notes(d, 0, 16, 18));
    });

    [Theory]
    [InlineData(-0.005)]
    [InlineData(0.005)]
    public void A_clip_nudged_by_some_milliseconds_stays_whole(double by) => Ui.Run(() =>
    {
        using var d = Open([Clip("c1", 4 + by, 2), Clip("c2", 6 + by, 2, 60)]);
        var melody = Notes(d, 0, 4 + by, 6 + by);
        d.Editing.Select(new Span(4, 6), ["kick", Lane(d, 0)]);
        OneStep(d, () => Assert.Equal("Duplicated 2 hits and 1 clip.", Press(d, Key.D, Ctrl)));
        Assert.Equal([(4 + by, 2), (6 + by, 2)], Times(d));
        Assert.Equal(melody, Notes(d, 0, 6 + by, 8 + by));
    });

    /// <summary>
    /// At 174 BPM, sixteenths in a clip that was moved, with the edges of the selection on notes: every edit keeps the notes that are not
    /// in it, brings those that are, and the points of a curve on the edges with them.
    /// </summary>
    [Theory]
    [InlineData("delete")]
    [InlineData("cut")]
    [InlineData("move")]
    [InlineData("copy")]
    [InlineData("split")]
    public void No_note_or_point_on_an_edge_is_lost_at_174_BPM(string edit) => Ui.Run(() =>
    {
        const double step = 60 / 174.0 / 4;
        double T(int at) => 0.317 + at * step;
        using var d = Open([]);
        string track = d.Studio.Midi.Tracks[0].Id;
        for (int k = 0; k < 24; k++)
        {
            int to = 40 + k, a = to + 1 + k % 5, b = a + 3 + k % 4;
            // On the grid at one place, and from there to another, as a drag puts it.
            var clip = new MidiClip("c1", T(to), T(k + 16) - T(k), [.. Enumerable.Range(0, 16).Select(i => new MidiNote(T(k + i) - T(k), 0.05, 40 + i, 0.8))]);
            d.Studio.Midi.SetClips(track, [clip]);
            d.PutCurve(Lane(d, 0), "Volume", [new Dot(0, 100), .. Enumerable.Range(0, 17).Select(i => new Dot(T(to + i), 20 + i * 4, true))]);
            var range = new Span(T(a), T(b));
            var was = Notes(d, 0, 0, 64);
            bool In((double, double, int) n) => n.Item3 >= 40 + a - to && n.Item3 < 40 + b - to;
            d.Editing.Select(range, ["kick", Lane(d, 0)]);
            double by = T(b + 40) - T(b);
            if (edit == "delete") d.Editing.Delete();
            else if (edit == "cut") d.Editing.Cut();
            else if (edit == "split") d.Studio.Midi.SetClips(track, MidiStore.Split(d.Studio.Midi.Tracks[0], clip, T(a)));
            else d.Editing.Drop(by, copy: edit == "copy");
            var now = Notes(d, 0, 0, 64);
            Assert.Equal(was.Where(n => edit is "copy" or "split" || !In(n)).Select(n => (n.Item1, n.Item3)), now.Where(n => n.Item1 < T(to + 16)).Select(n => (n.Item1, n.Item3)));
            if (edit is not ("move" or "copy")) { Assert.All(now, n => Assert.True(n.Item1 < T(to + 16))); continue; }
            Assert.Equal(was.Where(In).Select(n => n.Item3), now.Where(n => n.Item1 >= T(to + 16)).Select(n => n.Item3));
            for (int i = a; i < b; i++) Assert.Equal(20 + (i - to) * 4, Value(d, Lane(d, 0), "Volume", T(i) + by + 0.001), 3);
            Assert.Equal(20 + (b - to) * 4, Value(d, Lane(d, 0), "Volume", T(b) + 0.001), 3);
        }
    });

    /// <summary>In the piano roll, with the arrow key and a triplet grid: from any place on the grid back to the start of the clip.</summary>
    [Fact]
    public void A_note_moved_to_the_start_of_its_clip_plays() => Ui.Run(() =>
    {
        using var d = Open([]);
        d.Editing.SetGrid(4, triplets: true, snap: true);
        string track = d.Studio.Midi.Tracks[0].Id;
        for (int bar = 1; bar < 13; bar++)
            for (int k = 1; k < 5; k++)
            {
                double at = d.Project.Grid.TimeAt(bar / 3.0);
                d.Studio.Midi.SetClips(track, [new MidiClip("c1", at, 4, [new MidiNote(d.Project.Grid.TimeAt((bar + k) / 3.0) - at, 0.1, 60, 0.8)])]);
                d.Studio.Midi.Selected = (track, "c1");
                d.Timeline.SelectTrack(Lane(d, 0));
                d.Editing.AskDetail(false);
                Ui.Pump(5);
                d.Seen<PianoRoll>().First().Focus();
                d.Press(Key.A, Ctrl);
                for (int i = 0; i < 8 && d.Studio.Midi.SelectedClip!.Notes[0].Time > 0.01; i++) d.Press(Key.Left);
                Assert.Equal(at, Assert.Single(MidiTracks.Played(d.Studio.Midi.Tracks[0])).Time, 6);
            }
    });

    // ---- Moving, cutting and deleting ---------------------------------------------------------------------

    [Fact]
    public void A_moved_clip_stays_the_open_one() => Ui.Run(() =>
    {
        using var d = Open([Clip("c1", 4, 2), Clip("c2", 13, 4, 60)]);
        string id = d.Studio.Midi.Tracks[0].Id;
        d.Studio.Midi.Selected = (id, "c1");
        d.Editing.Select(new Span(4, 6), ["hat", Lane(d, 0)]);
        OneStep(d, () => DragLane(d, "hat", 4.17, 14.17));
        Assert.Equal((id, "c1"), d.Studio.Midi.Selected);
        Assert.Equal(14, d.Studio.Midi.SelectedClip!.Start);
        Assert.Equal([(13, 1), (14, 2), (16, 1)], Times(d));
        // A little further, over a part of where it is.
        OneStep(d, () => DragLane(d, "hat", 14.17, 15.17));
        Assert.Equal([(13, 1), (15, 2)], Times(d));
        Assert.Equal((id, "c1"), d.Studio.Midi.Selected);
    });

    [Fact]
    public void Moved_over_the_songs_start_the_rest_is_kept_in_its_place() => Ui.Run(() =>
    {
        using var d = Open([Clip("c1", 2, 4)]);
        d.Editing.Select(new Span(2, 6), ["kick", Lane(d, 0)]);
        d.Studio.History.Reset();
        Assert.Equal("Moved 3 hits and 1 clip.", d.Editing.Drop(-3, copy: false));
        Assert.Equal([(0, 3)], Times(d));
        Assert.Equal([(0, 42), (0.5, 43), (1, 44), (1.5, 45), (2, 46), (2.5, 47)], Notes(d, 0, 0, 10).Select(n => (n.Item1, n.Item3)));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cut_or_deleted_the_clips_go_with_the_hits_and_only_a_cut_takes_the_automation(bool cut) => Ui.Run(() =>
    {
        Dot[] dip = [new(0, 100), new(4, 100), new(5, 30), new(6, 100)];
        using var d = Open([Clip("c1", 4, 2), Clip("c2", 6, 2)], with: d => { d.PutCurve(Lane(d, 0), "Volume", dip); d.PutCurve("kick", "Volume", dip); });
        d.Editing.Select(new Span(4, 6), ["kick", Lane(d, 0)]);
        OneStep(d, () => Assert.Equal(cut ? "Cut 2 hits, 1 clip and 2 automation curves." : "Deleted 2 hits and 1 clip.", Press(d, cut ? Key.X : Key.Delete, cut ? Ctrl : 0)));
        Assert.Equal([(6, 2)], Times(d));
        Assert.Empty(Hits(d, "kick", 4, 6));
        foreach (string lane in new[] { "kick", Lane(d, 0) }) Assert.Equal(cut ? 100 : 30, Value(d, lane, "Volume", 5), 3);
    });

    // ---- Automation -----------------------------------------------------------------------------------

    private static double Value(Desk d, string lane, string control, double time) => new AHS.Core.Automation.AutomationCurve(d.Curve(lane, control), 0).At(time, 100);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_curves_of_lanes_and_MIDI_tracks_go_along(bool copy) => Ui.Run(() =>
    {
        Dot[] volume = [new(0, 100), new(4, 100), new(5, 30), new(6, 100), new(20, 100)], cutoff = [new(0, 0.2), new(4, 0.2), new(5, 0.9), new(6, 0.2), new(20, 0.2)];
        using var d = Open([Clip("c1", 4, 2)], with: d =>
        {
            d.PutChain(Lane(d, 0), new LaneChain([]) { Instrument = d.Plugin("instrument", "Synth") });
            d.PutCurve(Lane(d, 0), "Volume", volume);
            d.PutCurve(Lane(d, 0), "instrument:7", cutoff);
            d.PutCurve("hat", "Volume", volume);
        });
        d.Editing.Select(new Span(4, 6), ["hat", Lane(d, 0)]);
        OneStep(d, () => DragLane(d, "hat", 4.17, 14.17, copy ? Ctrl : 0));
        Assert.Contains($"{(copy ? "Copied" : "Moved")} 8 hits, 1 clip and 3 automation curves.", d.Said);
        foreach (string lane in new[] { "hat", Lane(d, 0) })
            Assert.Equal([100, copy ? 30 : 100, 100, 30, 100], new double[] { 3, 5, 10, 15, 18 }.Select(t => Math.Round(Value(d, lane, "Volume", t), 3)));
        Assert.Equal([copy ? 0.9 : 0.2, 0.2, 0.9, 0.2], new double[] { 5, 10, 15, 18 }.Select(t => Math.Round(Value(d, Lane(d, 0), "instrument:7", t), 3)));
    });

    // ---- The other keys ----------------------------------------------------------------------------------

    [Fact]
    public void Quantising_a_section_is_for_its_hits() => Ui.Run(() =>
    {
        using var d = Open([Clip("c1", 4, 2)]);
        d.Editing.AddHits("kick", [4.3]);
        d.Editing.Select(new Span(4, 6), ["kick", Lane(d, 0)]);
        Assert.Equal("Quantised 1 hit.", Press(d, Key.U, Ctrl));
        Assert.Equal([0, 0.25, 1], Hits(d, "kick", 4, 6));
        Assert.Equal([(4, 2)], Times(d));
    });
}
