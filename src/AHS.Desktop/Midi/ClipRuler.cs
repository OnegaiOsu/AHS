using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using AHS.Desktop.Timeline;
using AHS.Server;
using SkiaSharp;

namespace AHS.Desktop.Midi;

/// <summary>
/// The piano roll's ruler: bar and beat numbers over the snaps' ticks, and under them the clip as a strip in
/// its track's colour, its loop in the highlight. Drag the strip's end to change the clip's length, the loop's
/// end to change the loop; click to put the start point there; drag sideways to scroll and up or down to zoom,
/// as on Live's; double-click shows the whole clip.
/// </summary>
public sealed class ClipRuler : SkiaControl
{
    public const double RulerHeight = 24;
    private const float Strip = 6;
    private readonly PianoRoll _roll;
    private readonly Studio _studio;
    private readonly Action<double> _seek;
    private readonly Action<string> _say;
    private (string Kind, Point Down, double From, double Span, double Anchor, bool Moved)? _drag;
    private static readonly Cursor Ends = new(StandardCursorType.SizeWestEast), Move = new(StandardCursorType.Hand);
    private readonly PlayheadLine _line;

    public ClipRuler(Studio studio, PianoRoll roll, Action<double> seek, Action<string> say)
    {
        (_studio, _roll, _seek, _say) = (studio, roll, seek, say);
        Height = RulerHeight;
        VisualChildren.Add(_line = new PlayheadLine(PianoRoll.KeysWidth, (w, h) =>
        {
            if (_roll.Edited is null || _studio.Project is null) return null;
            double start = _roll.Start, end = _roll.End, playhead = _roll.PlayheadTime, pps = (w - PianoRoll.KeysWidth) / (end - start);
            if (playhead < start || playhead > end) return null;
            return ((float)Math.Round(PianoRoll.KeysWidth + (float)((playhead - start) * pps)), _roll.Playing ? 1.5f : 1, h, _roll.Playing ? Paints.Playhead : Paints.Muted);
        }));
        roll.ViewMoved += () => { InvalidateVisual(); _line.InvalidateVisual(); };
        roll.PlayheadMoved += _line.InvalidateVisual;
    }

    /// <summary>The playhead moves over it.</summary>
    protected override bool Replays => true;

    private static float LoopLength(MidiClip c) => (float)(c.Loop > 0 ? Math.Min(c.Loop, c.Length) : c.Length);

    protected override Action<SKCanvas, float, float>? Paint()
    {
        if (_roll.Edited is not { } clip || _studio.Project is not { } p) return null;
        var grid = p.Grid;
        double start = _roll.Start, end = _roll.End;
        int division = _roll.Division;
        var colour = _roll.Colour;
        return (c, w, h) =>
        {
            const float keys = PianoRoll.KeysWidth;
            c.Clear(Paints.Surface);
            c.ClipRect(new SKRect(keys, 0, w, h));
            float room = w - keys;
            double pps = room / (end - start);
            float X(double t) => keys + (float)((t - start) * pps);
            using var dim = new SKPaint { Color = Paints.Muted, IsAntialias = true };
            using var beats = new SKPaint { Color = Paints.Faint, IsAntialias = true };
            using var fill = new SKPaint();
            float bottom = h - Strip;
            fill.Color = Paints.Sunken;
            c.DrawRect(keys, bottom, room, Strip, fill);
            c.Save();
            c.Translate(keys, bottom - 5);
            Paints.Grid(c, grid, start, pps, room, 5, division, 2);
            c.Restore();
            int bpb = grid.BeatsPerBar;
            double beatPx = room / (grid.BeatPosition(end) - grid.BeatPosition(start)), barPx = beatPx * bpb;
            int every = 1;
            while (barPx * every < 34) every *= 2;
            int first = Math.Max(0, (int)Math.Floor(grid.BeatPosition(start) / bpb)), last = (int)Math.Ceiling(grid.BeatPosition(end) / bpb);
            for (int bar = first - first % every; bar <= last; bar += every)
            {
                float x = (float)Math.Round(X(grid.TimeAt(bar * bpb)));
                fill.Color = Paints.Shine.WithAlpha(70);
                c.DrawRect(x, 3, 1, bottom - 3, fill);
                c.DrawText($"{bar + 1}", x + 4, 12, Paints.Small, dim);
                if (beatPx >= 46)
                    for (int b = 1; b < bpb; b++) c.DrawText($"{bar + 1}.{b + 1}", X(grid.TimeAt(bar * bpb + b)) + 3, 12, Paints.Small, beats);
            }
            // The clip, and what of it loops.
            float x0 = X(clip.Start), x1 = X(clip.Start + clip.Length), loop = X(clip.Start + LoopLength(clip));
            fill.Color = clip.Loop > 0 ? PianoRoll.Fill(colour, 0.15, false, true) : PianoRoll.Fill(colour, 0.7, false, true);
            c.DrawRect(x0, bottom + 1, x1 - x0, Strip - 2, fill);
            if (clip.Loop > 0) { fill.Color = Paints.Accent; c.DrawRect(x0, bottom + 1, loop - x0, Strip - 2, fill); }
            // Handles at the ends that can be dragged.
            fill.Color = Paints.Mark(colour);
            c.DrawRect(x1 - 2, bottom - 4, 2, Strip + 4, fill);
            if (clip.Loop > 0 && loop < x1 - 2) { fill.Color = Paints.Accent; c.DrawRect(loop - 2, bottom - 4, 2, Strip + 4, fill); }
        };
    }

    private string KindAt(Point at)
    {
        if (_roll.Edited is not { } c) return "view";
        double end = _roll.X(c.Start + c.Length), loop = _roll.X(c.Start + LoopLength(c));
        // A loop as long as the clip: dragging in shortens the loop, dragging out lengthens the clip.
        if (c.Loop > 0 && Math.Abs(end - loop) < 1 && Math.Abs(at.X - end) <= 6) return "either";
        if (c.Loop > 0 && Math.Abs(at.X - loop) <= 6 && Math.Abs(at.X - loop) <= Math.Abs(at.X - end)) return "loop";
        return Math.Abs(at.X - end) <= 6 ? "length" : "view";
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        e.Handled = _roll.Wheel(e, e.GetPosition(this).X, plainScrolls: true);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var at = e.GetPosition(this);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || at.X < PianoRoll.KeysWidth) return;
        e.Handled = true;
        if (e.ClickCount == 2) { _roll.Fit(); return; }
        e.Pointer.Capture(this);
        var (from, span) = _roll.Shown;
        _drag = (KindAt(at), at, from, span, from + (at.X - PianoRoll.KeysWidth) / Math.Max(0.01, _roll.BeatPixels), false);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var at = e.GetPosition(this);
        if (_drag is not { } d)
        {
            string over = KindAt(at);
            Cursor = over == "view" ? Move : Ends;
            _say(over switch { "length" => "Drag to change the clip's length", "loop" => "Drag to change the loop's length", "either" => "Drag left: shorter loop. Drag right: longer clip", _ => "" });
            return;
        }
        if (!d.Moved && Math.Abs(at.X - d.Down.X) < 4 && Math.Abs(at.Y - d.Down.Y) < 4) return;
        if (!d.Moved) _drag = d = d with { Moved = true, Kind = d.Kind != "either" ? d.Kind : at.X < d.Down.X ? "loop" : "length" };
        if (d.Kind == "view")
        {
            // The beat that was clicked stays under the pointer; down zooms in, as in Live.
            double span = Math.Max(1, d.Span * Math.Pow(1.01, d.Down.Y - at.Y));
            _roll.Show(d.Anchor - (at.X - PianoRoll.KeysWidth) / Math.Max(1, Bounds.Width - PianoRoll.KeysWidth) * span, span);
            return;
        }
        Resize(d.Kind, at.X, e.KeyModifiers.HasFlag(KeyModifiers.Alt), done: false);
    }

    private double _to;

    private void Resize(string kind, double x, bool free, bool done)
    {
        if (_roll.Edited is not { } c || _studio.Project is not { } p) return;
        if (!done) _to = Math.Max(0.05, _roll.Snap(_roll.T(x), free) - c.Start);
        double to = _to;
        _roll.ChangeClip(was => kind == "loop" ? was with { Loop = Math.Min(to, was.Length) } : was with { Length = to }, done);
        _say($"{(kind == "loop" ? "Loop" : "Length")} {PianoRollView.Bars(p.Grid, c.Start, to)}");
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_drag is not { } d) return;
        _drag = null;
        e.Pointer.Capture(null);
        if (!d.Moved) { if (d.Kind == "view") _seek(Math.Max(0, _roll.Snap(_roll.T(d.Down.X), e.KeyModifiers.HasFlag(KeyModifiers.Alt)))); _roll.ShowStart(); }
        else if (d.Kind != "view") Resize(d.Kind, 0, false, done: true);
    }

    /// <summary>The mouse was taken away in the middle of a drag (another window came up): the length is the one reached.</summary>
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_drag is not { } d) return;
        _drag = null;
        if (d.Moved && d.Kind != "view") Resize(d.Kind, 0, false, done: true);
    }

    protected override void OnPointerExited(PointerEventArgs e) { base.OnPointerExited(e); if (_drag is null) _say(""); }
}

/// <summary>
/// The whole clip in one strip above the ruler, as Live's clip overview: its notes, small, and a box around
/// what the roll shows. Click or drag to go there; double-click shows it all.
/// </summary>
public sealed class ClipOverview : SkiaControl
{
    public const double StripHeight = 18;
    private readonly PianoRoll _roll;
    private readonly Studio _studio;
    private double? _grab;
    private static readonly Cursor Whole = new(StandardCursorType.Hand);
    private readonly PlayheadLine _line;

    public ClipOverview(Studio studio, PianoRoll roll)
    {
        (_studio, _roll) = (studio, roll);
        Height = StripHeight;
        Cursor = Whole;
        VisualChildren.Add(_line = new PlayheadLine(PianoRoll.KeysWidth, (w, h) =>
        {
            double playhead = _roll.PlayheadTime;
            if (!_roll.Playing || Covers() is not { } all || playhead < all.Start || playhead > all.Start + all.Length) return null;
            return (X(playhead, all, w), 1, h - 1, Paints.Playhead);
        }));
        roll.ViewMoved += () => { InvalidateVisual(); _line.InvalidateVisual(); };
        roll.PlayheadMoved += _line.InvalidateVisual;
        ToolTip.SetTip(this, "Overview (double-click: whole clip)");
    }

    /// <summary>The song time and the length the strip covers: the clip, and what the roll shows beside it.</summary>
    private (double Start, double Length)? Covers() => _roll.Edited is { } c ? (c.Start, Math.Max(0.05, c.Length)) : null;

    private static float X(double t, (double Start, double Length) all, float w) => PianoRoll.KeysWidth + (float)Math.Clamp((t - all.Start) / all.Length, 0, 1) * (w - PianoRoll.KeysWidth);

    protected override Action<SKCanvas, float, float>? Paint()
    {
        if (_roll.Edited is not { } clip || Covers() is not { } all || _studio.Project is null) return null;
        double from = _roll.Start, to = _roll.End;
        var colour = _roll.Colour;
        // The notes stay while the view over them moves.
        var notes = Keep("notes", (clip, colour), () => Notes(clip, all, colour));
        return (c, w, h) =>
        {
            const float keys = PianoRoll.KeysWidth;
            notes(c);
            float v0 = X(from, all, w), v1 = Math.Max(v0 + 3, X(to, all, w));
            using var fill = new SKPaint { Color = Paints.Bg.WithAlpha(130) };
            c.DrawRect(keys, 0, v0 - keys, h - 1, fill);
            c.DrawRect(v1, 0, w - v1, h - 1, fill);
            using var edge = new SKPaint { Color = Paints.Ink.WithAlpha(170), Style = SKPaintStyle.Stroke, StrokeWidth = 1 };
            c.DrawRect(v0 + 0.5f, 0.5f, v1 - v0 - 1, h - 2, edge);
        };
    }

    private static Action<SKCanvas, float, float> Notes(MidiClip clip, (double Start, double Length) all, SKColor colour)
    {
        return (c, w, h) =>
        {
            const float keys = PianoRoll.KeysWidth;
            c.Clear(Paints.Surface);
            float room = w - keys;
            using var fill = new SKPaint { Color = Paints.Sunken };
            c.DrawRect(keys, 0, room, h - 1, fill);
            float X(double t) => ClipOverview.X(t, all, w);
            var played = MidiStore.Played(clip).ToList();
            if (played.Count > 0)
            {
                int low = played.Min(n => n.Note.Pitch), high = played.Max(n => n.Note.Pitch);
                float row = (h - 5) / Math.Max(6, high - low + 1), top = 2 + (h - 5 - row * (high - low + 1)) / 2;
                foreach (var (n, pass) in played)
                {
                    fill.Color = Paints.Mark(colour).WithAlpha((byte)((pass > 0 ? 90 : 215) * (0.5 + 0.5 * n.Velocity)));
                    float x = X(n.Time);
                    c.DrawRect(x, top + (high - n.Pitch) * row, Math.Max(1, X(n.Time + n.Length) - x), Math.Max(1.2f, row), fill);
                }
            }
        };
    }

    private double TimeAt(double x) => Covers() is { } a ? a.Start + (x - PianoRoll.KeysWidth) / Math.Max(1, Bounds.Width - PianoRoll.KeysWidth) * a.Length : 0;

    private void Go(double x)
    {
        if (_studio.Project is not { } p || _grab is not { } grab) return;
        _roll.Show(p.Grid.BeatPosition(TimeAt(x)) - grab, _roll.Shown.Span);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        // Zooms around the middle of what shows: the pointer is over another scale here.
        e.Handled = _roll.Wheel(e, PianoRoll.KeysWidth + (Bounds.Width - PianoRoll.KeysWidth) / 2, plainScrolls: true);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        double x = e.GetPosition(this).X;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || x < PianoRoll.KeysWidth || _studio.Project is not { } p) return;
        e.Handled = true;
        if (e.ClickCount == 2) { _roll.Fit(); return; }
        e.Pointer.Capture(this);
        // Inside the box: it is dragged from where it was taken; outside: its middle comes here.
        var (from, span) = _roll.Shown;
        double at = p.Grid.BeatPosition(TimeAt(x)) - from;
        _grab = at >= 0 && at <= span ? at : span / 2;
        Go(x);
    }

    protected override void OnPointerMoved(PointerEventArgs e) { base.OnPointerMoved(e); if (_grab is not null) Go(e.GetPosition(this).X); }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_grab is null) return;
        _grab = null;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) { base.OnPointerCaptureLost(e); _grab = null; }
}

/// <summary>
/// The playhead's line over a part of the piano roll, a layer of its own: as it moves, only the strip it leaves and the one it gets to
/// are drawn again.
/// </summary>
internal sealed class PlayheadLine : SkiaControl
{
    private readonly float _left;
    private readonly Func<float, float, (float X, float Width, float Height, SKColor Colour)?> _at;
    private Rect? _place;

    /// <param name="left">Nothing is drawn left of this (the keyboard's place).</param>
    /// <param name="at">Where the line is now in a control of this width and height, or null for none.</param>
    public PlayheadLine(float left, Func<float, float, (float X, float Width, float Height, SKColor Colour)?> at)
    {
        (_left, _at) = (left, at);
        IsHitTestVisible = false;
    }

    protected override Rect? DrawnIn => _place;

    protected override Action<SKCanvas, float, float>? Paint()
    {
        if (_at((float)Bounds.Width, (float)Bounds.Height) is not { } line) return null;
        _place = Strip(line.X, line.Width, line.Height);
        return (c, w, h) =>
        {
            c.ClipRect(new SKRect(_left, 0, w, h));
            using var paint = new SKPaint { Color = line.Colour };
            c.DrawRect(line.X, 0, line.Width, line.Height, paint);
        };
    }

    /// <summary>The place of an upright line, with a pixel to spare on both sides.</summary>
    internal static Rect Strip(double x, double width, double height) => new(Math.Floor(x) - 1, 0, Math.Ceiling(width) + 3, Math.Ceiling(height));
}
