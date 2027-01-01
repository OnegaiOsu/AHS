using SkiaSharp;

namespace AHS.Desktop.Timeline;

/// <summary>
/// Live's overview, above the ruler: the whole song in the strip's width (sections, and every lane's
/// hits as ticks in its colour) with a box around what the arrangement shows. Click or drag to move
/// the view there; double-click shows the whole song.
/// </summary>
public sealed class Overview : SkiaControl
{
    public const double StripHeight = 18;
    private readonly Studio _studio;
    private readonly TimelineView _view;
    private bool _dragging;
    private static readonly Avalonia.Input.Cursor Hand = new(Avalonia.Input.StandardCursorType.Hand);

    public Overview(Studio studio, TimelineView view)
    {
        _studio = studio;
        _view = view;
        Height = StripHeight;
        Cursor = Hand;
        Avalonia.Controls.ToolTip.SetTip(this, "Overview (double-click: whole song)");
    }

    protected override Action<SKCanvas, float, float>? Paint()
    {
        if (_studio.Project is not { } p) return null;
        double duration = Math.Max(0.001, _view.Duration), start = _view.Start, visible = _view.Visible;
        // The sections, the lanes and their colours are the project's as it is at this version.
        var song = Keep("song", (p, _studio.Version, p.Hits, duration), () => Song(p, duration));
        return (c, w, h) =>
        {
            song(c);
            // What the arrangement shows.
            float v0 = (float)(start / duration * w), v1 = (float)(Math.Min(duration, start + visible) / duration * w);
            using var fill = new SKPaint { Color = Paints.Ink.WithAlpha(28) };
            c.DrawRect(v0, 0, Math.Max(2, v1 - v0), h, fill);
            using var edge = new SKPaint { Color = Paints.Ink.WithAlpha(200), Style = SKPaintStyle.Stroke, StrokeWidth = 1 };
            c.DrawRect(v0 + 0.5f, 0.5f, Math.Max(2, v1 - v0) - 1, h - 1, edge);
        };
    }

    /// <summary>The whole song: what stays while the view over it moves.</summary>
    private static Action<SKCanvas, float, float> Song(AHS.Server.ProjectSession p, double duration)
    {
        var plan = p.BarPlan();
        var lanes = p.Lanes.Select(l => (Colour: Paints.Mark(Paints.Of(l)), Hits: LaneHits.Of(p, l.Id))).ToList();
        return (c, w, h) =>
        {
            c.Clear(Paints.Sunken);
            using var fill = new SKPaint();
            for (int i = 0; i < plan.Count; i++)
            {
                float x0 = (float)(Math.Max(0, plan[i].Start) / duration * w), x1 = (float)(Math.Min(duration, plan[i].End) / duration * w);
                fill.Color = Paints.Section(i).WithAlpha(150);
                c.DrawRect(x0, 0, x1 - x0, h, fill);
            }
            // One thin row of ticks per lane, top to bottom in the lanes' order.
            if (lanes.Count > 0)
            {
                float row = Math.Max(1, (h - 4) / lanes.Count);
                for (int i = 0; i < lanes.Count; i++)
                {
                    fill.Color = lanes[i].Colour;
                    float y = 2 + i * row;
                    float last = float.NaN;
                    foreach (var hit in lanes[i].Hits)
                    {
                        float x = (float)Math.Floor(hit.OutputTime / duration * w);
                        if (hit.Silent || x == last) continue;          // hits close together are one tick
                        c.DrawRect(last = x, y, 1, Math.Max(1, row - 1), fill);
                    }
                }
            }
        };
    }

    private void MoveTo(double x)
    {
        if (Bounds.Width <= 0) return;
        double t = x / Bounds.Width * _view.Duration;
        _view.Follow = false;
        _view.Set(Math.Clamp(t - _view.Visible / 2, 0, Math.Max(0, _view.Duration - _view.Visible * 0.9)), _view.PxPerSec);
    }

    protected override void OnPointerPressed(Avalonia.Input.PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2) { _view.Fit(); e.Handled = true; return; }
        _dragging = true;
        e.Pointer.Capture(this);
        MoveTo(point.Position.X);
        e.Handled = true;
    }

    protected override void OnPointerMoved(Avalonia.Input.PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragging) MoveTo(e.GetPosition(this).X);
    }

    protected override void OnPointerReleased(Avalonia.Input.PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_dragging) return;
        _dragging = false;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(Avalonia.Input.PointerCaptureLostEventArgs e) { base.OnPointerCaptureLost(e); _dragging = false; }
}
