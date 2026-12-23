using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using HSAssist.Desktop.Timeline;
using SkiaSharp;

namespace HSAssist.Desktop.Midi;

/// <summary>
/// The piano roll's velocity lane (as Live's, under the notes): a stem per note in view, as tall as its
/// velocity. Drag a stem's head to change it (a selected note's takes the selection along by as much); drag
/// across empty space to draw velocities over the notes there. Its top edge changes its height.
/// </summary>
public sealed class VelocityLane : SkiaControl
{
    public const double Least = 34, Most = 220;
    private static double _height = 72;
    private static bool _picked;
    private readonly PianoRoll _roll;
    private int _dragging = -1, _over = -1;
    private (double X, double V)? _drawing;
    private double? _resizing;
    private bool _drew, _moved;
    private double _at;
    private readonly Action<string> _say;
    private static readonly Cursor UpDown = new(StandardCursorType.SizeNorthSouth), Pencil = new(StandardCursorType.Cross);

    public VelocityLane(PianoRoll roll, Action<string> say)
    {
        (_roll, _say) = (roll, say);
        Height = _height;
        roll.ViewMoved += InvalidateVisual;
    }

    /// <summary>As tall as it was made, within the room there is for it.</summary>
    public void FitTo(double room) => Height = Math.Clamp(_height, Least, Math.Max(Least, room * (_picked ? 0.5 : 0.2)));

    private const float Top = 7, Bottom = 3;

    protected override Action<SKCanvas, float, float>? Paint()
    {
        var stems = _roll.Stems();
        var colour = _roll.Colour;
        int lit = _dragging >= 0 ? _dragging : _over;
        double start = _roll.Start, end = _roll.End, beatPx = _roll.BeatPixels;
        return (c, w, h) =>
        {
            const float keys = PianoRoll.KeysWidth;
            c.Clear(Paints.Sunken);
            using var fill = new SKPaint { IsAntialias = false };
            float full = h - Top - Bottom;
            // The scale: full, half and none.
            foreach (var (v, alpha) in new[] { (1f, 26), (0.5f, 16), (0f, 26) })
            {
                fill.Color = SKColors.White.WithAlpha((byte)alpha);
                c.DrawRect(keys, (float)Math.Round(Top + full * (1 - v)), w - keys, 1, fill);
            }
            using var smooth = new SKPaint { IsAntialias = true };
            foreach (var s in stems.OrderBy(s => s.Selected).ThenBy(s => s.Index == lit))
            {
                float y = Top + (float)(full * (1 - s.Velocity)), x = (float)Math.Round(s.X);
                var tint = PianoRoll.Fill(colour, 0.75, s.Selected, s.Plays);
                fill.Color = tint.WithAlpha(150);
                c.DrawRect(x, y, 1.5f, h - Bottom - y, fill);
                smooth.Color = s.Index == lit ? SKColors.White : PianoRoll.Fill(colour, 1, s.Selected, s.Plays);
                c.DrawCircle(x + 0.75f, y, s.Index == lit ? 3.6f : 2.8f, smooth);
            }
            using var label = new SKPaint { Color = Paints.Muted, IsAntialias = true };
            fill.Color = Paints.Surface;
            c.DrawRect(0, 0, keys, h, fill);
            c.DrawText("Vel", 6, h / 2 + 4, Paints.Small, label);
            using var faint = new SKPaint { Color = Paints.Faint, IsAntialias = true };
            if (h >= 44)
            {
                c.DrawText("127", keys - 5 - Paints.Small.MeasureText("127"), Top + 6, Paints.Small, faint);
                c.DrawText("1", keys - 5 - Paints.Small.MeasureText("1"), h - Bottom, Paints.Small, faint);
            }
            // The value beside the stem in hand.
            if (stems.FirstOrDefault(s => s.Index == lit) is { Velocity: > 0 } hot)
            {
                string value = $"{Math.Round(hot.Velocity * 127)}";
                float width = Paints.Small.MeasureText(value), x = hot.X + 8, y = Math.Clamp(Top + (float)(full * (1 - hot.Velocity)), 8, h - 9);
                if (x + width + 6 > w) x = hot.X - width - 12;
                fill.Color = Paints.Sk(Look.Field, 235);
                c.DrawRect(x - 3, y - 8, width + 6, 15, fill);
                using var ink = new SKPaint { Color = Paints.Ink, IsAntialias = true };
                c.DrawText(value, x, y + 3.5f, Paints.Small, ink);
            }
        };
    }

    private double VelocityAt(double y) => Math.Clamp(1 - (y - Top) / Math.Max(1, Bounds.Height - Top - Bottom), 1 / 127.0, 1);

    /// <summary>The stem under the pointer: near enough sideways, and of a chord's the one whose head is nearest.</summary>
    private int StemAt(Point at)
    {
        double Head(double v) => Top + (Bounds.Height - Top - Bottom) * (1 - v);
        var near = _roll.Stems().Where(s => Math.Abs(s.X - at.X) <= 5 && at.Y >= Head(s.Velocity) - 7).ToList();
        return near.Count == 0 ? -1 : near.OrderBy(s => Math.Abs(s.X - at.X) + Math.Abs(Head(s.Velocity) - at.Y) * 0.5).ThenByDescending(s => s.Selected).First().Index;
    }

    private bool OnEdge(Point at) => at.Y <= 4;

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        e.Handled = _roll.Wheel(e, e.GetPosition(this).X);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var at = e.GetPosition(this);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        e.Pointer.Capture(this);
        if (OnEdge(at)) { _resizing = Bounds.Height + at.Y; return; }
        if (at.X < PianoRoll.KeysWidth) return;
        (_at, _moved) = (at.Y, false);
        _dragging = StemAt(at);
        if (_dragging < 0) { _drawing = (at.X, VelocityAt(at.Y)); _drew = false; }
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var at = e.GetPosition(this);
        if (_resizing is { } sum)
        {
            // The bottom stays where it is: the pointer's place is measured from there.
            (_height, _picked) = (Math.Clamp(Bounds.Height - at.Y, Least, Most), true);
            Height = _height;
            _resizing = sum;
            return;
        }
        if (_dragging >= 0)
        {
            if (!_moved && Math.Abs(at.Y - _at) < 2) return;
            _moved = true;
            _roll.DragVelocity(_dragging, VelocityAt(at.Y), done: false);
            Say(_dragging);
            return;
        }
        if (_drawing is { } was)
        {
            var now = (at.X, VelocityAt(at.Y));
            _roll.DrawVelocities(was, now, first: !_drew, done: false);
            (_drew, _drawing) = (true, now);
            return;
        }
        int over = at.X < PianoRoll.KeysWidth || OnEdge(at) ? -1 : StemAt(at);
        if (over != _over) { _over = over; InvalidateVisual(); }
        Cursor = OnEdge(at) || over >= 0 ? UpDown : at.X < PianoRoll.KeysWidth ? Cursor.Default : Pencil;
        Say(over);
    }

    private void Say(int index) => _say(index >= 0 && _roll.Edited is { } c && index < c.Notes.Count
        ? $"{PianoRoll.NameOf(c.Notes[index].Pitch)}   velocity {Math.Round(c.Notes[index].Velocity * 127)}" : "");

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        e.Pointer.Capture(null);
        Finish(e.GetPosition(this));
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) { base.OnPointerCaptureLost(e); Finish(null); }

    private void Finish(Point? at)
    {
        int dragging = _dragging;
        var drawing = _drawing;
        bool moved = _moved, drew = _drew;
        (_dragging, _drawing, _resizing, _moved, _drew) = (-1, null, null, false, false);
        if (dragging >= 0 && moved && _roll.Edited is { } c && dragging < c.Notes.Count)
            _roll.DragVelocity(dragging, at is { } p ? VelocityAt(p.Y) : c.Notes[dragging].Velocity, done: true);
        else if (drawing is { } d) _roll.DrawVelocities(d, d, first: !drew, done: true);      // a click alone sets the notes at that place
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_dragging >= 0 || _drawing is not null) return;
        _over = -1;
        _say("");
        InvalidateVisual();
    }
}
