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
        Flag = Sk(Look.Flag);
    public static readonly SKColor SectionA = SKColor.Parse("#164547"), SectionB = SKColor.Parse("#4d391e");

    private static readonly Dictionary<string, SKColor> LaneColours = new(StringComparer.OrdinalIgnoreCase)
    {
        ["kick"] = SKColor.Parse("#e1897e"), ["snare"] = SKColor.Parse("#dd90ae"), ["clap"] = SKColor.Parse("#c892ca"),
        ["hat"] = SKColor.Parse("#84c485"), ["openhat"] = SKColor.Parse("#bbcf7c"), ["tom"] = SKColor.Parse("#b096d9"),
        ["crash"] = SKColor.Parse("#7eccdc"), ["ride"] = SKColor.Parse("#60bdb5"), ["perc"] = SKColor.Parse("#a9b48f"),
    };
    public static SKColor Lane(string type) => LaneColours.TryGetValue(type, out var c) ? c : LaneColours["perc"];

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
        using var cell = new SKPaint { Color = Line.WithAlpha(90) };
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
            if (division > 1)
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
/// playhead moved, so the playhead's frames cost a picture replay here.
/// </summary>
public sealed class LaneTrack(Studio studio, TimelineView view, InstrumentEntry lane) : SkiaControl
{
    private SKPicture? _picture;
    private (int View, int Project, float W, float H) _key;

    public InstrumentEntry Lane { get; } = lane;

    protected override Action<SKCanvas, float, float>? Paint()
    {
        if (studio.Project is not { } p) return null;
        var hits = p.Hits.Where(h => string.Equals(h.Instrument, Lane.Id, StringComparison.OrdinalIgnoreCase)).ToArray();
        var plan = p.Plan();
        var grid = p.Grid;
        double start = view.Start, pps = view.PxPerSec;
        int division = view.Division(grid), viewVersion = view.Version, projectVersion = studio.Version;
        var colour = Paints.Lane(Lane.Type);
        return (canvas, w, h) =>
        {
            var key = (viewVersion, projectVersion, w, h);
            if (_picture is null || key != _key)
            {
                _picture?.Dispose();
                using var recorder = new SKPictureRecorder();
                var c = recorder.BeginRecording(new SKRect(0, 0, w, h));
                Draw(c, w, h, hits, plan, grid, start, pps, division, colour);
                _picture = recorder.EndRecording();
                _key = key;
            }
            canvas.DrawPicture(_picture);
        };
    }

    private static void Draw(SKCanvas c, float w, float h, DrumHit[] hits, List<HSAssist.Core.Refinement.SectionPlan> plan, BeatGrid grid,
                             double start, double pps, int division, SKColor colour)
    {
        c.Clear(Paints.Bg);
        using var box = new SKPaint { Color = colour.WithAlpha(22) };
        using var edge = new SKPaint { Color = Paints.LineStrong, Style = SKPaintStyle.Stroke, StrokeWidth = 1 };
        foreach (var s in plan)
        {
            float x0 = (float)((Math.Max(0, s.Start) - start) * pps), x1 = (float)((s.End - start) * pps);
            if (x1 < 0 || x0 > w) continue;
            c.DrawRect(x0 + 1, 1, x1 - x0 - 2, h - 2, box);
            c.DrawRect(x0 + 0.5f, 0.5f, x1 - x0 - 1, h - 1, edge);
        }
        Paints.Grid(c, grid, start, pps, w, h, division);
        // A hit is a box a grid cell wide (at least 4 px), as tall as its velocity (40 % to full).
        double cell = division > 0 ? 0.5 / division * pps : 6;
        float width = (float)Math.Clamp(cell * 0.8, 4, 14);
        using var fill = new SKPaint { Color = colour, IsAntialias = false };
        float full = h - 8;
        foreach (var hit in hits)
        {
            float x = (float)((hit.OutputTime - start) * pps);
            if (x < -width || x > w + 1) continue;
            fill.Color = hit.Silent ? colour.WithAlpha(70) : colour;
            float height = Math.Max(4, full * (float)(0.4 + 0.6 * hit.Velocity));
            c.DrawRect(x, 4 + full - height, width, height, fill);
        }
    }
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
        var plan = p.Plan();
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
                fill.Color = i % 2 == 0 ? Paints.SectionA : Paints.SectionB;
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
            using var paint = new SKPaint { Color = moving ? Paints.Ink : Paints.Flag };
            c.DrawRect((float)Math.Round(x), 0, moving ? 1.5f : 1, h, paint);
        };
    }
}
