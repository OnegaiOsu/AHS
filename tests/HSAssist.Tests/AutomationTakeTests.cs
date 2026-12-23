using HSAssist.Core.Automation;
using HSAssist.Plugins;

namespace HSAssist.Tests;

/// <summary>A knob turned while the song plays, written into its parameter's curve.</summary>
public sealed class AutomationTakeTests
{
    private static AutomationTake Take(double from, int steps, params (double Time, double Value)[] points)
    {
        var take = new AutomationTake(from, steps);
        foreach (var (t, v) in points) take.Add(t, v);
        return take;
    }

    private static (double, double)[] Points(IEnumerable<AutomationPoint> points) => [.. points.Select(p => (p.Time, p.Value))];

    [Fact]
    public void A_first_recording_starts_at_the_value_before_the_hand_and_stays_where_it_was_left()
    {
        var curve = Take(0.2, 0, (1, 0.3), (1.02, 0.32), (1.04, 0.34), (1.06, 0.4)).Into([]);
        Assert.Equal([(1, 0.2), (1, 0.3), (1.04, 0.34), (1.06, 0.4)], Points(curve));
        var asCurve = new AutomationCurve(curve, 0);
        Assert.Equal([0.2, 0.3, 0.4, 0.4], new[] { 0, 1, 1.06, 9 }.Select(t => asCurve.At(t, 0)));
        Assert.True(new AutomationTake(0.2, 0).Empty);
    }

    [Fact]
    public void The_curve_around_a_recording_stays_as_it_was()
    {
        AutomationPoint[] old = [new(0, 0), new(1.02, 0.9), new(1.03, 0.8), new(4, 0.4)];
        var curve = new AutomationCurve(Take(0, 0, (1, 0.5), (1.025, 0.6), (2, 0.6)).Into(old), 0);
        var before = new AutomationCurve(old, 0);
        foreach (double t in new[] { 0, 0.5, 0.99, 2, 2.5, 3.9, 5 }) Assert.Equal(before.At(t, 0), curve.At(t, 0), 4);
        Assert.Equal([0.5, 0.6, 0.6], new[] { 1, 1.025, 1.99 }.Select(t => Math.Round(curve.At(t, 0), 4)));
        // A step that was going on goes on.
        curve = new AutomationCurve(Take(0, 0, (1, 0.5), (1.5, 0.5)).Into([new(0, 0.1, Hold: true), new(3, 0.9)]), 0);
        Assert.Equal([0.1, 0.5, 0.1, 0.1, 0.9], new[] { 0.5, 1.2, 1.5, 2.9, 3 }.Select(t => Math.Round(curve.At(t, 0), 4)));
    }

    [Fact]
    public void A_knob_that_stood_still_moves_off_where_it_moved_off()
    {
        var curve = new AutomationCurve(Take(0.5, 0, (1, 0.6), (4, 0.7), (4.02, 0.8)).Into([]), 0);
        Assert.Equal(0.6, curve.At(3.9, 0), 4);
        Assert.Equal(0.7, curve.At(4, 0), 4);
    }

    [Fact]
    public void A_loop_that_comes_round_is_recorded_over()
    {
        double[] loop = [2, 4];
        var take = new AutomationTake(0.1, 0);
        foreach (var (t, v) in new[] { (3.0, 0.3), (3.98, 0.3), (2.01, 0.3), (2.5, 0.3), (2.52, 0.6), (3.2, 0.6) }) take.Add(t, v, loop);
        var curve = new AutomationCurve(take.Into([]), 0);
        // Held through the loop's end and start; the second time round goes over the first until the hand is off.
        Assert.Equal([0.1, 0.3, 0.3, 0.6, 0.6, 0.3, 0.3, 0.3], new[] { 1.9, 2, 2.4, 2.52, 3.1, 3.2, 3.9, 9 }.Select(t => Math.Round(curve.At(t, 0), 4)));
    }

    [Fact]
    public void A_stepped_parameter_steps()
    {
        var points = Take(0, 4, (1, 0.02), (1.5, 0.3), (1.6, 0.26), (2, 0.74), (3, 0.74)).Into([]);
        Assert.Equal([(1, 0), (1.5, 0.25), (2, 0.75), (3, 0.75)], Points(points));
        Assert.All(points, p => Assert.True(p.Hold));
    }

    [Fact]
    public void A_long_recording_keeps_few_points_and_its_shape()
    {
        var take = new AutomationTake(0.5, 0);
        static double Shape(double t) => 0.5 + 0.4 * Math.Sin(t);
        for (int i = 0; i <= 3000; i++) take.Add(i * 0.01, Shape(i * 0.01));
        var points = take.Into([]);
        Assert.InRange(points.Count, 20, 150);
        var curve = new AutomationCurve(points, 0);
        for (double t = 0; t < 30; t += 0.05) Assert.Equal(Shape(t), curve.At(t, 0), AutomationTake.Tolerance + 0.001);
    }

    [Fact]
    public void A_knobs_move_crosses_to_the_app_as_it_is()
    {
        var move = new KnobMove("midi:t1", "d1", 77, "Filter Cutoff", 0, true, true, false, true, 0.25, [new(null, 0.3), new(1.5, 0.4)]);
        var node = System.Text.Json.Nodes.JsonNode.Parse(Protocol.Event(Ops.KnobMoved, move))!;
        Assert.Equal("knobMoved", (string?)node["event"]);
        var read = System.Text.Json.JsonSerializer.Deserialize<KnobMove>(node, Protocol.Json)!;
        Assert.Equal(move.Points, read.Points);
        Assert.Equal(move, read with { Points = move.Points });
    }
}
