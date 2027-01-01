using AHS.PluginHost.Live;
using AHS.Plugins;

namespace AHS.PluginHost.Tests;

/// <summary>A plug-in window's knobs: automation turns them, and a hand on one is told to the app.</summary>
public sealed class WindowKnobsTests
{
    private sealed class Window : WindowKnobs.IWindow
    {
        public readonly Dictionary<uint, double> Values = [];
        public readonly List<(uint Id, double Value)> Shown = [];
        public readonly List<KnobMove> Sent = [];
        public List<LiveCurveState> Playing = [];
        public double? Heard { get; set; }
        public long Now { get; set; }
        public Action<uint, double>? OnShow;
        public IReadOnlyList<LiveCurveState> Curves => Playing;
        /// <summary>Knobs 50 and up are switches.</summary>
        public (string Title, int Steps, bool Automatable, double Value)? Knob(uint id) => id == 99 ? null : ($"Knob {id}", id >= 50 ? 1 : 0, true, Values.GetValueOrDefault(id));
        public void Show(uint id, double value) { Shown.Add((id, value)); OnShow?.Invoke(id, value); }
        public void Send(KnobMove move) => Sent.Add(move);
        public readonly List<KnobsSet> Sets = [];
        public void Send(KnobsSet set) => Sets.Add(set);
    }

    private static LiveCurveState Curve(uint id) => new("m1", new LiveCurve("synth", id, [0], [0.5], [], 0.01), 48000, () => [], 0);

    private readonly Window _window = new();
    private readonly WindowKnobs _knobs;
    public WindowKnobsTests() => _knobs = new("m1", "synth", _window);

    private void Tick(int ms = 33, double? heard = null)
    {
        _window.Now += ms;
        if (heard is not null) _window.Heard = heard;
        _knobs.Tick();
    }

    [Fact]
    public void The_window_follows_a_curve_and_its_own_echo_is_no_hand()
    {
        var curve = Curve(7);
        _window.Playing = [curve];
        _window.OnShow = (id, value) => _knobs.Moved(id, value);
        Tick();
        Assert.Empty(_window.Shown);            // nothing played yet
        curve.Now = 0.5;
        Tick(); Tick();
        curve.Now = 0.6;
        Tick();
        Assert.Equal([(7u, 0.5), (7u, 0.6)], _window.Shown);
        // An answer that comes late, without the mouse, is not a hand either.
        _knobs.Moved(7, 0.61);
        Tick(); Tick(1000);
        Assert.Empty(_window.Sent);
        Assert.False(curve.Held);
    }

    [Fact]
    public void A_hand_is_told_with_the_times_heard_and_its_curve_waits()
    {
        var curve = Curve(7);
        curve.Now = 0.2;
        _window.Playing = [curve];
        _window.Values[7] = 0.2;
        _window.Heard = 1;
        Tick();
        _knobs.Held(7, true);
        Tick();
        Assert.Empty(_window.Sent);             // touched, not turned
        _knobs.Moved(7, 0.3);
        _knobs.Moved(7, 0.35);                  // the same moment: the last counts
        _window.Heard = 1.01;
        _knobs.Moved(7, 0.4);
        Tick();
        curve.Now = 0.9;
        Tick();
        Assert.True(curve.Held);
        _knobs.Held(7, false);
        Tick(heard: 1.5);
        Assert.Equal(2, _window.Sent.Count);
        var (first, last) = (_window.Sent[0], _window.Sent[1]);
        Assert.Equal(("m1", "synth", 7u, "Knob 7", true, false, true, 0.2), (first.Lane, first.Device, first.Parameter, first.Title, first.Began, first.Ended, first.ByHand, first.From));
        Assert.Equal([new KnobPoint(1, 0.35), new(1.01, 0.4)], first.Points);
        Assert.Equal((false, true), (last.Began, last.Ended));
        Assert.Equal([new KnobPoint(1.5, 0.4)], last.Points);       // it stayed there until it was let go
        Assert.Equal([(7u, 0.2)], _window.Shown);
        // The arrangement with what was recorded comes: the knob is the curve's again.
        Assert.True(curve.Held);
        var recorded = Curve(7);
        recorded.Held = true;
        recorded.Now = 0.45;
        _window.Playing = [recorded];
        Tick();
        Assert.False(recorded.Held);
        Assert.Equal((7u, 0.45), _window.Shown[^1]);
    }

    [Fact]
    public void A_knob_whose_curve_is_deleted_goes_back_unless_a_hand_turned_it_last()
    {
        var curve = Curve(7);
        curve.Now = 0.2;
        _window.Playing = [curve];
        Tick();
        Assert.True(_knobs.Returns(7, 0.5));
        _knobs.Held(7, true);
        Assert.False(_knobs.Returns(7, 0.5));       // in the hand
        _knobs.Moved(7, 0.3);
        curve.Now = double.NaN;                     // the song stands still: the curve says nothing
        _knobs.Held(7, false);
        Tick(); Tick(WindowKnobs.Grace);
        Assert.False(_knobs.Returns(7, 0.5));       // where the hand left it
        curve.Now = 0.2;
        Tick();
        Assert.True(_knobs.Returns(7, 0.5));        // the curve has it again
        // A move that does not say where it began began there.
        _window.Playing = [];
        _knobs.Moved(7, 0.9);
        Tick();
        Assert.Equal(0.5, _window.Sent[^1].From);
    }

    [Fact]
    public void A_curve_nobody_answers_for_goes_on_after_a_moment()
    {
        var curve = Curve(7);
        _window.Playing = [curve];
        _knobs.Held(7, true);
        _knobs.Moved(7, 0.3);
        Tick();
        _knobs.Held(7, false);
        Tick();
        Assert.True(curve.Held);
        Tick(WindowKnobs.Grace);
        Assert.False(curve.Held);
    }

    [Fact]
    public void A_plugin_that_only_says_new_values_ends_its_move_when_it_is_quiet()
    {
        _knobs.Moved(3, 0.5);
        Tick();
        _knobs.Moved(3, 0.6);
        Tick();
        Tick(WindowKnobs.Quiet);
        Assert.Equal([(true, false), (false, false), (false, true)], _window.Sent.Select(m => (m.Began, m.Ended)));
        Assert.All(_window.Sent, m => Assert.False(m.ByHand));
        Assert.Equal(new KnobPoint(null, 0.5), _window.Sent[0].Points[0]);      // stopped: no time
        Tick(1000);
        Assert.Equal(3, _window.Sent.Count);
    }

    [Fact]
    public void A_preset_is_not_a_hand_and_the_curves_say_their_value_again()
    {
        var curve = Curve(2);
        curve.Now = 0.5;
        _window.Playing = [curve];
        Tick();
        for (uint id = 0; id < 10; id++) { _knobs.Held(id, true); _knobs.Moved(id, 0.7); _knobs.Held(id, false); }
        Tick(); Tick(1000);
        Assert.Empty(_window.Sent);
        Assert.False(curve.Held);
        Assert.Equal([(2u, 0.5), (2u, 0.5)], _window.Shown);
        // The app reads the values anew, and shows none of them.
        Assert.Equal([new KnobsSet("m1", "synth", null)], _window.Sets);
    }

    [Fact]
    public void Closing_the_window_ends_the_move()
    {
        var curve = Curve(7);
        _window.Playing = [curve];
        _knobs.Held(7, true);
        _knobs.Moved(7, 0.3);
        _knobs.Moved(99, 0.3);                  // one that cannot be turned
        Tick();
        _knobs.Close();
        Assert.Equal((7u, true), (_window.Sent[^1].Parameter, _window.Sent[^1].Ended));
        Assert.DoesNotContain(_window.Sent, m => m.Parameter == 99);
        Assert.False(curve.Held);
    }

    private void Click(params (uint Id, double Value)[] knobs)
    {
        foreach (var (id, value) in knobs) { _knobs.Held(id, true); _knobs.Moved(id, value); _knobs.Held(id, false); }
    }

    [Fact]
    public void A_band_added_with_a_click_is_no_hand_on_its_knobs()
    {
        // Pro-Q: a double click sets the new band's frequency and gain and switches it on.
        var frequency = Curve(2);
        frequency.Now = 0.5;
        _window.Playing = [frequency];
        Tick(heard: 1);
        Click((2, 0.3), (3, 0.6), (50, 1));
        Tick();
        Tick();
        Assert.Empty(_window.Sent);
        Assert.False(frequency.Held);
        Assert.Equal([(2u, 0.5), (2u, 0.5)], _window.Shown);        // the curve's again
        // Told once, with the first knob that slides (not the switch).
        Assert.Equal((2u, 0.3), Assert.Single(_window.Sets).Shown is { } shown ? (shown.Parameter, shown.Points[0].Value) : default);
        // A switch by itself, and a double click that resets a band's dot, are.
        Click((50, 0));
        Tick();
        Click((2, 0.5), (3, 0.5));
        Tick();
        Assert.Equal([50u, 2u, 3u], _window.Sent.Select(m => m.Parameter).Take(1).Concat(_window.Sent.Skip(1).Select(m => m.Parameter).Order()));
    }

    [Fact]
    public void Values_that_change_together_without_the_mouse_show_nothing()
    {
        foreach (uint id in new uint[] { 2, 3, 50 }) _knobs.Moved(id, 0.4);
        Tick(); Tick(1000);
        Assert.Empty(_window.Sent);
        Assert.Null(Assert.Single(_window.Sets).Shown);
    }

    [Fact]
    public void A_drag_of_many_knobs_is_a_hand()
    {
        // Three bands of an equaliser dragged together: frequency and gain of each.
        for (uint id = 1; id <= 6; id++) { _knobs.Held(id, true); _knobs.Moved(id, 0.5); }
        Tick();
        Assert.Equal(6, _window.Sent.Count);
        Assert.All(_window.Sent, m => Assert.True(m is { Began: true, Ended: false, ByHand: true }));
    }

    [Fact]
    public void Letting_go_while_stopped_does_not_turn_the_knob_back()
    {
        var curve = Curve(7);
        _window.Playing = [curve];
        curve.Rest(0);
        Tick();
        _knobs.Held(7, true);
        _knobs.Moved(7, 0.9);
        Tick();
        curve.Rest(0);
        _knobs.Held(7, false);
        Tick();
        curve.Rest(0);
        Tick(WindowKnobs.Grace);
        curve.Rest(0);
        Tick(); Tick();
        Assert.False(curve.Held);
        Assert.Equal([(7u, 0.5)], _window.Shown);
        // The playhead moves: the curve has it again.
        curve.Rest(48000);
        Tick();
        Assert.Equal([(7u, 0.5), (7u, 0.5)], _window.Shown);
    }

    [Fact]
    public void Where_a_move_started_is_the_curves_value_when_the_plugin_does_not_say()
    {
        var curve = Curve(7);
        curve.Now = 0.4;
        _window.Playing = [curve];
        _knobs.Held(7, true);
        _knobs.Moved(7, 0.8);
        curve.Rest(0);              // the curve has let go before the move is told
        Tick();
        Assert.Equal(0, _window.Sent[0].From);          // the plug-in's own answer first
        var other = new Thread(() => { _knobs.Held(8, true); _knobs.Moved(8, 0.8); });
        var eight = Curve(8);
        eight.Now = 0.4;
        _window.Playing = [curve, eight];
        other.Start(); other.Join();
        eight.Rest(0);
        Tick();
        Assert.Equal(0.4, _window.Sent.First(m => m.Parameter == 8).From);
    }
}
