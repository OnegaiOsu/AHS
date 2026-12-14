using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace HSAssist.Desktop.Timeline;

/// <summary>
/// A control drawn straight into Avalonia's Skia canvas. On the UI thread, <see cref="Paint"/> takes
/// what the drawing needs (a closure over values that will not change) and the render thread runs it.
/// </summary>
public abstract class SkiaControl : Control
{
    /// <summary>The drawing for the current state, or null to draw nothing. Runs on the UI thread; the returned action on the render thread.</summary>
    protected abstract Action<SKCanvas, float, float>? Paint();

    public override void Render(DrawingContext context)
    {
        if (Paint() is { } paint) context.Custom(new Operation(new Rect(Bounds.Size), paint, GetType().Name));
    }

    private sealed class Operation(Rect bounds, Action<SKCanvas, float, float> paint, string name) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point p) => bounds.Contains(p);
        public bool Equals(ICustomDrawOperation? other) => false;
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            if (!context.TryGetFeature<ISkiaSharpApiLeaseFeature>(out var feature)) return;
            long started = Stopwatch.GetTimestamp();
            using (var lease = feature.Lease())
            {
                var canvas = lease.SkCanvas;
                canvas.Save();
                canvas.ClipRect(new SKRect(0, 0, (float)bounds.Width, (float)bounds.Height));
                paint(canvas, (float)bounds.Width, (float)bounds.Height);
                canvas.Restore();
            }
            FrameStats.Draw(name, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }
}

/// <summary>Draw times per control and frame times, for the timeline's numbers (the --bench check).</summary>
public static class FrameStats
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, List<double>> Draws = [];
    private static readonly List<double> Frames = [];
    private static long _last;
    public static bool Recording { get; private set; }

    public static void Start()
    {
        lock (Gate) { Draws.Clear(); Frames.Clear(); _last = 0; Recording = true; }
    }

    public static void Draw(string name, double ms)
    {
        if (!Recording) return;
        lock (Gate)
        {
            if (!Draws.TryGetValue(name, out var list)) Draws[name] = list = [];
            list.Add(ms);
        }
    }

    /// <summary>Called once per rendered frame (the playhead layer draws every frame while it moves).</summary>
    public static void Frame()
    {
        if (!Recording) return;
        long now = Stopwatch.GetTimestamp();
        lock (Gate)
        {
            if (_last != 0) Frames.Add(Stopwatch.GetElapsedTime(_last, now).TotalMilliseconds);
            _last = now;
        }
    }

    public static List<string> Report()
    {
        lock (Gate)
        {
            Recording = false;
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
