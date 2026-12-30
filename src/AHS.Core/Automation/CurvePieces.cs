namespace HSAssist.Core.Automation;

/// <summary>A piece of a curve, in times from where it begins.</summary>
/// <param name="Points">Its points in time order.</param>
/// <param name="Length">Where the curve it is put into goes on with its own values.</param>
/// <param name="StartMade">The first point is no point of the curve: it says what value the piece begins with.</param>
/// <param name="EndMade">The same of the last, and the value it ends with.</param>
public sealed record CurvePiece(IReadOnlyList<AutomationPoint> Points, double Length, bool StartMade = false, bool EndMade = false)
{
    /// <summary>The points that were the curve's own.</summary>
    public IEnumerable<AutomationPoint> Own => Points.Skip(StartMade ? 1 : 0).SkipLast(EndMade ? 1 : 0);

    /// <summary>
    /// Where the same piece comes once more right after itself: picked points begin again at the last of them, so that a shape
    /// that ends where it began goes on without a seam. Points all at one time come again <paramref name="cell"/> later.
    /// </summary>
    public double Next(double cell) => EndMade ? Length : Points[^1].Time > 0 ? Points[^1].Time : cell;
}

/// <summary>
/// Cutting a piece out of a curve and putting one into it. The curve outside the piece stays as it was: where the values do not
/// meet, it goes from one to the other in the last half millisecond before the change.
/// </summary>
public static class CurvePieces
{
    /// <summary>
    /// How long before a change of value the value before it ends (seconds). What is on the beat where a piece begins is in the
    /// piece, and what is on the one where it ends is not, however those times were rounded: as it is for the hits of a time range.
    /// </summary>
    public const double Edge = 0.0005;

    /// <summary>Times closer than this are the same.</summary>
    private const double Same = 1e-6;

    /// <summary>What a curve is from <paramref name="start"/> to <paramref name="end"/>: its points there, and the values it has at both.</summary>
    public static CurvePiece Cut(IReadOnlyList<AutomationPoint> points, double start, double end, double fallback)
    {
        var (value, hold) = From(points, start, fallback);
        return new CurvePiece(
            [new(0, value, hold),
             .. points.Where(p => p.Time > start + Same && p.Time < end - Edge - Same).Select(p => p with { Time = p.Time - start }),
             new(Math.Max(0, end - Edge - start), Before(points, end - Edge, fallback))],
            end - start, StartMade: !points.Any(p => Math.Abs(p.Time - start) <= Same), EndMade: true);
    }

    /// <summary>
    /// Points of a curve that belong together, as a piece from the first to the last of them. A last one that holds its value does so
    /// as long as the one before it lasts (a single one: <paramref name="cell"/>), but no longer than until the curve's next point.
    /// </summary>
    public static CurvePiece Of(IReadOnlyList<AutomationPoint> points, IEnumerable<int> picked, double cell)
    {
        int[] at = [.. picked.Order()];
        if (at.Length == 0) throw new ArgumentException("No points.", nameof(picked));
        double start = points[at[0]].Time;
        var last = points[at[^1]];
        List<AutomationPoint> piece = [.. at.Select(i => points[i] with { Time = points[i].Time - start })];
        double lasts = !last.Hold ? 0 : at.Length > 1 ? last.Time - points[at[^2]].Time : cell;
        if (at[^1] + 1 < points.Count) lasts = Math.Min(lasts, points[at[^1] + 1].Time - last.Time);
        double end = last.Time - start;
        if (lasts <= 2 * Edge) return new CurvePiece(piece, end + Edge);
        piece.Add(new(end + lasts - Edge, last.Value));
        return new CurvePiece(piece, end + lasts, EndMade: true);
    }

    /// <summary>
    /// The curve with a piece put in at <paramref name="at"/>, in place of what it had there. One without points is a line at
    /// <paramref name="fallback"/>, and stays one outside the piece. No points: that line is all there is.
    /// </summary>
    public static List<AutomationPoint> Put(IReadOnlyList<AutomationPoint> points, double fallback, CurvePiece piece, double at)
    {
        double end = at + piece.Length;
        List<(AutomationPoint Point, bool Made)> all = [.. points.Where(p => p.Time < at - Edge - Same).Select(p => (p, false))];
        if (at > Edge) all.Add((new(at - Edge, Before(points, at - Edge, fallback)), true));
        for (int i = 0; i < piece.Points.Count; i++)
            all.Add((piece.Points[i] with { Time = at + piece.Points[i].Time }, i == 0 && piece.StartMade || i == piece.Points.Count - 1 && piece.EndMade));
        // The curve goes on: with a point of its own that is there, or with the value it has there.
        var (value, hold) = From(points, end, fallback);
        all.Add(points.LastOrDefault(p => Math.Abs(p.Time - end) <= Same) is { } own ? (own, false) : (new(end, value, hold), true));
        all.AddRange(points.Where(p => p.Time > end + Same).Select(p => (p, false)));

        // The points made here go again where the curve is the same without them.
        for (int i = 0; i < all.Count && all.Count > 1;)
        {
            if (all[i].Made && Needless(i > 0 ? all[i - 1].Point : null, all[i].Point, i + 1 < all.Count ? all[i + 1].Point : null)) { all.RemoveAt(i); i = Math.Max(0, i - 1); }
            else i++;
        }
        return points.Count == 0 && all is [(var one, true)] && Level(one.Value, fallback) ? [] : [.. all.Select(p => p.Point)];
    }

    private static bool Level(double a, double b) => Math.Abs(a - b) < 1e-9;

    /// <summary>The curve is the same without this point.</summary>
    private static bool Needless(AutomationPoint? before, AutomationPoint point, AutomationPoint? after)
    {
        if (before is null) return after is not null && Level(point.Value, after.Value);
        if (after is null) return Level(before.Value, point.Value);
        if (before.Hold) return Level(before.Value, point.Value) && (point.Hold || Level(point.Value, after.Value));
        if (point.Hold) return Level(before.Value, point.Value) && Level(point.Value, after.Value);
        return Level(point.Value, Between(before, after, point.Time));
    }

    /// <summary>The value a curve has from a time on, and whether it holds it.</summary>
    private static (double Value, bool Hold) From(IReadOnlyList<AutomationPoint> points, double time, double fallback)
    {
        if (points.Count == 0) return (fallback, false);
        int i = -1;
        while (i + 1 < points.Count && points[i + 1].Time <= time + Same) i++;
        if (i < 0) return (points[0].Value, false);
        return points[i].Hold || i + 1 == points.Count ? (points[i].Value, points[i].Hold) : (Between(points[i], points[i + 1], time), false);
    }

    /// <summary>The value a curve comes to just before a time.</summary>
    private static double Before(IReadOnlyList<AutomationPoint> points, double time, double fallback)
    {
        if (points.Count == 0) return fallback;
        int i = 0;
        while (i < points.Count && points[i].Time < time - Same) i++;
        if (i == 0) return points[0].Value;
        return points[i - 1].Hold || i == points.Count ? points[i - 1].Value : Between(points[i - 1], points[i], time);
    }

    /// <summary>A place on the straight line from one point to the next.</summary>
    private static double Between(AutomationPoint a, AutomationPoint b, double time) =>
        b.Time <= a.Time ? b.Value : a.Value + (b.Value - a.Value) * Math.Clamp((time - a.Time) / (b.Time - a.Time), 0, 1);
}
