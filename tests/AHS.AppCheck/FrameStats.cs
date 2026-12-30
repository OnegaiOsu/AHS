using System.Diagnostics;
using HSAssist.Desktop.Timeline;

namespace HSAssist.Desktop.AppCheck;

/// <summary>Draw times per control and frame times, for the timeline's numbers.</summary>
internal static class FrameStats
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, List<double>> Draws = [];
    private static readonly List<double> Frames = [];
    private static long _last;

    public static void Start()
    {
        lock (Gate) { Draws.Clear(); Frames.Clear(); _last = 0; }
        SkiaControl.DrawTimed = Draw;
    }

    private static void Draw(string name, double ms)
    {
        long now = Stopwatch.GetTimestamp();
        lock (Gate)
        {
            if (!Draws.TryGetValue(name, out var list)) Draws[name] = list = [];
            list.Add(ms);
            // The playhead's layer is drawn in every frame while it moves.
            if (name != nameof(Playhead)) return;
            if (_last != 0) Frames.Add(Stopwatch.GetElapsedTime(_last, now).TotalMilliseconds);
            _last = now;
        }
    }

    public static List<string> Report()
    {
        SkiaControl.DrawTimed = null;
        lock (Gate)
        {
            static double P(List<double> v, double q) { if (v.Count == 0) return 0; var s = v.Order().ToList(); return s[Math.Min(s.Count - 1, (int)(q * s.Count))]; }
            var lines = new List<string>();
            if (Frames.Count > 0)
                lines.Add($"frames: {Frames.Count}, {1000 / Frames.Average():0.0} fps mean, interval median {P(Frames, 0.5):0.0} ms, p99 {P(Frames, 0.99):0.0} ms, max {Frames.Max():0.0} ms");
            foreach (var (name, v) in Draws.OrderBy(d => d.Key))
                lines.Add($"draw {name}: {v.Count} draws, median {P(v, 0.5):0.00} ms, p99 {P(v, 0.99):0.00} ms");
            return lines;
        }
    }
}
