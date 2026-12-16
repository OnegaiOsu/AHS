using Avalonia;
using Avalonia.Media;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Refinement;
using HSAssist.Server;
using SkiaSharp;

namespace HSAssist.Desktop.Timeline;

/// <summary>Skia colours of the design tokens and lane types, and the grid drawing every track shares.</summary>
public static class Paints
{
    public static SKColor Sk(Color c, byte alpha = 255) => new(c.R, c.G, c.B, alpha);
    public static readonly SKColor Bg = Sk(Look.Bg), Surface = Sk(Look.Surface), Raised = Sk(Look.SurfaceRaised), Sunken = Sk(Look.Sunken),
        Line = Sk(Look.Line), LineStrong = Sk(Look.LineStrong), Ink = Sk(Look.Ink), Muted = Sk(Look.InkMuted), Accent = Sk(Look.Accent),
        Flag = Sk(Look.Flag), Record = Sk(Look.Record), Original = Sk(Look.Original), Faint = Sk(Look.InkFaint), Midi = Sk(Look.MidiDefault), OnLane = Sk(Look.OnLane);
    /// <summary>Section tint <paramref name="index"/> (the design system's group colours, A to F in turn).</summary>
    public static SKColor Section(int index) => Sk(Look.Group(index));

    public static SKColor Lane(string type) => Sk(Look.LaneDefaults.TryGetValue(type, out var c) ? c : Look.LaneDefaults["perc"]);
    /// <summary>A lane's colour: its own (picked from the palette), else its type's.</summary>
    public static SKColor Of(HSAssist.Core.Refinement.InstrumentEntry lane) => lane.Colour is { } own && SKColor.TryParse(Look.Shown(own), out var c) ? c : Lane(lane.Type);

    public static readonly SKFont Small = new(SKTypeface.FromFamilyName("Segoe UI"), 11), Normal = new(SKTypeface.FromFamilyName("Segoe UI"), 12);

    /// <summary>Bar lines, beat lines and (when wide enough) the grid division, over the given height.</summary>
    public static void Grid(SKCanvas canvas, BeatGrid grid, double start, double pxPerSec, float width, float height, int division)
    {
        var beats = grid.BeatTimes;
        if (beats.Count < 2) return;
        double end = start + width / pxPerSec;
        int bpb = grid.BeatsPerBar;
        double beatPx = (beats[^1] - beats[0]) / (beats.Count - 1) * pxPerSec;
        bool beatsShown = beatPx >= 6;
        int barStep = beatPx * bpb >= 8 ? 1 : beatPx * bpb * 4 >= 8 ? 4 : 16;
        using var bar = new SKPaint { Color = LineStrong.WithAlpha(150) };
        using var beat = new SKPaint { Color = Line };
        using var cell = new SKPaint { Color = Line.WithAlpha(120) };
        bool cellsShown = division > 1 && beatPx / division >= 5;     // denser than that is a grey wash: the beats show the grid
        int firstBeat = Math.Max(0, (int)Math.Floor(grid.BeatPosition(Math.Max(0, start))) - 1);
        int lastBeat = (int)Math.Ceiling(grid.BeatPosition(end)) + 1;
        for (int b = firstBeat; b <= lastBeat; b++)
        {
            float x = (float)((grid.TimeAt(b) - start) * pxPerSec);
            if (b % bpb == 0)
            {
                if (b / bpb % barStep == 0) canvas.DrawRect((float)Math.Round(x), 0, 1, height, bar);
            }
            else if (beatsShown) canvas.DrawRect((float)Math.Round(x), 0, 1, height, beat);
            if (cellsShown)
                for (int c = 1; c < division; c++)
                {
                    float cx = (float)((grid.TimeAt(b + (double)c / division) - start) * pxPerSec);
                    canvas.DrawRect((float)Math.Round(cx), 0, 1, height, cell);
                }
        }
    }
}

/// <summary>
/// One lane's track: a clip box per section in the lane's colour, the grid, and its hits (fill height
/// by velocity). The drawing is recorded once per view and project state and replayed when only the
/// playhead or the selection changed. Editing as in the web editor and Live: click empty space to add
/// a hit (on the grid), click a hit (or right-click it) to remove it, drag a hit to move it (Ctrl:
/// copy), drag empty space to select time (across lanes too), drag inside the selection to move what
/// it holds (Ctrl: copy).
/// </summary>
public sealed class LaneTrack : SkiaControl
{
    private readonly Studio _studio;
    private readonly TimelineView _view;
    private readonly Editing _editing;
    private readonly Func<Avalonia.Input.PointerEventArgs, string?> _laneUnder;
    private SKPicture? _picture;
    private (int View, int Project, float W, float H, int Division) _key;
    private Gesture? _gesture;

    private sealed class Gesture
    {
        public required string Kind;          // "hit", "selection", "select", "draw"
        public readonly SortedSet<double> Drawn = [];
        public required double DownX, DownTime;
        public DrumHit? Hit;
        public bool Moved;
    }

    public LaneTrack(Studio studio, TimelineView view, Editing editing, InstrumentEntry lane, Func<Avalonia.Input.PointerEventArgs, string?> laneUnder)
    {
        _studio = studio;
        _view = view;
        _editing = editing;
        _laneUnder = laneUnder;
        Lane = lane;
        Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);
    }

    public InstrumentEntry Lane { get; }

    /// <summary>A clip's name strip (Live's clip title bar), shown when the lane is tall enough for it.</summary>
    public const float StripHeight = 13;

    /// <summary>The strip shows at this lane height and up (a folded lane is all hits).</summary>
    public static bool HasStrip(float height) => height >= 40;

    /// <summary>A hit's box: a grid cell wide (between 4 and 14 px).</summary>
    public static float HitWidth(int division, double pps, double beatSeconds) =>
        (float)Math.Clamp(beatSeconds / Math.Max(1, division) * pps * 0.8, 4, 14);

    private static double BeatSeconds(BeatGrid g) => g.BeatTimes.Count > 1 ? (g.BeatTimes[^1] - g.BeatTimes[0]) / (g.BeatTimes.Count - 1) : 0.5;

    private DrumHit[] Hits() => _studio.Project?.Hits.Where(h => string.Equals(h.Instrument, Lane.Id, StringComparison.OrdinalIgnoreCase)).ToArray() ?? [];

    protected override Action<SKCanvas, float, float>? Paint()
    {
        if (_studio.Project is not { } p) return null;
        var hits = Hits();
        var plan = p.BarPlan();
        var grid = p.Grid;
        double start = _view.Start, pps = _view.PxPerSec;
        int division = _editing.Division(grid), viewVersion = _view.Version, projectVersion = _studio.Version;
        var colour = Paints.Of(Lane);
        float width = HitWidth(division, pps, BeatSeconds(grid));
        bool muted = _editing.Silenced().Contains(Lane.Id, StringComparer.OrdinalIgnoreCase);
        // What changes without a new picture: the selection, a dragged selection or hit.
        var selection = _editing.Covers(Lane.Id) ? _editing.Selection : null;
        var dragging = _editing.Dragging;
        var drawing = _editing.Drawing is { } dw && string.Equals(dw.Lane, Lane.Id, StringComparison.OrdinalIgnoreCase) ? dw.Times : null;
        var moving = _editing.MovingHit is { } m && string.Equals(m.Lane, Lane.Id, StringComparison.OrdinalIgnoreCase) ? m : ((string, double, double)?)null;
        var taken = _editing.Take.TryGetValue(Lane.Id, out var tk) ? tk.ToArray() : null;
        bool recording = _editing.Recording && _editing.Armed.Contains(Lane.Id);
        var ghosts = _editing.GhostsOf(Lane.Id).ToArray();
        var runs = _editing.ShowGhosts && _editing.Ghosts is { } gr ? gr.Runs.Where(r => string.Equals(r.Lane, Lane.Id, StringComparison.OrdinalIgnoreCase)).ToArray() : [];
        return (canvas, w, h) =>
        {
            var key = (viewVersion, projectVersion, w, h, division);
            if (_picture is null || key != _key)
            {
                _picture?.Dispose();
                using var recorder = new SKPictureRecorder();
                var c = recorder.BeginRecording(new SKRect(0, 0, w, h));
                Draw(c, w, h, hits, plan, grid, start, pps, division, colour, width);
                _picture = recorder.EndRecording();
                _key = key;
            }
            if (muted)
            {
                // A silenced lane (muted, or not soloed while others are) is drawn faded.
                using var layer = new SKPaint { Color = SKColors.White.WithAlpha(110) };
                canvas.SaveLayer(layer);
                canvas.DrawPicture(_picture);
                canvas.Restore();
            }
            else canvas.DrawPicture(_picture);
            if (selection is { } s)
            {
                double offset = dragging?.Offset ?? 0;
                float x0 = (float)((s.Start + offset - start) * pps), x1 = (float)((s.End + offset - start) * pps);
                using var fill = new SKPaint { Color = Paints.Accent.WithAlpha(36) };
                using var edge = new SKPaint { Color = Paints.Accent };
                canvas.DrawRect(x0, 0, x1 - x0, h, fill);
                canvas.DrawRect((float)Math.Round(x0), 0, 2, h, edge);
                canvas.DrawRect((float)Math.Round(x1) - 2, 0, 2, h, edge);
                if (dragging is { } d)
                {
                    using var ghost = new SKPaint { Color = colour.WithAlpha(140) };
                    foreach (var hit in hits)
                        if (s.Contains(hit.OutputTime + 0.0005))
                            canvas.DrawRect((float)((hit.OutputTime + d.Offset - start) * pps), 4, width, h - 8, ghost);
                }
            }
            if (drawing is { } dr)
            {
                using var ghost = new SKPaint { Color = colour.WithAlpha(150) };
                foreach (double t in dr) canvas.DrawRect((float)((t - start) * pps), 4, width, h - 8, ghost);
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
            if (ghosts.Length > 0)
            {
                // Ghost hits: a dashed outline in the lane's colour, fainter where the stem's evidence is weaker.
                using var dash = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, PathEffect = SKPathEffect.CreateDash([3, 2], 0), IsAntialias = true };
                foreach (var gh in ghosts)
                {
                    float gx = (float)((gh.Time - start) * pps);
                    if (gx < -width || gx > w + 1) continue;
                    dash.Color = colour.WithAlpha((byte)(70 + 170 * Math.Clamp(gh.Confidence, 0, 1)));
                    canvas.DrawRect(gx + 0.75f, 4.75f, Math.Max(2, width - 1.5f), h - 9.5f, dash);
                }
                // Each run's badge on its first bar: where its pattern comes from.
                using var badgeText = new SKPaint { Color = colour, IsAntialias = true };
                using var badgeBack = new SKPaint { Color = Paints.Bg.WithAlpha(200) };
                float free = float.MinValue;
                foreach (var r in runs.OrderBy(r => r.FirstBar))
                {
                    float bx = (float)((grid.TimeAt(r.FirstBar * grid.BeatsPerBar) - start) * pps) + 2;
                    if (bx > w || bx < -200) continue;
                    string label = r.FirstBar == r.LastBar ? $"from bar {r.SeedBar + 1}" : $"from bar {r.SeedBar + 1} · {r.FirstBar + 1}–{r.LastBar + 1}";
                    float tw = Paints.Small.MeasureText(label);
                    if (bx < free) continue;          // no room after the previous badge: this run shows none
                    free = bx + tw + 10;
                    float by = HasStrip(h) ? StripHeight : 0;
                    canvas.DrawRect(bx - 2, by, tw + 6, 13, badgeBack);
                    canvas.DrawText(label, bx + 1, by + 10, Paints.Small, badgeText);
                }
            }
            if (taken is { Length: > 0 })
            {
                // Taps of the take being recorded (added when the pass ends): outlined in the recording red.
                using var tap = new SKPaint { Color = Paints.Record, Style = SKPaintStyle.Stroke, StrokeWidth = 2 };
                foreach (double t in taken) canvas.DrawRect((float)((t - start) * pps) + 1, 5, Math.Max(2, width - 2), h - 10, tap);
            }
            if (moving is { } mv)
            {
                using var ghost = new SKPaint { Color = colour.WithAlpha(150) };
                canvas.DrawRect((float)((mv.Item3 - start) * pps), 4, width, h - 8, ghost);
            }
        };
    }

    private static void Draw(SKCanvas c, float w, float h, DrumHit[] hits, List<SectionPlan> plan, BeatGrid grid,
                             double start, double pps, int division, SKColor colour, float width)
    {
        c.Clear(Paints.Sunken);
        using var box = new SKPaint { Color = colour.WithAlpha(22) };
        using var edge = new SKPaint { Color = Paints.LineStrong, Style = SKPaintStyle.Stroke, StrokeWidth = 1 };
        bool strip = HasStrip(h);
        float top = strip ? StripHeight : 0;
        Paints.Grid(c, grid, start, pps, w, h, division);
        // One clip per section, as Live draws clips: a name strip in the lane's colour over a tinted body.
        using var bar = new SKPaint { Color = colour.WithAlpha(110) };
        using var name = new SKPaint { Color = Paints.Ink, IsAntialias = true };
        foreach (var s in plan)
        {
            float x0 = (float)((Math.Max(0, s.Start) - start) * pps), x1 = (float)((s.End - start) * pps);
            if (x1 < 0 || x0 > w) continue;
            c.DrawRect(x0 + 1, 1, x1 - x0 - 2, h - 2, box);
            if (strip)
            {
                c.DrawRect(x0 + 1, 1, x1 - x0 - 2, StripHeight - 1, bar);
                if (x1 - x0 > 24)
                {
                    c.Save();
                    c.ClipRect(new SKRect(x0 + 1, 0, x1 - 3, StripHeight));
                    c.DrawText(s.Name, Math.Max(x0, 0) + 4, StripHeight - 3, Paints.Small, name);
                    c.Restore();
                }
            }
            c.DrawRect(x0 + 0.5f, 0.5f, x1 - x0 - 1, h - 1, edge);
        }
        using var fill = new SKPaint { Color = colour, IsAntialias = false };
        using var gap = new SKPaint { Color = Paints.Sunken, IsAntialias = false };
        float full = h - 8 - top;
        foreach (var hit in hits)
        {
            float x = (float)((hit.OutputTime - start) * pps);
            if (x < -width || x > w + 1) continue;
            fill.Color = hit.Silent ? colour.WithAlpha(70) : colour;
            float height = Math.Max(4, full * (float)(0.4 + 0.6 * hit.Velocity));
            c.DrawRect(x, top + 4 + full - height, width, height, fill);
            c.DrawRect(x + width - 1, top + 4 + full - height, 1, height, gap);      // neighbours stay apart
        }
    }

    // ---- Editing -----------------------------------------------------------------------------


    private float BadgeTop() => HasStrip((float)Bounds.Height) ? StripHeight : 0;

    private GhostHit? GhostAt(double x)
    {
        if (_studio.Project is not { } p) return null;
        float width = HitWidth(_editing.Division(p.Grid), _view.PxPerSec, BeatSeconds(p.Grid));
        double t = _view.Time(x);
        return _editing.GhostsOf(Lane.Id).Where(g => (t - g.Time) * _view.PxPerSec is >= -3 and var dx && dx <= width + 3)
                       .OrderBy(g => Math.Abs(g.Time - t)).FirstOrDefault();
    }

    private GhostRun? RunAt(double x)
    {
        if (_studio.Project is not { } p || !_editing.ShowGhosts || _editing.Ghosts is not { } g) return null;
        double t = _view.Time(x);
        int bar = (int)Math.Floor(p.Grid.BeatPosition(t) / p.Grid.BeatsPerBar);
        return g.Runs.FirstOrDefault(r => string.Equals(r.Lane, Lane.Id, StringComparison.OrdinalIgnoreCase) && bar >= r.FirstBar && bar <= r.LastBar);
    }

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
            if (HitAt(x) is { } hit) Say(_editing.RemoveHit(Lane.Id, hit.Time));
            else if (point.Position.Y - BadgeTop() is >= 0 and < 13 && RunAt(x) is { } run) _editing.DismissGhosts(Lane.Id, run, null);      // the badge: the whole run
            else if (GhostAt(x) is { } ghost) _editing.DismissGhosts(Lane.Id, null, ghost);
            e.Handled = true;
            return;
        }
        if (!point.Properties.IsLeftButtonPressed) return;
        if (HasStrip((float)Bounds.Height) && point.Position.Y < StripHeight && _studio.Project?.BarPlan().FirstOrDefault(s => t >= s.Start && t < s.End) is { } clip)
        {
            // A clip's name strip selects that clip (its section on this lane), as clicking a clip's title in Live.
            _editing.Select(new Span(Math.Max(0, clip.Start), Math.Min(_view.Duration, clip.End)), [Lane.Id]);
            e.Handled = true;
            return;
        }
        e.Pointer.Capture(this);
        e.Handled = true;
        if (HitAt(x) is { } near) { _gesture = new Gesture { Kind = "hit", DownX = x, DownTime = t, Hit = near }; return; }
        if (GhostAt(x) is { } accept) { e.Pointer.Capture(null); _editing.AcceptGhosts([accept]); return; }
        if (_editing.Covers(Lane.Id) && _editing.Selection is { } s && s.Contains(t)) { _gesture = new Gesture { Kind = "selection", DownX = x, DownTime = t }; return; }
        _gesture = new Gesture { Kind = _editing.DrawMode ? "draw" : "select", DownX = x, DownTime = t };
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
                // Every grid cell the pointer crosses gets a hit (shown as a ghost until release).
                double a = Math.Min(g.DownTime, t), b = Math.Max(g.DownTime, t);
                g.Drawn.Clear();
                for (double c = _editing.SnapTime(a); c <= b + 1e-6; c = _editing.SnapTime(c + Math.Max(0.01, CellSeconds())))
                {
                    g.Drawn.Add(Math.Round(c, 4));
                    if (g.Drawn.Count > 2000) break;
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
                var order = (_studio.Project?.Instruments ?? []).ToList();
                string? over = _laneUnder(e);
                int i = order.IndexOf(Lane.Id), j = over is null ? i : order.IndexOf(over);
                if (j < 0) j = i;
                var lanes = order.Skip(Math.Min(i, j)).Take(Math.Abs(i - j) + 1).ToList();
                _editing.Select(new Span(Math.Min(a, b), Math.Max(a, b)), lanes);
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
                Say(_editing.AddHits(Lane.Id, [.. g.Drawn]));
                break;
            case "hit" when !g.Moved:
                Say(_editing.RemoveHit(Lane.Id, g.Hit!.Time));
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
                // A click on empty space (or inside the selection) adds a hit there; a selection elsewhere is dropped.
                if (g.Kind is "select" or "draw") _editing.Select(null, null);
                Say(_editing.AddHit(Lane.Id, g.DownTime));
                break;
        }
        Invalidate();
    }

    private void Invalidate() => InvalidateVisual();

    /// <summary>One grid cell at the start point, in seconds.</summary>
    private double CellSeconds() => _studio.Project is { } p ? BeatSeconds(p.Grid) / Math.Max(1, _editing.Division(p.Grid)) : 0.125;

    private void Say(string message) { if (message.Length > 0) _studio.Say(message, info: true); }
}

/// <summary>An audio track (the song, or a stem): its waveform from cached tiles over the grid.</summary>
public sealed class WaveTrack(Studio studio, TimelineView view, Func<Waveform?> waveform, Color colour) : SkiaControl
{
    protected override Action<SKCanvas, float, float>? Paint()
    {
        if (studio.Project is not { } p || waveform() is not { } wave) return null;
        double start = view.Start, pps = view.PxPerSec;
        var grid = p.Grid;
        int division = view.Division(grid);
        var c = Paints.Sk(colour, 210);
        return (canvas, w, h) =>
        {
            canvas.Clear(Paints.Sunken);
            Paints.Grid(canvas, grid, start, pps, w, h, 0);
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
public sealed class Ruler(Studio studio, TimelineView view, Func<(double Start, double End, bool On)?> loop) : SkiaControl
{
    public const float SectionsHeight = 20, BraceTop = 20, BraceHeight = 9;

    protected override Action<SKCanvas, float, float>? Paint()
    {
        if (studio.Project is not { } p) return null;
        var plan = p.BarPlan();
        var sections = p.Refine.Sections ?? [];
        var grid = p.Grid;
        double start = view.Start, pps = view.PxPerSec, duration = p.Mix.DurationSeconds;
        var brace = loop();
        return (c, w, h) =>
        {
            c.Clear(Paints.Surface);
            using var text = new SKPaint { Color = Paints.Ink, IsAntialias = true };
            using var dim = new SKPaint { Color = Paints.Muted, IsAntialias = true };
            using var fill = new SKPaint();
            for (int i = 0; i < plan.Count; i++)
            {
                float x0 = (float)((Math.Max(0, plan[i].Start) - start) * pps), x1 = (float)((Math.Min(duration, plan[i].End) - start) * pps);
                if (x1 < 0 || x0 > w) continue;
                fill.Color = Paints.Section(i);
                c.DrawRect(x0, 0, x1 - x0, SectionsHeight, fill);
                fill.Color = Paints.Ink;
                c.DrawRect((float)Math.Round(x0), 0, 2, SectionsHeight, fill);
                string label = i < sections.Count ? $"{sections[i].Name}  {sections[i].FirstBar}–{sections[i].LastBar}" : plan[i].Name;
                c.Save();
                c.ClipRect(new SKRect(x0, 0, x1 - 2, SectionsHeight));
                c.DrawText(label, Math.Max(x0, 0) + 5, 14, Paints.Normal, text);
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
    protected override Action<SKCanvas, float, float>? Paint()
    {
        FrameStats.Frame();
        float x = (float)view.X(time());
        bool moving = playing();
        return (c, w, h) =>
        {
            if (x < -1 || x > w + 1) return;
            using var paint = new SKPaint { Color = moving ? Paints.Ink : Paints.Muted };
            c.DrawRect((float)Math.Round(x), 0, moving ? 1.5f : 1, h, paint);
        };
    }
}
