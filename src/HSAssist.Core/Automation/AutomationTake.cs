namespace HSAssist.Core.Automation;

/// <summary>
/// A knob turned by hand while the song plays, as points for its curve: what it did takes the curve's place where it was
/// held, and the curve goes on as it was before and after (a loop that came round while it was held was recorded over).
/// </summary>
/// <param name="from">The value before the hand came, for a parameter without a curve.</param>
/// <param name="steps">How many steps the parameter has (1: a switch; 0: it slides).</param>
public sealed class AutomationTake(double from, int steps)
{
    /// <summary>Points that change the drawn line by no more than this are left out.</summary>
    public const double Tolerance = 0.004;
    /// <summary>A knob that stood still this long moves off just before the new point (<see cref="Off"/>), not on a slide all the way from the old one, seconds.</summary>
    private const double Pause = 0.15, Off = 0.03;

    /// <summary>A choice or a switch jumps; one with very many steps is as good as sliding.</summary>
    private readonly int _steps = steps <= 64 ? steps : 0;

    /// <summary>One list each time the song went on without a jump, in time order.</summary>
    private readonly List<List<AutomationPoint>> _passes = [];

    public bool Empty => _passes.Count == 0;

    /// <summary>The knob has a value at a song time.</summary>
    /// <param name="loop">The loop playing (start and end), if any.</param>
    public void Add(double time, double value, double[]? loop = null)
    {
        time = Math.Round(Math.Max(0, time), 4);
        value = Math.Clamp(value, 0, 1);
        if (_steps > 0) value = Math.Round(value * _steps) / _steps;
        AutomationPoint At(double t, double v) => new(t, v, Hold: _steps > 0);
        if (_passes.Count == 0) { _passes.Add([At(time, value)]); return; }
        var pass = _passes[^1];
        var last = pass[^1];
        if (time < last.Time - Off)
        {
            // The loop came round: held to its end, and from its start on.
            if (loop is [var start, var end] && last.Time <= end && time >= start)
            {
                pass.Add(At(end, last.Value));
                pass = [At(start, last.Value)];
            }
            else pass = [At(time, value)];
            _passes.Add(pass);
            last = pass[^1];
        }
        if (time - last.Time > Pause && value != last.Value && _steps == 0) pass.Add(At(Math.Round(time - Off, 4), last.Value));
        if (time <= last.Time) pass[^1] = At(last.Time, value); else pass.Add(At(time, value));
    }

    /// <summary>The curve with this in it.</summary>
    public List<AutomationPoint> Into(IReadOnlyList<AutomationPoint> curve)
    {
        List<AutomationPoint> result = [.. curve];
        foreach (var pass in _passes) result = Put(result, _steps > 0 ? Changes(pass) : Thin(pass));
        return result;
    }

    private List<AutomationPoint> Put(List<AutomationPoint> curve, List<AutomationPoint> pass)
    {
        double start = pass[0].Time, end = pass[^1].Time;
        var was = new AutomationCurve(curve, 0);
        double before = curve.Count > 0 ? was.At(start - 1e-6, 0) : from;
        List<AutomationPoint> result = [.. curve.Where(p => p.Time < start)];
        // Steps up to the hand's first value and back from its last, not slides.
        if (Math.Abs(before - pass[0].Value) > 1e-9) result.Add(new(start, before));
        result.AddRange(pass);
        if (curve.Count > 0)
        {
            double after = was.At(end, 0);
            bool holds = curve.LastOrDefault(p => p.Time <= end)?.Hold ?? false;
            if (Math.Abs(after - pass[^1].Value) > 1e-9) result.Add(new(end, after, holds));
            else result[^1] = result[^1] with { Hold = holds };
        }
        result.AddRange(curve.Where(p => p.Time > end));
        return result;
    }

    /// <summary>A stepped parameter: where it changes, and the end.</summary>
    private static List<AutomationPoint> Changes(List<AutomationPoint> pass) =>
        [.. pass.Where((p, i) => i == 0 || i == pass.Count - 1 || p.Value != pass[i - 1].Value)];

    /// <summary>The fewest of the points whose line stays within <see cref="Tolerance"/> of them all (Ramer, Douglas and Peucker's way).</summary>
    internal static List<AutomationPoint> Thin(List<AutomationPoint> points)
    {
        if (points.Count < 3) return points;
        var keep = new bool[points.Count];
        keep[0] = keep[^1] = true;
        var open = new Stack<(int, int)>([(0, points.Count - 1)]);
        while (open.TryPop(out var span))
        {
            var (a, b) = span;
            AutomationPoint from = points[a], to = points[b];
            double most = Tolerance;
            int at = -1;
            for (int i = a + 1; i < b; i++)
            {
                double line = to.Time > from.Time ? from.Value + (to.Value - from.Value) * (points[i].Time - from.Time) / (to.Time - from.Time) : from.Value;
                double off = Math.Abs(points[i].Value - line);
                if (off > most) (most, at) = (off, i);
            }
            if (at < 0) continue;
            keep[at] = true;
            open.Push((a, at));
            open.Push((at, b));
        }
        return [.. points.Where((_, i) => keep[i])];
    }
}
