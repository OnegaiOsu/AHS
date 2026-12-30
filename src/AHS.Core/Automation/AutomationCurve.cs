namespace HSAssist.Core.Automation;

/// <summary>A point of an automation curve.</summary>
/// <param name="Time">Song time in seconds (as the editor plays it).</param>
/// <param name="Value">The parameter's value at that time.</param>
/// <param name="Hold">Keep this value until the next point (a step); otherwise slide linearly to it.</param>
public sealed record AutomationPoint(double Time, double Value, bool Hold = false);

/// <summary>
/// One parameter's curve on one lane, and the step its values are rounded to before export. The plug-in host compiles
/// this file too: playback follows a curve exactly as the export reads it.
/// </summary>
public sealed record AutomationCurve(IReadOnlyList<AutomationPoint> Points, double Step)
{
    /// <summary>
    /// The curve's raw value at a time: held before the first and after the last point. At a step the new value counts,
    /// so a hit placed on the step has it.
    /// </summary>
    public double At(double time, double fallback)
    {
        var points = Points;
        if (points.Count == 0) return fallback;
        if (time < points[0].Time) return points[0].Value;
        if (time >= points[^1].Time) return points[^1].Value;
        // The last point at or before the time (points are in time order; a drawn curve has thousands, a song thousands of hits).
        int lo = 0, hi = points.Count - 1;
        while (hi - lo > 1)
        {
            int mid = (lo + hi) / 2;
            if (points[mid].Time <= time) lo = mid; else hi = mid;
        }
        AutomationPoint a = points[lo], b = points[hi];
        return a.Hold ? a.Value : a.Value + (b.Value - a.Value) * (time - a.Time) / (b.Time - a.Time);
    }

    /// <summary>A plug-in parameter's value (0..1) at a time, rounded to the curve's step.</summary>
    public double DeviceAt(double time, double fallback)
    {
        double raw = At(time, fallback);
        return Math.Round(Math.Clamp(Step > 0 ? Math.Round(raw / Step) * Step : raw, 0, 1), 6);
    }

    /// <summary>The times at which a plug-in parameter's value jumps: a step, or points that share a time.</summary>
    public IEnumerable<double> Jumps()
    {
        for (int i = 1; i < Points.Count; i++)
        {
            AutomationPoint a = Points[i - 1], b = Points[i];
            if ((a.Hold || b.Time <= a.Time) && a.Value != b.Value) yield return b.Time;
        }
    }
}
