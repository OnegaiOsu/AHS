using Avalonia.Media;
using AHS.Core.Beats;
using AHS.Core.Drums;
using AHS.Core.Refinement;
using SkiaSharp;

namespace AHS.Desktop.Timeline;

/// <summary>Skia colours of the design tokens and lane types, and the grid drawing every track shares.</summary>
public static class Paints
{
    public static SKColor Sk(Color c, byte alpha = 255) => new(c.R, c.G, c.B, alpha);
    public static readonly SKColor Bg = Sk(Look.Bg), Surface = Sk(Look.Surface), Raised = Sk(Look.SurfaceRaised), Sunken = Sk(Look.Sunken),
        Line = Sk(Look.Line), LineStrong = Sk(Look.LineStrong), Ink = Sk(Look.Ink), Muted = Sk(Look.InkMuted), Faint = Sk(Look.InkFaint), Accent = Sk(Look.Accent),
        Flag = Sk(Look.Flag), Record = Sk(Look.Record), Original = Sk(Look.Original), Midi = Sk(Look.MidiDefault), OnLane = Sk(Look.OnLane), Playhead = Sk(Look.Playhead);
    /// <summary><inheritdoc cref="Palette.Mark"/></summary>
    public static SKColor Mark(SKColor track) => Sk(Look.Mark(Color.FromRgb(track.Red, track.Green, track.Blue)), track.Alpha);
    /// <summary>Text on a fill of this colour (<see cref="Look.TextOn"/>).</summary>
    public static SKColor TextOn(SKColor fill) => Sk(Look.TextOn(Color.FromRgb(fill.Red, fill.Green, fill.Blue)));
    /// <summary>What lifts something off its ground (<see cref="Look.Shine"/>).</summary>
    public static readonly SKColor Shine = Sk(Look.Shine), Black = Sk(Look.Black);
    /// <summary>Section tint <paramref name="index"/> (the design system's group colours, A to F in turn).</summary>
    public static SKColor Section(int index) => Sk(Look.Group(index));

    public static SKColor Lane(string type) => Sk(Look.LaneDefaults.TryGetValue(type, out var c) ? c : Look.LaneDefaults["perc"]);
    /// <summary>A lane's colour: its own (picked from the palette), else its type's.</summary>
    public static SKColor Of(AHS.Core.Refinement.InstrumentEntry lane) => lane.Colour is { } own && SKColor.TryParse(Look.Shown(own), out var c) ? c : Lane(lane.Type);

    public static readonly SKFont Small = Font(TextSize.Small), Text = Font(TextSize.Text);
    private static SKFont Font(double size) => new(SKTypeface.FromFamilyName("Segoe UI"), (float)size);

    /// <summary>A grid line's colour by the part of a beat it falls on (2: a half, 3: a third...), as osu!'s editor colours its snaps.</summary>
    public static SKColor Snap(int part) => part switch
    {
        1 => Sk(Look.SnapBeat, 56),
        2 => Sk(Look.SnapHalf, 76),
        3 => Sk(Look.SnapThird, 105),
        4 => Sk(Look.SnapQuarter, 66),
        6 => Sk(Look.SnapSixth, 62),
        8 => Sk(Look.SnapEighth, 48),
        12 => Sk(Look.SnapTwelfth, 70),
        16 => Sk(Look.SnapSixteenth, 84),
        _ => Sk(Look.SnapBeat, 24),
    };

    /// <summary>
    /// Bar lines, beat lines and the grid's cells over the given height, each line in osu!'s colour for its
    /// snap (<see cref="Snap"/>). Lines closer than a few pixels fade out, the finest first, so a wide view
    /// shows bars and beats instead of a grey wash. <paramref name="strength"/>: 1 behind notes and hits, more for the ruler's ticks.
    /// </summary>
    public static void Grid(SKCanvas canvas, BeatGrid grid, double start, double pxPerSec, float width, float height, int division, float strength = 1)
    {
        var beats = grid.BeatTimes;
        if (beats.Count < 2) return;
        double end = start + width / pxPerSec;
        int bpb = grid.BeatsPerBar;
        double beatPx = (beats[^1] - beats[0]) / (beats.Count - 1) * pxPerSec;
        // How much of a kind of line shows when its lines are this far apart: none under 5 px, all of it from 16.
        static float Shown(double apart) => (float)Math.Clamp((apart - 3) / 13, 0, 1) * (apart >= 5 ? 1 : 0);
        SKColor Of(SKColor c, float shown) => c.WithAlpha((byte)Math.Clamp(c.Alpha * shown * strength, 0, 255));
        int barStep = beatPx * bpb >= 8 ? 1 : beatPx * bpb * 4 >= 8 ? 4 : 16;
        using var paint = new SKPaint();
        void Line(double time, SKColor colour)
        {
            float x = (float)Math.Round((time - start) * pxPerSec);
            if (x < 0 || x > width) return;
            paint.Color = colour;
            canvas.DrawRect(x, 0, 1, height, paint);
        }
        var bar = Of(Snap(1).WithAlpha(100), 1);
        var barFaint = Of(Snap(1).WithAlpha(100), 0.4f + 0.6f * Shown(beatPx * bpb * 0.6));
        var beat = Of(Snap(1), Shown(beatPx));
        // Each cell of a beat: its colour, or none while its kind of line is too dense.
        var cells = new SKColor[Math.Max(1, division)];
        for (int c = 1; c < division; c++)
        {
            int part = division / Gcd(c, division);
            cells[c] = Of(Snap(part), Shown(beatPx / part));
        }
        int firstBeat = Math.Max(0, (int)Math.Floor(grid.BeatPosition(Math.Max(0, start))) - 1);
        int lastBeat = (int)Math.Ceiling(grid.BeatPosition(end)) + 1;
        for (int b = firstBeat; b <= lastBeat; b++)
        {
            if (b % bpb == 0)
            {
                int n = b / bpb;
                if (n % barStep == 0) Line(grid.TimeAt(b), n % (barStep * 4) == 0 ? bar : barFaint);
            }
            else if (beat.Alpha > 0) Line(grid.TimeAt(b), beat);
            for (int c = 1; c < cells.Length; c++)
                if (cells[c].Alpha > 0) Line(grid.TimeAt(b + (double)c / division), cells[c]);
        }
    }

    /// <summary>The time selection over a track, from one x to another.</summary>
    public static void Selection(SKCanvas canvas, float x0, float x1, float height)
    {
        using var fill = new SKPaint { Color = Accent.WithAlpha(36) };
        using var edge = new SKPaint { Color = Accent };
        canvas.DrawRect(x0, 0, x1 - x0, height, fill);
        canvas.DrawRect((float)Math.Round(x0), 0, 2, height, edge);
        canvas.DrawRect((float)Math.Round(x1) - 2, 0, 2, height, edge);
    }

    private static int Gcd(int a, int b) => b == 0 ? a : Gcd(b, a % b);
}

/// <summary>
/// One lane's track: a clip box per section in the lane's colour, the grid, and its hits, all
/// as tall. The drawing is recorded once per view and project state and replayed when only the
/// playhead or the selection changed. Clicking a hit selects it (Shift: the selection up to it), clicking
/// empty space puts the start point there; dragging a hit moves it (Ctrl: copies it), dragging empty space
/// selects time (across lanes too), dragging inside the selection moves what it holds (Ctrl: copies).
/// In Draw mode (B) clicking empty space adds a hit (on the grid), clicking a hit (or right-clicking it)
/// removes it, and dragging empty space places a hit on every grid cell.
/// </summary>
public sealed class LaneTrack : SkiaControl
{
    private readonly Studio _studio;
    private readonly TimelineView _view;
    private readonly Editing _editing;
    private readonly Func<Avalonia.Input.PointerEventArgs, string?> _laneUnder;
    private readonly Action<double> _setStart;
    private readonly Func<IReadOnlySet<string>> _silent;
    private Gesture? _gesture;

    private sealed class Gesture
    {
        public required string Kind;          // "hit", "selection", "select", "draw"
        public readonly SortedSet<double> Drawn = [];
        public required double DownX, DownTime;
        /// <summary>Draw mode when the button went down: B pressed during the click does not change what it does.</summary>
        public required bool Draw;
        public DrumHit? Hit;
        public bool Moved;
    }

    /// <param name="silent">The tracks that are left silent now.</param>
    public LaneTrack(Studio studio, TimelineView view, Editing editing, InstrumentEntry lane, Func<Avalonia.Input.PointerEventArgs, string?> laneUnder, Action<double> setStart, Func<IReadOnlySet<string>> silent)
    {
        _silent = silent;
        _studio = studio;
        _view = view;
        _editing = editing;
        _laneUnder = laneUnder;
        _setStart = setStart;
        Lane = lane;
        ShowPointer();
        AttachedToVisualTree += (_, _) => { editing.Changed += ShowPointer; ShowPointer(); };
        DetachedFromVisualTree += (_, _) => editing.Changed -= ShowPointer;
    }

    private static readonly Avalonia.Input.Cursor Hand = new(Avalonia.Input.StandardCursorType.Hand);

    /// <summary>A pencil while Draw mode is on.</summary>
    private void ShowPointer() => Cursor = _editing.DrawMode ? Icons.Pencil : Hand;

    public InstrumentEntry Lane { get; }

    /// <summary>A hit's box: a grid cell wide (between 4 and 14 px).</summary>
    public static float HitWidth(int division, double pps, double beatSeconds) =>
        (float)Math.Clamp(beatSeconds / Math.Max(1, division) * pps * 0.8, 4, 14);

    private static double BeatSeconds(BeatGrid g) => g.BeatTimes.Count > 1 ? (g.BeatTimes[^1] - g.BeatTimes[0]) / (g.BeatTimes.Count - 1) : 0.5;

    private DrumHit[] Hits() => _studio.Project is { } p ? LaneHits.Of(p, Lane.Id) : [];

    protected override Action<SKCanvas, float, float>? Paint()
    {
        if (_studio.Project is not { } p) return null;
        var hits = Hits();
        var grid = p.Grid;
        double start = _view.Start, pps = _view.PxPerSec;
        int division = _editing.Division(grid);
        var colour = Paints.Of(Lane);
        float width = HitWidth(division, pps, BeatSeconds(grid));
        bool muted = _silent().Contains(Lane.Id);
        // What changes without a new picture: the selection, a dragged selection or hit.
        var selection = _editing.Covers(Lane.Id) ? _editing.Selection : null;
        var dragging = _editing.Dragging;
        var check = _editing.HitsToCheck.Where(c => string.Equals(c.Lane, Lane.Id, StringComparison.OrdinalIgnoreCase)).Select(c => c.Time).ToArray();
        var drawing = _editing.Drawing is { } dw && string.Equals(dw.Lane, Lane.Id, StringComparison.OrdinalIgnoreCase) ? dw.Times : null;
        var moving = _editing.MovingHit is { } m && string.Equals(m.Lane, Lane.Id, StringComparison.OrdinalIgnoreCase) ? m : ((string, double, double)?)null;
        var taken = _editing.Take.TryGetValue(Lane.Id, out var tk) ? tk.ToArray() : null;
        bool recording = _editing.Recording && _editing.Armed.Contains(Lane.Id);
        // The stem this lane is heard in, drawn faintly behind its hits (null while hidden or still loading).
        var wave = _editing.Overlay?.For(Lane.Id);
        // The sections are the project's as it is at this version.
        var lane = Keep("lane", (p, _studio.Version, hits, grid, (start, pps, division), colour, wave), () =>
        {
            var plan = p.BarPlan();
            return (c, w, h) => Draw(c, w, h, hits, plan, grid, start, pps, division, colour, width, wave);
        });
        return (canvas, w, h) =>
        {
            if (muted)
            {
                // A silenced lane (muted, or not soloed while others are) is drawn faded.
                using var layer = new SKPaint { Color = Paints.Shine.WithAlpha(110) };
                canvas.SaveLayer(layer);
                lane(canvas);
                canvas.Restore();
            }
            else lane(canvas);
            if (selection is { } s)
            {
                double offset = dragging?.Offset ?? 0;
                float x0 = (float)((s.Start + offset - start) * pps), x1 = (float)((s.End + offset - start) * pps);
                Paints.Selection(canvas, x0, x1, h);
                if (dragging is { } d)
                {
                    using var preview = new SKPaint { Color = colour.WithAlpha(140) };
                    foreach (var hit in hits)
                        if (s.Contains(hit.OutputTime + 0.0005) && (hit.OutputTime + d.Offset - start) * pps is var x && x > -width - 1 && x < w + 1)
                            canvas.DrawRect((float)((hit.OutputTime + d.Offset - start) * pps), 4, width, h - 8, preview);
                }
            }
            if (check.Length > 0)
            {
                using var fill = new SKPaint { Color = Paints.Accent.WithAlpha(70) };
                using var edge = new SKPaint { Color = Paints.Accent, Style = SKPaintStyle.Stroke, StrokeWidth = 2 };
                foreach (double t in check)
                {
                    var box = new SKRect((float)((t - start) * pps) - 2, 2, (float)((t - start) * pps) + Math.Max(4, width) + 2, h - 2);
                    canvas.DrawRect(box, fill);
                    canvas.DrawRect(box, edge);
                }
            }
            if (drawing is { } dr)
            {
                using var preview = new SKPaint { Color = colour.WithAlpha(150) };
                foreach (double t in dr) canvas.DrawRect((float)((t - start) * pps), 4, width, h - 8, preview);
            }
            if (recording)
            {
                // Recording into this lane: a red wash and a red edge, as Live's armed, recording track.
                using var red = new SKPaint { Color = Paints.Record.WithAlpha(46) };
                using var edgeRed = new SKPaint { Color = Paints.Record };
                canvas.DrawRect(0, 0, w, h, red);
                canvas.DrawRect(0, 0, w, 2, edgeRed);
                canvas.DrawRect(0, h - 2, w, 2, edgeRed);
            }
            if (taken is { Length: > 0 })
            {
                // Taps of the take being recorded (added when the pass ends): outlined in the recording red.
                using var tap = new SKPaint { Color = Paints.Record, Style = SKPaintStyle.Stroke, StrokeWidth = 2 };
                foreach (double t in taken) canvas.DrawRect((float)((t - start) * pps) + 1, 5, Math.Max(2, width - 2), h - 10, tap);
            }
            if (moving is { } mv)
            {
                using var preview = new SKPaint { Color = colour.WithAlpha(150) };
                canvas.DrawRect((float)((mv.Item3 - start) * pps), 4, width, h - 8, preview);
            }
        };
    }

    private static void Draw(SKCanvas c, float w, float h, DrumHit[] hits, List<SectionPlan> plan, BeatGrid grid,
                             double start, double pps, int division, SKColor colour, float width, Waveform? wave)
    {
        c.Clear(Paints.Sunken);
        if (wave is not null)
        {
            // The stem's waveform, faint, in the lane's colour: under the grid, the clip's tint and the hits.
            c.Save();
            c.Translate(0, 1);
            wave.Draw(c, start, pps, w, h - 2, Paints.Mark(colour).WithAlpha(72));
            c.Restore();
        }
        using var box = new SKPaint { Color = colour.WithAlpha(22) };
        using var edge = new SKPaint { Color = Paints.LineStrong, Style = SKPaintStyle.Stroke, StrokeWidth = 1 };
        Paints.Grid(c, grid, start, pps, w, h, division);
        // One clip over the whole song (not split at the sections, which show on the ruler).
        if (plan.Count > 0)
        {
            float x0 = (float)((Math.Max(0, plan[0].Start) - start) * pps), x1 = (float)((plan[^1].End - start) * pps);
            if (x1 >= 0 && x0 <= w)
            {
                x0 = Math.Max(x0, -2); x1 = Math.Min(x1, w + 2);
                c.DrawRect(x0 + 1, 1, x1 - x0 - 2, h - 2, box);
                c.DrawRect(x0 + 0.5f, 0.5f, x1 - x0 - 1, h - 1, edge);
            }
        }
        // A hit is a front edge with a body in the lane's colour. Where the next one touches it, the body ends
        // there and fades towards it, so a dense run reads as edges and not as one block.
        using var fill = new SKPaint { Color = colour, IsAntialias = false };
        using var fade = new SKPaint { IsAntialias = false };
        using var gradient = SKShader.CreateLinearGradient(new(0, 0), new(width, 0), [colour.WithAlpha(150), colour.WithAlpha(40)], SKShaderTileMode.Clamp);
        fade.Shader = gradient;
        using var front = new SKPaint { Color = Front(colour), IsAntialias = false };
        float full = Math.Max(4, h - 8);
        var shown = hits.Select(hit => (X: (float)((hit.OutputTime - start) * pps), hit.Silent)).Where(s => s.X >= -width && s.X <= w + width + 2).OrderBy(s => s.X).ToArray();
        for (int i = 0; i < shown.Length; i++)
        {
            var (x, silent) = shown[i];
            float room = i + 1 < shown.Length ? shown[i + 1].X - x : float.MaxValue;
            if (silent)
            {
                fill.Color = colour.WithAlpha(70);
                c.DrawRect(x, 4, Math.Min(width, room), full, fill);
                continue;
            }
            if (room <= width + 1)
            {
                c.Save();
                c.Translate(x, 0);
                c.DrawRect(0, 4, Math.Min(width, room), full, fade);
                c.Restore();
            }
            else
            {
                fill.Color = colour;
                c.DrawRect(x, 4, width, full, fill);
            }
            c.DrawRect(x, 4, room < 4 ? 1 : 2, full, front);
        }
    }

    /// <summary>A hit's front edge: the lane's colour, most of the way to white; on a light theme as a mark, which stands out more there.</summary>
    private static SKColor Front(SKColor c) => Look.Theme.Light ? Paints.Mark(c) : new((byte)(c.Red + (255 - c.Red) * 0.6), (byte)(c.Green + (255 - c.Green) * 0.6), (byte)(c.Blue + (255 - c.Blue) * 0.6));

    // ---- Editing -----------------------------------------------------------------------------


    private DrumHit? HitAt(double x)
    {
        if (_studio.Project is not { } p) return null;
        float width = HitWidth(_editing.Division(p.Grid), _view.PxPerSec, BeatSeconds(p.Grid));
        double t = _view.Time(x);
        return Hits().Where(h => !h.Silent && (t - h.OutputTime) * _view.PxPerSec is >= -3 and var dx && dx <= width + 3)
                     .OrderBy(h => Math.Abs(h.OutputTime - t)).FirstOrDefault();
    }

    protected override void OnPointerPressed(Avalonia.Input.PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetCurrentPoint(this);
        double x = point.Position.X, t = _view.Time(x);
        _editing.SelectedLane = Lane.Id;
        if (point.Properties.IsRightButtonPressed)
        {
            Click(HitAt(x), t, _editing.DrawMode, right: true);
            e.Handled = true;
            return;
        }
        if (!point.Properties.IsLeftButtonPressed) return;
        e.Pointer.Capture(this);
        e.Handled = true;
        bool draw = _editing.DrawMode;
        if (HitAt(x) is { } near) { _gesture = new Gesture { Kind = "hit", DownX = x, DownTime = t, Draw = draw, Hit = near }; return; }
        if (_editing.Covers(Lane.Id) && _editing.Selection is { } s && s.Contains(t)) { _gesture = new Gesture { Kind = "selection", DownX = x, DownTime = t, Draw = draw }; return; }
        _gesture = new Gesture { Kind = draw ? "draw" : "select", DownX = x, DownTime = t, Draw = draw };
    }

    /// <summary>A click (no drag) on a hit, or on the empty lane at a time: see <see cref="AHS.Server.LaneClicks"/>.</summary>
    internal void Click(DrumHit? hit, double time, bool draw, bool right = false, bool shift = false)
    {
        switch (AHS.Server.LaneClicks.Of(draw, right, hit is not null))
        {
            case AHS.Server.LaneClick.Add:
                // A selection elsewhere is dropped; a click inside it keeps it.
                if (!(_editing.Covers(Lane.Id) && _editing.Selection is { } s && s.Contains(time))) _editing.Select(null, null);
                Say(_editing.AddHit(Lane.Id, time));
                break;
            case AHS.Server.LaneClick.Remove:
                Say(_editing.RemoveHit(Lane.Id, hit!.Time));
                break;
            case AHS.Server.LaneClick.Select:
                _editing.SelectHit(Lane.Id, hit!.OutputTime, extend: shift);
                break;
            case AHS.Server.LaneClick.SetStart:
                _editing.Select(null, null);
                _setStart(time);
                break;
        }
        if (AHS.Server.LaneClicks.Hints(draw, right, hit is not null)) Say(_editing.DrawHint.Next());
    }

    protected override void OnPointerMoved(Avalonia.Input.PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_gesture is not { } g) return;
        double x = e.GetPosition(this).X;
        if (!g.Moved && Math.Abs(x - g.DownX) < 4) return;
        g.Moved = true;
        double t = _view.Time(x);
        bool ctrl = e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Control);
        switch (g.Kind)
        {
            case "draw":
            {
                // Every grid cell the pointer crosses gets a hit (shown faintly until release); one that has its hit keeps it.
                double cell = CellSeconds();
                double[] there = [.. Hits().Where(h => !h.Silent).Select(h => h.OutputTime)];
                int crossed = 0;
                double a = Math.Min(g.DownTime, t), b = Math.Max(g.DownTime, t);
                g.Drawn.Clear();
                for (double c = _editing.SnapTime(a); c <= b + 1e-6; c = _editing.SnapTime(c + Math.Max(0.01, cell)))
                {
                    if (AHS.Server.LaneClicks.IsFree(c, cell, there)) g.Drawn.Add(c);
                    if (++crossed > 2000) break;
                }
                _editing.Drawing = (Lane.Id, [.. g.Drawn]);
                break;
            }
            case "hit":
                _editing.MovingHit = (Lane.Id, g.Hit!.Time, _editing.SnapTime(g.Hit.OutputTime + (x - g.DownX) / _view.PxPerSec));
                break;
            case "selection" when _editing.Selection is { } s:
                _editing.Dragging = (_editing.SnapTime(s.Start + t - g.DownTime) - s.Start, ctrl);
                break;
            case "select":
            {
                double a = _editing.SnapTime(g.DownTime), b = _editing.SnapTime(Math.Clamp(t, 0, _view.Duration));
                // Down to the row under the pointer.
                _editing.Select(new Span(Math.Min(a, b), Math.Max(a, b)), _editing.LanesOver([Lane.Id, _laneUnder(e) ?? Lane.Id]));
                break;
            }
        }
        Invalidate();
    }

    protected override void OnPointerReleased(Avalonia.Input.PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_gesture is not { } g) return;
        _gesture = null;
        e.Pointer.Capture(null);
        bool ctrl = e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Control);
        switch (g.Kind)
        {
            case "draw" when g.Moved:
                _editing.Drawing = null;
                if (g.Drawn.Count > 0) Say(_editing.AddHits(Lane.Id, [.. g.Drawn]));
                break;
            case "hit" when !g.Moved:
                Click(g.Hit, g.DownTime, g.Draw, shift: e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Shift));
                break;
            case "hit":
                var to = _editing.MovingHit?.To ?? g.Hit!.OutputTime;
                _editing.MovingHit = null;
                if (Math.Abs(to - g.Hit!.OutputTime) > 0.002) Say(_editing.MoveHit(Lane.Id, g.Hit.Time, to, ctrl));
                break;
            case "selection" when g.Moved:
                double offset = _editing.Dragging?.Offset ?? 0;
                _editing.Dragging = null;
                Say(_editing.Drop(offset, ctrl));
                break;
            case "select" when g.Moved:
                break;
            default:
                Click(null, g.DownTime, g.Draw);
                break;
        }
        Invalidate();
    }

    /// <summary>The mouse was taken away in the middle of a drag (another window came up): the hits stay as they were.</summary>
    protected override void OnPointerCaptureLost(Avalonia.Input.PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_gesture is null) return;
        _gesture = null;
        (_editing.Drawing, _editing.MovingHit, _editing.Dragging) = (null, null, null);
        Invalidate();
    }

    private void Invalidate() => InvalidateVisual();

    /// <summary>One grid cell at the start point, in seconds.</summary>
    private double CellSeconds() => _studio.Project is { } p ? BeatSeconds(p.Grid) / Math.Max(1, _editing.Division(p.Grid)) : 0.125;

    private void Say(string message) { if (message.Length > 0) _studio.Say(message, info: true); }
}

/// <summary>The project's hits by their lane, sorted out once for every list of hits there is: an edit makes a new one.</summary>
internal static class LaneHits
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<List<DrumHit>, Dictionary<string, DrumHit[]>> Known = [];

    /// <summary>A lane's hits, in the project's order: the same array for as long as no hit changes.</summary>
    public static DrumHit[] Of(AHS.Server.ProjectSession p, string lane) =>
        Known.GetValue(p.Hits, all => all.Where(h => h.Instrument is not null).GroupBy(h => h.Instrument!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase)).GetValueOrDefault(lane) ?? [];
}

/// <summary>An audio track (the song, or a stem): its waveform from cached tiles over the grid.</summary>
public sealed class WaveTrack(Studio studio, TimelineView view, Editing editing, Func<Waveform?> waveform, Color colour) : SkiaControl
{
    protected override bool Replays => true;

    protected override Action<SKCanvas, float, float>? Paint()
    {
        if (studio.Project is not { } p || waveform() is not { } wave) return null;
        double start = view.Start, pps = view.PxPerSec;
        var grid = p.Grid;
        int division = editing.Division(grid);
        var c = Paints.Sk(colour, 210);
        return (canvas, w, h) =>
        {
            canvas.Clear(Paints.Sunken);
            Paints.Grid(canvas, grid, start, pps, w, h, division);
            canvas.Save();
            canvas.Translate(0, 4);
            wave.Draw(canvas, start, pps, w, h - 8, c);
            canvas.Restore();
        };
    }
}

/// <summary>
/// The ruler: sections on top (alternating colours, names and bars), the loop brace strip, then bar
/// numbers over the grid.
/// </summary>
public sealed class Ruler(Studio studio, TimelineView view, Editing editing, Func<(double Start, double End, bool On)?> loop) : SkiaControl
{
    public const float SectionsHeight = 20, BraceTop = 20, BraceHeight = 9, TicksHeight = 4;

    protected override bool Replays => true;

    protected override Action<SKCanvas, float, float>? Paint()
    {
        if (studio.Project is not { } p) return null;
        var plan = p.BarPlan();
        var sections = p.Refine.Sections ?? [];
        var grid = p.Grid;
        double start = view.Start, pps = view.PxPerSec, duration = p.Mix.DurationSeconds;
        int division = editing.Division(grid);
        var brace = loop();
        return (c, w, h) =>
        {
            c.Clear(Paints.Surface);
            using var text = new SKPaint { Color = Paints.OnLane, IsAntialias = true };
            using var dim = new SKPaint { Color = Paints.Muted, IsAntialias = true };
            using var fill = new SKPaint();
            for (int i = 0; i < plan.Count; i++)
            {
                float x0 = (float)((Math.Max(0, plan[i].Start) - start) * pps), x1 = (float)((Math.Min(duration, plan[i].End) - start) * pps);
                if (x1 < 0 || x0 > w) continue;
                fill.Color = Paints.Section(i);
                c.DrawRect(x0, 0, x1 - x0, SectionsHeight, fill);
                fill.Color = Paints.OnLane;
                c.DrawRect((float)Math.Round(x0), 0, 2, SectionsHeight, fill);
                string label = i < sections.Count ? $"{sections[i].Name}  {sections[i].FirstBar}–{sections[i].LastBar}" : plan[i].Name;
                c.Save();
                c.ClipRect(new SKRect(x0, 0, x1 - 2, SectionsHeight));
                c.DrawText(label, Math.Max(x0, 0) + 5, 14, Paints.Text, text);
                c.Restore();
            }
            fill.Color = Paints.Sunken;
            c.DrawRect(0, BraceTop, w, BraceHeight, fill);
            if (brace is { } b)
            {
                float bx0 = (float)((b.Start - start) * pps), bx1 = (float)((b.End - start) * pps);
                fill.Color = b.On ? Paints.Accent : Paints.LineStrong;
                c.DrawRect(bx0, BraceTop + 1, bx1 - bx0, BraceHeight - 2, fill);
            }
            c.Save();
            c.Translate(0, BraceTop + BraceHeight);
            Paints.Grid(c, grid, start, pps, w, h - BraceTop - BraceHeight, 0);
            // The snaps as short ticks along the bottom, clearer than in the tracks: what each colour stands for shows here.
            c.Translate(0, h - BraceTop - BraceHeight - TicksHeight);
            Paints.Grid(c, grid, start, pps, w, TicksHeight, division, 2);
            c.Restore();
            // Bar numbers, thinned out when bars are narrow.
            var beats = grid.BeatTimes;
            if (beats.Count < 2) return;
            double barPx = (beats[^1] - beats[0]) / (beats.Count - 1) * grid.BeatsPerBar * pps;
            int every = barPx > 40 ? 1 : barPx > 12 ? 4 : 16;
            int firstBar = Math.Max(0, (int)Math.Floor(grid.BeatPosition(Math.Max(0, start)) / grid.BeatsPerBar));
            int lastBar = (int)Math.Ceiling(grid.BeatPosition(start + w / pps) / grid.BeatsPerBar);
            for (int bar = firstBar; bar <= lastBar; bar++)
                if (bar % every == 0)
                    c.DrawText((bar + 1).ToString(), (float)((grid.TimeAt(bar * grid.BeatsPerBar) - start) * pps) + 3, h - 5, Paints.Small, dim);
        };
    }
}

/// <summary>
/// The playhead (and, when stopped, the start point) over the ruler and tracks, on its own layer: while
/// playing only this redraws every frame. Its time runs on from the engine's last report between reports.
/// </summary>
public sealed class Playhead(TimelineView view, Func<double> time, Func<bool> playing) : SkiaControl
{
    private Avalonia.Rect? _place;
    /// <summary>Only the strip with the line: the rulers and tracks beside it are not drawn again with it.</summary>
    protected override Avalonia.Rect? DrawnIn => _place;

    protected override Action<SKCanvas, float, float>? Paint()
    {
        float x = (float)view.X(time());
        bool moving = playing();
        if (x < -1 || x > Bounds.Width + 1) return null;
        _place = Midi.PlayheadLine.Strip(Math.Round(x), 1.5, Bounds.Height);
        return (c, w, h) =>
        {
            using var paint = new SKPaint { Color = moving ? Paints.Playhead : Paints.Muted };
            c.DrawRect((float)Math.Round(x), 0, moving ? 1.5f : 1, h, paint);
        };
    }
}
