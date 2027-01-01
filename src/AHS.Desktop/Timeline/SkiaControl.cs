using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace AHS.Desktop.Timeline;

/// <summary>
/// A control drawn straight into Avalonia's Skia canvas. On the UI thread, <see cref="Paint"/> takes
/// what the drawing needs (a closure over values that will not change) and the render thread runs it.
/// </summary>
public abstract class SkiaControl : Control
{
    /// <summary>The drawing for the current state, or null to draw nothing. Runs on the UI thread; the returned action on the render thread.</summary>
    protected abstract Action<SKCanvas, float, float>? Paint();

    /// <summary>Told of every drawing: the kind of control, and how long it took in ms (measurements; on the drawing thread).</summary>
    internal static Action<string, double>? DrawTimed { get; set; }

    /// <summary>Told of every control that makes its drawing anew (the checks).</summary>
    internal static Action<SkiaControl>? Painted { get; set; }

    public override void Render(DrawingContext context)
    {
        Painted?.Invoke(this);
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
            DrawTimed?.Invoke(name, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }
}
