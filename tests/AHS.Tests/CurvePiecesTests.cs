using HSAssist.Core.Automation;

namespace HSAssist.Tests;

public sealed class CurvePiecesTests
{
    private static double At(IReadOnlyList<AutomationPoint> curve, double time) => new AutomationCurve(curve, 0).At(time, 100);

    /// <summary>A piece of one curve put into another: inside it is the one, before and after it the other.</summary>
    private static List<AutomationPoint> Copied(IReadOnlyList<AutomationPoint> from, double start, double end, IReadOnlyList<AutomationPoint> onto, double at)
    {
        var got = CurvePieces.Put(onto, 100, CurvePieces.Cut(from, start, end, 100), at);
        double stop = at + end - start;
        Assert.Equal(got.OrderBy(p => p.Time), got);
        // Just before and just after every point too: on one, a rounded time could fall on either side of a step.
        var points = from.Select(p => p.Time - start + at).Concat(onto.Select(p => p.Time)).SelectMany(t => new[] { t - 1e-5, t + 1e-5 });
        foreach (double t in Enumerable.Range(0, 400).Select(i => i * 0.05).Concat([at, stop, at + 0.0001, stop + 0.0001]).Concat(points))
        {
            if (t < 0 || t >= at - 2 * CurvePieces.Edge && t < at - 1e-9 || t >= stop - 2 * CurvePieces.Edge && t < stop - 1e-9) continue;     // where the value changes over
            double expected = t >= at - 1e-9 && t < stop - 1e-9 ? At(from, Math.Max(start, t - at + start)) : At(onto, t);
            if (Math.Abs(expected - At(got, t)) >= 1e-6)
                Assert.Fail($"at {t}: {At(got, t)}, not {expected}. Piece {start} to {end} at {at}\nfrom {string.Join(" ", from)}\nonto {string.Join(" ", onto)}\ngot {string.Join(" ", got)}");
        }
        return got;
    }

    [Fact]
    public void Any_piece_of_any_curve_is_the_same_where_it_lands_and_the_rest_stays()
    {
        var random = new Random(19);
        List<AutomationPoint> Curve()
        {
            var points = new List<AutomationPoint>();
            for (int i = random.Next(0, 9); i > 0; i--)
                // On the beat or off it, some at one time (a vertical step), some at the same value.
                points.Add(new(random.Next(3) == 0 ? Math.Round(random.NextDouble() * 18, 3) : random.Next(0, 19), random.Next(3) == 0 ? 50 : random.Next(5, 101), random.Next(3) == 0));
            return [.. points.OrderBy(p => p.Time)];
        }
        for (int i = 0; i < 3000; i++)
        {
            double start = random.Next(0, 10), length = random.Next(1, 6), at = random.Next(4) == 0 ? start + length : random.Next(0, 12);
            var from = Curve();
            if (from.Count > 0) Copied(from, start, start + length, random.Next(2) == 0 ? from : Curve(), at);
        }
    }

    [Fact]
    public void A_held_value_stays_held_and_a_hit_right_after_the_copy_keeps_its_own()
    {
        AutomationPoint[] steps = [new(0, 100, true), new(2, 50, true), new(4, 80)];
        var got = Copied(steps, 1, 3, [new(0, 60), new(20, 60)], 10);
        Assert.Equal(100, At(got, 10.9));
        Assert.Equal(50, At(got, 11));
        Assert.Equal(60, At(got, 12));
    }

    [Fact]
    public void It_adds_no_points_where_the_curve_is_the_same_without_them()
    {
        AutomationPoint[] dip = [new(0, 100), new(2.5, 100), new(3, 40), new(3.5, 100)];
        Assert.Equal([.. dip, new(4.5, 100), new(5, 40), new(5.5, 100)], Copied(dip, 2, 4, dip, 4));
        AutomationPoint[] level = [new(1, 70)];
        Assert.Equal(level, Copied(level, 2, 4, level, 4));
        // A saw, from beat to beat: one point more a time than was drawn, for the step.
        AutomationPoint[] saw = [new(0, 100), new(2, 20)];
        var twice = Copied(saw, 0, 2, saw, 2);
        Assert.Equal([new(0, 100), new(2, 100)], twice.Where(p => p.Value == 100));
        Assert.Equal(4, twice.Count);
    }

    [Fact]
    public void A_curve_with_no_points_is_a_line_that_goes_on_outside_the_piece()
    {
        AutomationPoint[] fade = [new(0, 80), new(2, 40)];
        var got = Copied(fade, 0, 2, [], 6);
        Assert.Equal((100, 80, 100), (At(got, 3), At(got, 6), At(got, 9)));
        Assert.Empty(CurvePieces.Put([], 100, CurvePieces.Cut([new(9, 100), new(12, 40)], 2, 4, 100), 6));      // the piece is that line
    }

    [Fact]
    public void A_piece_can_be_put_down_again_and_again()
    {
        List<AutomationPoint> curve = [new(0, 100), new(1, 30, true), new(1.5, 90), new(2, 60), new(9, 60)];
        var first = curve.ToList();
        for (int i = 1; i <= 20; i++) curve = CurvePieces.Put(curve, 100, CurvePieces.Cut(curve, 2 * (i - 1), 2 * i, 100), 2 * i);
        foreach (double t in new[] { 0, 0.3, 0.999, 1, 1.2, 1.5, 1.8 }) Assert.Equal(At(first, t), At(curve, 40 + t), 9);
        Assert.Equal(60, At(curve, 42), 9);
    }

    // ---- Points picked by hand ---------------------------------------------------------------------

    private static CurvePiece Of(IReadOnlyList<AutomationPoint> curve, params int[] picked) => CurvePieces.Of(curve, picked, 0.5);

    [Fact]
    public void Picked_points_come_as_they_are_and_the_rest_stays()
    {
        AutomationPoint[] curve = [new(0, 100), new(4, 100), new(5, 80), new(6, 40), new(9, 100)];
        var piece = Of(curve, 2, 3);
        Assert.Equal([new(0, 80), new(1, 40)], piece.Own);
        // Two points, and a step to them and back; what was under them is gone.
        var got = CurvePieces.Put([new(0, 60), new(12.5, 10), new(20, 60)], 100, piece, 12);
        Assert.Equal((80, 40), (At(got, 12), At(got, 13)));
        Assert.Equal([new(12, 80), new(13, 40)], got.Where(p => p.Time is >= 12 and <= 13));
        Assert.Equal(At([new(0, 60), new(12.5, 10), new(20, 60)], 14), At(got, 14), 9);
        Assert.Equal(At([new(0, 60), new(12.5, 10), new(20, 60)], 11.9), At(got, 11.9), 9);
        // On a line at their own values, nothing but them.
        Assert.Equal([new(0, 50), new(3, 50), new(4, 90), new(5, 50)], CurvePieces.Put([new(0, 50)], 100, Of([new(1, 50), new(2, 90), new(3, 50)], 0, 1, 2), 3));
    }

    [Fact]
    public void A_shape_that_ends_as_it_began_goes_on_without_a_seam()
    {
        List<AutomationPoint> curve = [new(1, 100), new(2, 40), new(3, 100)];
        var piece = Of(curve, 0, 1, 2);
        Assert.Equal(2, piece.Next(0.5));
        Assert.Equal([new(1, 100), new(2, 40), new(3, 100), new(4, 40), new(5, 100)], CurvePieces.Put(curve, 100, piece, 1 + piece.Next(0.5)));
    }

    [Fact]
    public void Held_steps_go_on_in_their_rhythm()
    {
        List<AutomationPoint> gate = [new(1, 100, true), new(2, 30, true), new(8, 100)];
        var piece = Of(gate, 0, 1);
        Assert.Equal(2, piece.Next(0.5));       // the second lasts as long as the first
        var got = CurvePieces.Put(gate, 100, piece, 1 + piece.Next(0.5));
        Assert.Equal([100, 30, 100, 30, 30], new[] { 1.5, 2.5, 3.5, 4.5, 6 }.Select(t => At(got, t)));
        // Where the next point comes sooner, it lasts until there.
        Assert.Equal(1.25, Of([new(1, 100, true), new(2, 30, true), new(2.25, 100)], 0, 1).Next(0.5));
    }

    [Fact]
    public void One_point_comes_again_a_cell_of_the_grid_later()
    {
        Assert.Equal(0.5, Of([new(1, 100), new(2, 40), new(3, 100)], 1).Next(0.5));
        Assert.Equal(0.5, Of([new(1, 100), new(2, 40, true), new(3, 100)], 1).Next(0.5));
    }
}
