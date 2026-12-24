namespace HSAssist.Server;

/// <summary>What a click (a press without a drag) on a drum lane comes to.</summary>
public enum LaneClick { Nothing, Add, Remove, Select, SetStart }

/// <summary>
/// Clicks on a drum lane. Only Draw mode adds and removes hits; without it a click on a hit selects it and one on the
/// empty lane sets the start point, as on the ruler.
/// </summary>
public static class LaneClicks
{
    /// <summary>What to say when a click would have added or removed a hit in Draw mode.</summary>
    public const string Hint = "Press B to draw hits";

    public static LaneClick Of(bool draw, bool right, bool onHit) => (draw, right, onHit) switch
    {
        (true, false, false) => LaneClick.Add,
        (true, _, true) => LaneClick.Remove,
        (false, false, true) => LaneClick.Select,
        (false, false, false) => LaneClick.SetStart,
        _ => LaneClick.Nothing,
    };

    /// <summary>Whether the click did not edit, but would have in Draw mode.</summary>
    public static bool Hints(bool draw, bool right, bool onHit) => !draw && Of(true, right, onHit) != LaneClick.Nothing;

    /// <summary>
    /// The time selection that holds the hit at <paramref name="hit"/> and no other of its lane (<paramref name="times"/>):
    /// one grid cell long, or up to the next hit when that is nearer.
    /// </summary>
    public static (double Start, double End) SpanOf(double hit, double cell, IEnumerable<double> times)
    {
        double end = hit + Math.Max(0.01, cell);
        // Hits less than 2 ms apart cannot be told apart by a selection.
        foreach (double t in times) if (t > hit + 0.002 && t < end) end = t;
        return (hit, end);
    }

    /// <summary>
    /// Whether a run drawn over a grid <paramref name="line"/> puts a hit there: not where a hit of the lane stands on it or
    /// just beside it (tapped, a little off), which stays as it is. One on another grid's line is no reason: straight hits and
    /// triplets stand side by side.
    /// </summary>
    public static bool IsFree(double line, double cell, IEnumerable<double> times)
    {
        double beside = Math.Max(0.002, Math.Min(0.035, cell / 5));
        return !times.Any(t => Math.Abs(t - line) <= beside);
    }
}

/// <summary>A hint that is not repeated while it still stands in the status bar.</summary>
public sealed class QuietHint(string text, double seconds = 8, Func<DateTime>? now = null)
{
    private readonly Func<DateTime> _now = now ?? (() => DateTime.UtcNow);
    private DateTime _next = DateTime.MinValue;

    /// <summary>The text when it is due, else "".</summary>
    public string Next()
    {
        var at = _now();
        if (at < _next) return "";
        _next = at.AddSeconds(seconds);
        return text;
    }
}
