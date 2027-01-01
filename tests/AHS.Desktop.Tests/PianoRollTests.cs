using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using AHS.Desktop.Midi;
using AHS.Plugins;
using AHS.Server;

namespace AHS.Desktop.Tests;

/// <summary>
/// Notes edited with the mouse and the keys in the piano roll: every edit is in the project's file at once and is one undo step.
/// The clip is the bars from 4 s to 8 s (a beat is 0.5 s), the grid a quarter of a beat.
/// </summary>
public sealed class PianoRollTests
{
    private const RawInputModifiers Ctrl = RawInputModifiers.Control, Shift = RawInputModifiers.Shift, Alt = RawInputModifiers.Alt;
    private const double Start = 4, Cell = 0.125;

    private static readonly MidiNote Low = new(1, 0.5, 60, 0.5), High = new(2, 0.5, 62, 0.75);

    private static Desk Open(params MidiNote[] notes)
    {
        // Kept for the session: what an earlier test left.
        PianoRoll.Hearing = false;
        PianoRoll.Chord = Chords.Single;
        var d = new Desk(height: 1300, midiTracks: 1);
        d.Editing.SetGrid(4, triplets: false, snap: true);
        string track = d.Studio.Midi.Tracks[0].Id;
        d.Studio.Midi.SetClips(track, [new MidiClip("c1", Start, 4, [.. notes])]);
        d.Timeline.SelectTrack(MidiStore.LaneOf(track));
        d.Studio.Midi.Selected = (track, "c1");
        d.Window.ProjectView!.Detail.Show(device: false);
        Ui.Pump(100);
        d.Studio.History.Reset();
        return d;
    }

    [Fact]
    public void An_instrument_whose_window_does_not_open_says_why() => Ui.Run(() =>
    {
        using var d = Open(Low);
        string lane = MidiStore.LaneOf(d.Studio.Midi.Tracks[0].Id);
        d.PutChain(lane, new LaneChain([]) { Instrument = d.Plugin("instrument", "Windowless") });
        d.Window.ProjectView!.Detail.Show(device: false);
        Ui.Pump(100);
        d.Said.Clear();
        var open = d.Seen<PianoRollView>().Single().GetVisualDescendants().OfType<Button>().Single(b => b.Content is TextBlock { Text: "Windowless" });
        d.Click(open, 10, open.Bounds.Height / 2);
        Ui.Until(() => d.Said.Count > 0, "the reason", 30);
        Assert.Matches("^Windowless · .+ has no editor window\\.$", Assert.Single(d.Said));
    });

    /// <summary>The roll that shows now: an undo opens the clip anew.</summary>
    private static PianoRoll Roll(Desk d) => d.Seen<PianoRoll>().Single();
    private static List<MidiNote> Notes(Desk d) => Assert.Single(d.Studio.Midi.Tracks[0].Clips!).Notes;

    /// <summary>A time in the clip and a pitch, as a place in the window: the middle of the pitch's row.</summary>
    private static Point At(Desk d, double time, int pitch)
    {
        var roll = Roll(d);
        return d.At(roll, roll.X(Start + time), (127 - pitch + 0.5) * roll.Bounds.Height / 128);
    }

    /// <summary>
    /// A drag between places that are looked up when the mouse gets there: the view can still move by a few pixels after it has opened,
    /// and a place from before would then be another one.
    /// </summary>
    internal static void Drag(Desk d, Func<Point> from, Func<Point> to, RawInputModifiers keys = 0)
    {
        Desk.Apart();
        var start = from();
        d.Down(start, keys: keys);
        for (int i = 1; i <= 10; i++) d.Move(start + (to() - start) * i / 10, pressed: true, keys);
        d.Up(to(), keys: keys);
    }

    private static void Click(Desk d, Func<Point> at, MouseButton button = MouseButton.Left, RawInputModifiers keys = 0) { Desk.Apart(); d.Click(at(), button, keys); }

    private static void Same(IEnumerable<MidiNote> expected, IEnumerable<MidiNote> actual)
    {
        static (double, double, int, double)[] Of(IEnumerable<MidiNote> notes) =>
            [.. notes.Select(n => (Math.Round(n.Time, 5), Math.Round(n.Length, 5), n.Pitch, Math.Round(n.Velocity, 5))).Order()];
        Assert.Equal(Of(expected), Of(actual));
    }

    /// <summary>These are the clip's notes now, in the file too; one undo brings back the ones before, and a redo these again.</summary>
    private static void OneStep(Desk d, MidiNote[] before, params MidiNote[] after)
    {
        void Are(MidiNote[] notes)
        {
            Same(notes, Notes(d));
            Same(notes, Assert.Single(MidiTracks.Load(d.Project).Tracks[0].Clips!).Notes);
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
    public void A_double_click_adds_a_note_a_cell_long() => Ui.Run(() =>
    {
        using var d = Open(Low);
        double velocity = Roll(d).Velocities().Low;
        Desk.Apart();
        var at = At(d, 2.5 + Cell / 2, 61);
        d.Click(at);
        d.Click(at);
        Assert.Equal(1, Roll(d).SelectedCount);
        OneStep(d, [Low], Low, new(2.5, Cell, 61, velocity));
    });

    [Fact]
    public void A_drag_in_draw_mode_adds_a_note_as_long_as_the_drag() => Ui.Run(() =>
    {
        using var d = Open(Low);
        d.Editing.DrawMode = true;
        double velocity = Roll(d).Velocities().Low;
        Drag(d, () => At(d, 2 + Cell / 2, 59), () => At(d, 2.75, 59));
        OneStep(d, [Low], Low, new(2, 0.75, 59, velocity));
    });

    // ---- Moving --------------------------------------------------------------------------------------

    [Fact]
    public void A_dragged_note_moves_in_time_and_pitch_on_the_grid() => Ui.Run(() =>
    {
        using var d = Open(Low, High);
        Drag(d, () => At(d, 1.25, 60), () => At(d, 1.25 + 0.77, 59));
        OneStep(d, [Low, High], Low with { Time = 1.75, Pitch = 59 }, High);
    });

    [Fact]
    public void With_Alt_it_leaves_the_grid() => Ui.Run(() =>
    {
        using var d = Open(Low);
        Drag(d, () => At(d, 1.25, 60), () => At(d, 1.25 + 0.2, 60), Alt);
        double time = Assert.Single(Notes(d)).Time;
        Assert.InRange(time, 1.18, 1.22);
        OneStep(d, [Low], Low with { Time = time });
    });

    [Fact]
    public void Straight_up_a_note_off_the_grid_keeps_its_time() => Ui.Run(() =>
    {
        var off = Low with { Time = 1.03 };
        using var d = Open(off);
        Drag(d, () => At(d, 1.25, 60), () => At(d, 1.25, 62));
        OneStep(d, [off], off with { Pitch = 62 });
    });

    [Fact]
    public void Notes_selected_with_a_band_move_together() => Ui.Run(() =>
    {
        var other = new MidiNote(3.25, 0.25, 61, 0.9);
        using var d = Open(Low, High, other);
        Drag(d, () => At(d, 0.7, 63), () => At(d, 2.8, 59));
        Assert.Equal(2, Roll(d).SelectedCount);
        Drag(d, () => At(d, 2.25, 62), () => At(d, 2, 61));
        OneStep(d, [Low, High, other], Low with { Time = 0.75, Pitch = 59 }, High with { Time = 1.75, Pitch = 61 }, other);
    });

    [Fact]
    public void The_arrow_keys_move_the_selected_note() => Ui.Run(() =>
    {
        using var d = Open(Low, High);
        Click(d, () => At(d, 1.25, 60));
        d.Press(Key.Up);
        d.Press(Key.Right);
        d.Press(Key.Down, Shift);
        Same([Low with { Time = 1 + Cell, Pitch = 49 }, High], Notes(d));
        // Each is a step of its own.
        d.Press(Key.Z, Ctrl);
        Same([Low with { Time = 1 + Cell, Pitch = 61 }, High], Notes(d));
        d.Press(Key.Z, Ctrl);
        Same([Low with { Pitch = 61 }, High], Notes(d));
        d.Press(Key.Z, Ctrl);
        Same([Low, High], Notes(d));
        Assert.False(d.Studio.History.CanUndo);
    });

    // ---- Resizing ------------------------------------------------------------------------------------

    [Theory]
    [InlineData(1.75, 0.75)]
    [InlineData(1.25, 0.25)]
    public void A_notes_end_dragged_changes_its_length(double to, double length) => Ui.Run(() =>
    {
        using var d = Open(Low, High);
        Drag(d, () => At(d, 1.5, 60) - new Vector(2, 0), () => At(d, to, 60));
        OneStep(d, [Low, High], Low with { Length = length }, High);
    });

    [Theory]
    [InlineData(0.75, 0.75)]
    [InlineData(1.25, 0.25)]
    public void A_notes_start_dragged_leaves_its_end_where_it_is(double to, double length) => Ui.Run(() =>
    {
        using var d = Open(Low, High);
        Drag(d, () => At(d, 1, 60) + new Vector(2, 0), () => At(d, to, 60));
        OneStep(d, [Low, High], Low with { Time = to, Length = length }, High);
    });

    [Fact]
    public void Shift_and_an_arrow_make_a_note_a_cell_longer() => Ui.Run(() =>
    {
        using var d = Open(Low, High);
        Click(d, () => At(d, 1.25, 60));
        d.Press(Key.Right, Shift);
        OneStep(d, [Low, High], Low with { Length = 0.5 + Cell }, High);
    });

    // ---- Copying and deleting ------------------------------------------------------------------------

    [Fact]
    public void Ctrl_and_a_drag_leaves_the_note_and_moves_a_copy() => Ui.Run(() =>
    {
        using var d = Open(Low, High);
        Drag(d, () => At(d, 1.25, 60), () => At(d, 2.25, 59), Ctrl);
        Assert.Equal(1, Roll(d).SelectedCount);
        OneStep(d, [Low, High], Low, High, Low with { Time = 2, Pitch = 59 });
    });

    [Fact]
    public void Copied_notes_are_pasted_where_the_roll_was_clicked() => Ui.Run(() =>
    {
        using var d = Open(Low, High);
        Drag(d, () => At(d, 0.7, 63), () => At(d, 2.8, 59));
        d.Press(Key.C, Ctrl);
        Click(d, () => At(d, 0.25, 64));
        Assert.Equal(0, Roll(d).SelectedCount);
        d.Press(Key.V, Ctrl);
        Assert.Equal(2, Roll(d).SelectedCount);
        OneStep(d, [Low, High], Low, High, Low with { Time = 0.25 }, High with { Time = 1.25 });
    });

    [Fact]
    public void Ctrl_D_puts_the_selected_notes_once_more_right_after() => Ui.Run(() =>
    {
        using var d = Open(Low, High);
        Click(d, () => At(d, 1.25, 60));
        d.Press(Key.D, Ctrl);
        OneStep(d, [Low, High], Low, High, Low with { Time = 1.5 });
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_note_is_deleted_with_the_key_and_with_the_right_button(bool key) => Ui.Run(() =>
    {
        using var d = Open(Low, High);
        if (key) { Click(d, () => At(d, 1.25, 60)); d.Press(Key.Delete); }
        else Click(d, () => At(d, 1.25, 60), MouseButton.Right);
        OneStep(d, [Low, High], High);
    });

    // ---- Velocity ------------------------------------------------------------------------------------

    /// <summary>A note's place in the velocity lane and a velocity, as a place in the window.</summary>
    private static Point Stem(Desk d, double time, double velocity)
    {
        var lane = d.Seen<VelocityLane>().Single();
        return d.At(lane, Roll(d).X(Start + time), 7 + (lane.Bounds.Height - 10) * (1 - velocity));
    }

    [Fact]
    public void A_stem_dragged_changes_its_notes_velocity() => Ui.Run(() =>
    {
        using var d = Open(Low, High);
        Drag(d, () => Stem(d, 1, 0.5), () => Stem(d, 1, 0.8));
        OneStep(d, [Low, High], Low with { Velocity = 0.8 }, High);
    });

    [Fact]
    public void Selected_notes_get_louder_by_as_much() => Ui.Run(() =>
    {
        var other = new MidiNote(3.25, 0.25, 61, 0.9);
        using var d = Open(Low, High, other);
        Drag(d, () => At(d, 0.7, 63), () => At(d, 2.8, 59));
        Drag(d, () => Stem(d, 1, 0.5), () => Stem(d, 1, 0.7));
        OneStep(d, [Low, High, other], Low with { Velocity = 0.7 }, High with { Velocity = 0.95 }, other);
    });

    [Fact]
    public void A_line_drawn_across_the_lane_sets_the_velocities_under_it() => Ui.Run(() =>
    {
        var last = new MidiNote(3, 0.5, 61, 0.5);
        using var d = Open(Low, High, last);
        Drag(d, () => Stem(d, 0.5, 0.9), () => Stem(d, 2.5, 0.1));
        var now = Notes(d);
        Assert.Equal(0.7, now[0].Velocity, 2);
        Assert.Equal(0.3, now[1].Velocity, 2);
        OneStep(d, [Low, High, last], Low with { Velocity = now[0].Velocity }, High with { Velocity = now[1].Velocity }, last);
    });

    // ---- Undo ----------------------------------------------------------------------------------------

    [Fact]
    public void Edits_of_every_kind_are_undone_and_redone_one_by_one() => Ui.Run(() =>
    {
        using var d = Open(Low, High);
        d.Studio.History.Stop();        // on its own it closes a step after a moment, and would hide an edit that does not begin one
        var states = new List<List<MidiNote>> { Notes(d) };
        void Edit(Action edit) { edit(); states.Add(Notes(d)); }
        Edit(() => Drag(d, () => At(d, 1.25, 60), () => At(d, 0.75, 61)));                                          // moved to 0.5
        Edit(() => Drag(d, () => At(d, 1, 61) - new Vector(2, 0), () => At(d, 1.25, 61)));                          // longer: to 1.25
        Edit(() => Drag(d, () => At(d, 0.75, 61), () => At(d, 0.75, 59), Ctrl));                                    // a copy below
        Edit(() => { Click(d, () => At(d, 2.25, 62)); Drag(d, () => Stem(d, 2, 0.75), () => Stem(d, 2, 0.25)); });        // softer
        Edit(() => { Click(d, () => At(d, 0.75, 61)); d.Press(Key.Delete); });
        Same([Low with { Time = 0.5, Length = 0.75, Pitch = 59 }, High with { Velocity = 0.25 }], Notes(d));
        for (int i = states.Count - 2; i >= 0; i--) { d.Press(Key.Z, Ctrl); Same(states[i], Notes(d)); }
        Assert.False(d.Studio.History.CanUndo);
        for (int i = 1; i < states.Count; i++) { d.Press(Key.Y, Ctrl); Same(states[i], Notes(d)); }
        Assert.False(d.Studio.History.CanRedo);
    });
}
