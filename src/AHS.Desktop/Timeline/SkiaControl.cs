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

    /// <summary>
    /// Something moves over this control (a playhead), so the same drawing is shown again and again: from its second time on it is
    /// replayed instead of worked out. Only for a drawing that does not ask the canvas what is in view.
    /// </summary>
    protected virtual bool Replays => false;

    /// <summary>Where the last <see cref="Paint"/> draws, when that is only a part of the control: the rest of the window is left alone.</summary>
    protected virtual Rect? DrawnIn => null;

    /// <summary>Told of every drawing: the kind of control, and how long it took in ms (measurements; on the drawing thread).</summary>
    internal static Action<string, double>? DrawTimed { get; set; }

    /// <summary>Told of every control that makes its drawing anew (the checks).</summary>
    internal static Action<SkiaControl>? Painted { get; set; }

    /// <summary>Nothing is kept: every drawing is made from scratch (the checks compare with that).</summary>
    internal static bool Afresh { get; set; }

    // ---- Parts that are kept ---------------------------------------------------------------------------

    private readonly Dictionary<string, (object Key, KeptDrawing Drawing)> _parts = [];
    /// <summary>The parts the drawing being made now is of.</summary>
    private List<KeptDrawing>? _used;

    /// <summary>
    /// A part of the drawing that is kept for as long as <paramref name="key"/> and the control's size stay the same. To be called from
    /// <see cref="Paint"/>; <paramref name="drawing"/> is only asked for when there is none yet. The key has to name everything the part shows.
    /// </summary>
    protected Action<SKCanvas> Keep(string part, object key, Func<Action<SKCanvas, float, float>> drawing)
    {
        var (w, h) = ((float)Bounds.Width, (float)Bounds.Height);
        if (Afresh) { var now = drawing(); return c => now(c, w, h); }
        key = (key, Bounds.Size);
        bool there = _parts.TryGetValue(part, out var kept);
        if (!there || !kept.Key.Equals(key))
        {
            var made = new KeptDrawing(drawing(), w, h);
            if (there) kept.Drawing.LetGo();
            _parts[part] = kept = (key, made);
        }
        kept.Drawing.Hold();
        (_used ??= []).Add(kept.Drawing);
        return kept.Drawing.Draw;
    }

    /// <summary>Out of the window nothing is kept.</summary>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        foreach (var (_, drawing) in _parts.Values) drawing.LetGo();
        _parts.Clear();
    }

    public override void Render(DrawingContext context)
    {
        Painted?.Invoke(this);
        var paint = Paint();
        var used = _used;
        _used = null;
        if (paint is not null) context.Custom(new Operation(Bounds.Size, DrawnIn, paint, used, Replays && !Afresh, GetType().Name));
        else if (used is not null) foreach (var drawing in used) drawing.LetGo();
    }

    /// <summary>One drawing as Avalonia has it: drawn whenever something in its place changes, and disposed of once another has taken over.</summary>
    private sealed class Operation(Size size, Rect? place, Action<SKCanvas, float, float> paint, List<KeptDrawing>? used, bool replays, string name) : ICustomDrawOperation
    {
        private KeptDrawing? _whole;
        private bool _drawn;
        private int _gone;

        public Rect Bounds { get; } = place ?? new Rect(size);
        public bool HitTest(Point p) => Bounds.Contains(p);
        public bool Equals(ICustomDrawOperation? other) => false;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _gone, 1) != 0) return;
            _whole?.LetGo();
            if (used is not null) foreach (var drawing in used) drawing.LetGo();
        }

        public void Render(ImmediateDrawingContext context)
        {
            if (!context.TryGetFeature<ISkiaSharpApiLeaseFeature>(out var feature)) return;
            long started = Stopwatch.GetTimestamp();
            using (var lease = feature.Lease())
            {
                var canvas = lease.SkCanvas;
                var (w, h) = ((float)size.Width, (float)size.Height);
                canvas.Save();
                canvas.ClipRect(new SKRect(0, 0, w, h));
                if (place is { } p) canvas.ClipRect(new SKRect((float)p.Left, (float)p.Top, (float)p.Right, (float)p.Bottom));
                if (replays && _drawn) (_whole ??= new KeptDrawing(paint, w, h)).Draw(canvas);
                else paint(canvas, w, h);
                canvas.Restore();
            }
            _drawn = true;
            DrawTimed?.Invoke(name, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }
}

/// <summary>
/// A drawing recorded the first time it is drawn and replayed after that. Whoever draws it holds it, on whichever thread: the recording
/// goes when the last one has let go.
/// </summary>
internal sealed class KeptDrawing(Action<SKCanvas, float, float> draw, float width, float height)
{
    private readonly object _gate = new();
    private SKPicture? _picture;
    private int _held = 1;

    private static int _recorded;
    /// <summary>The recordings there are now (the checks).</summary>
    internal static int Recorded => Volatile.Read(ref _recorded);

    public void Hold() { lock (_gate) _held++; }

    public void LetGo()
    {
        lock (_gate)
        {
            if (--_held > 0 || _picture is null) return;
            _picture.Dispose();
            _picture = null;
            Interlocked.Decrement(ref _recorded);
        }
    }

    public void Draw(SKCanvas canvas)
    {
        lock (_gate)
        {
            if (_held <= 0) { draw(canvas, width, height); return; }
            if (_picture is null)
            {
                using var recorder = new SKPictureRecorder();
                // Sorted by place: of a narrow strip only what is in it is replayed.
                draw(recorder.BeginRecording(new SKRect(0, 0, width, height), useRTree: true), width, height);
                _picture = recorder.EndRecording();
                Interlocked.Increment(ref _recorded);
            }
            canvas.DrawPicture(_picture);
        }
    }
}
