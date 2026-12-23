using HSAssist.Core.Automation;

namespace HSAssist.Server;

/// <summary>Moving the points of an automation curve. None is ever lost: they pass neither their neighbours nor the song's ends.</summary>
public static class PointEdits
{
    /// <summary>How much slower a point moves than the hand while Shift is held.</summary>
    public const double Fine = 0.1;

    /// <summary>
    /// The points at <paramref name="moved"/> all moved by the same time and value: as far as asked, or as far as the first of
    /// them can go (its unmoved neighbour, the song's start or <paramref name="end"/>, the range's top or bottom), so they
    /// keep their shape.
    /// </summary>
    public static List<AutomationPoint> Move(IReadOnlyList<AutomationPoint> from, IReadOnlySet<int> moved, double time, double value, double min, double max, double end)
    {
        double earliest = double.MinValue, latest = double.MaxValue, lowest = double.MinValue, highest = double.MaxValue;
        foreach (int i in moved)
        {
            if (i < 0 || i >= from.Count) continue;
            var p = from[i];
            earliest = Math.Max(earliest, -p.Time);
            latest = Math.Min(latest, Math.Max(0, end - p.Time));
            if (i > 0 && !moved.Contains(i - 1)) earliest = Math.Max(earliest, from[i - 1].Time - p.Time);
            if (i < from.Count - 1 && !moved.Contains(i + 1)) latest = Math.Min(latest, from[i + 1].Time - p.Time);
            lowest = Math.Max(lowest, Math.Min(0, min - p.Value));
            highest = Math.Min(highest, Math.Max(0, max - p.Value));
        }
        time = Math.Clamp(time, Math.Min(0, earliest), Math.Max(0, latest));
        value = Math.Clamp(value, lowest, highest);
        return [.. from.Select((p, i) => moved.Contains(i) ? p with { Time = p.Time + time, Value = Math.Clamp(p.Value + value, min, max) } : p)];
    }

    /// <summary>The points between two times, either way round.</summary>
    public static HashSet<AutomationPoint> Between(IEnumerable<AutomationPoint> points, double a, double b) =>
        [.. points.Where(p => p.Time >= Math.Min(a, b) && p.Time <= Math.Max(a, b))];
}

/// <summary>Points selected together on one lane's curve (<paramref name="Curve"/> is the control's id).</summary>
public sealed record PointPick(string Lane, string Curve, HashSet<AutomationPoint> Points)
{
    /// <summary>Which of a curve's points they are now: a point that was changed or undone since is not one of them.</summary>
    public HashSet<int> In(string lane, string curve, IReadOnlyList<AutomationPoint> points) =>
        !string.Equals(lane, Lane, StringComparison.OrdinalIgnoreCase) || curve != Curve ? [] : [.. Enumerable.Range(0, points.Count).Where(i => Points.Contains(points[i]))];
}
