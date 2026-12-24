using Avalonia.Controls;
using Avalonia.Input;
using HSAssist.Core.Beats;
using HSAssist.Desktop.Timeline;
using HSAssist.Server;
using SkiaSharp;

namespace HSAssist.Desktop.Midi;

/// <summary>
/// A MIDI track in the arrangement, made of clips as in Live: double-click an empty bar for a
/// one-bar clip or drag over empty space to draw one; drag a clip to move it (Ctrl copies), drag its
/// ends to resize it (the start keeps the notes where they sound); click a clip to edit it in the
/// piano roll. A clip that lands on others cuts them back.
/// </summary>
public sealed class MidiLane(Studio studio, TimelineView view, Editing editing, MidiStore store, string trackId) : SkiaControl
{
    /// <summary>The strip on top of a clip, with its name.</summary>
    internal const float Header = 12;
    private const float Edge = 6;
    private (string Mode, MidiClip Original, double DownX, double DownTime, bool Moved, MidiClip Draft, bool Copy)? _drag;

    private MidiTrack? Track => store.Track(trackId);

    protected override Action<SKCanvas, float, float>? Paint()
    {
        if (Track is not { } track || studio.Project is not { } p) return null;
        var clips = (track.Clips ?? []).ToList();
        var drag = _drag;
        var grid = p.Grid;
        double start = view.Start, pps = view.PxPerSec;
        int division = editing.Division(grid);
        var notes = clips.SelectMany(c => c.Notes).ToList();
        int low = Math.Min(60, notes.Count > 0 ? notes.Min(n => n.Pitch) : 60), high = Math.Max(72, notes.Count > 0 ? notes.Max(n => n.Pitch) : 72);
        string? selected = store.Selected is { } s && s.Track == trackId ? s.Clip : null;
        bool muted = track.Muted;
        var colour = track.Colour is { } own && SKColor.TryParse(Look.Shown(own), out var parsed) ? parsed : Paints.Midi;
        // What the track is heard over, drawn faintly behind its clips: the song without its drums (null while hidden or loading).
        var wave = editing.Overlay?.For(MidiStore.LaneOf(trackId));
        return (c, w, h) =>
        {
            c.Clear(Paints.Sunken);
            if (wave is not null)
            {
                c.Save();
                c.Translate(0, 1);
                wave.Draw(c, start, pps, w, h - 2, colour.WithAlpha(72));
                c.Restore();
            }
            Paints.Grid(c, grid, start, pps, w, h, division);
            float X(double t) => (float)((t - start) * pps);
            void Draw(MidiClip clip, bool faded)
            {
                float x0 = X(clip.Start), x1 = X(clip.Start + clip.Length);
                if (x1 < 0 || x0 > w) return;
                byte a = faded ? (byte)120 : (byte)255;
                using var body = new SKPaint { Color = Paints.Raised.WithAlpha(a) };
                using var head = new SKPaint { Color = (muted ? Paints.LineStrong : colour).WithAlpha(a) };
                c.DrawRect(x0, 0, x1 - x0, h, body);
                c.DrawRect(x0, 0, x1 - x0, Header, head);
                c.Save();
                c.ClipRect(new SKRect(x0, 0, x1, h));
                using var text = new SKPaint { Color = Paints.OnLane, IsAntialias = true };
                c.DrawText($"{clip.Name ?? "Clip"}{(clip.Loop > 0 ? " · loop" : "")}", Math.Max(x0, 0) + 4, 10, Paints.Small, text);      // a clip that began before the view keeps its name in it
                int rows = Math.Max(1, high - low + 1);
                float body2 = h - Header - 4;
                using var note = new SKPaint();
                foreach (var (n, pass) in MidiStore.Played(clip))
                {
                    note.Color = (muted ? Paints.LineStrong : colour).WithAlpha((byte)(a * (pass > 0 ? 0.45 : 1) * (0.4 + 0.6 * n.Velocity)));
                    c.DrawRect(X(n.Time), Header + 2 + (high - n.Pitch) / (float)rows * (body2 - 2), Math.Max(2, (float)(n.Length * pps)), Math.Max(2, body2 / rows), note);
                }
                c.Restore();
                using var edge = new SKPaint { Color = clip.Id == selected && !faded ? Paints.Ink : Paints.LineStrong, Style = SKPaintStyle.Stroke, StrokeWidth = 1 };
                c.DrawRect(x0 + 0.5f, 0.5f, Math.Max(1, x1 - x0 - 1), h - 1, edge);
            }
            foreach (var clip in clips)
                if (!(drag is { Moved: true } d && d.Mode != "draw" && !d.Copy && d.Original.Id == clip.Id)) Draw(clip, false);
            if (drag is { Moved: true } dd) Draw(dd.Draft, true);
        };
    }

    private MidiClip? ClipAt(double t) => (Track?.Clips ?? []).LastOrDefault(c => t >= c.Start && t < c.Start + c.Length);
    private double MinLength(double start) => Math.Max(0.02, editing.SnapTime(start + 0.25) - start);
    private static double Bars(BeatGrid g, double start, int bars) => g.TimeAt(g.BeatPosition(start) + bars * g.BeatsPerBar) - start;

    private void Open(string? clip)
    {
        store.Selected = clip is null ? null : (trackId, clip);
        // Hits still selected would take the clip's Delete, copy and duplicate keys.
        if (clip is not null && editing.Selection is not null) editing.Select(null, null);
        editing.SelectedLane = MidiStore.LaneOf(trackId);
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (Track is not { } track || studio.Project is not { } p) return;
        var point = e.GetCurrentPoint(this);
        double x = point.Position.X, t = view.Time(x);
        e.Handled = true;
        var clip = ClipAt(t);
        if (point.Properties.IsRightButtonPressed && clip is not null)
        {
            Open(clip.Id);
            ClipMenu(track, clip).Open(this);
            return;
        }
        if (!point.Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2 && clip is null)
        {
            // An empty bar: a one-bar clip there.
            double start = p.Grid.TimeAt(Math.Floor(p.Grid.BeatPosition(t) / p.Grid.BeatsPerBar) * p.Grid.BeatsPerBar);
            var made = new MidiClip(MidiStore.NewId(track), Math.Max(0, start), Bars(p.Grid, start, 1), []);
            store.Checkpoint();
            store.SetClips(trackId, MidiStore.Place(track, made));
            Open(made.Id);
            return;
        }
        e.Pointer.Capture(this);
        if (clip is null)
        {
            var draft = new MidiClip(MidiStore.NewId(track), editing.SnapTime(t), 0, []);
            _drag = ("draw", draft, x, t, false, draft, false);
            return;
        }
        Open(clip.Id);
        if (e.ClickCount == 2) { _drag = null; e.Pointer.Capture(null); editing.AskDetail(false); return; }
        double x0 = view.X(clip.Start), x1 = view.X(clip.Start + clip.Length);
        string mode = x1 - x < Edge ? "end" : x - x0 < Edge ? "start" : "move";
        _drag = (mode, clip, x, t, false, clip, false);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        double x = e.GetPosition(this).X, t = view.Time(x);
        if (_drag is not { } d)
        {
            var c = ClipAt(t);
            double x0 = c is null ? 0 : view.X(c.Start), x1 = c is null ? 0 : view.X(c.Start + c.Length);
            Cursor = new Cursor(c is null ? StandardCursorType.Cross : x1 - x < Edge || x - x0 < Edge ? StandardCursorType.SizeWestEast : StandardCursorType.Hand);
            return;
        }
        if (!d.Moved && Math.Abs(x - d.DownX) < 4) return;
        var o = d.Original;
        double end = o.Start + o.Length;
        MidiClip draft = d.Mode switch
        {
            "move" => o with { Start = Math.Max(0, editing.SnapTime(o.Start + t - d.DownTime)) },
            "end" => o with { Length = Math.Max(MinLength(o.Start), editing.SnapTime(t) - o.Start) },
            "start" => StartAt(o, Math.Max(0, Math.Min(end - MinLength(o.Start), editing.SnapTime(t)))),
            _ => Drawn(o, d.DownTime, t),
        };
        _drag = d with { Moved = true, Draft = draft, Copy = d.Mode == "move" && e.KeyModifiers.HasFlag(KeyModifiers.Control) };
        InvalidateVisual();
    }

    private static MidiClip StartAt(MidiClip o, double start) => MidiTracks.Shift(o, start - o.Start) with { Start = start, Length = o.Start + o.Length - start };

    private MidiClip Drawn(MidiClip o, double from, double to)
    {
        double a = editing.SnapTime(from), b = editing.SnapTime(to), start = Math.Max(0, Math.Min(a, b));
        return o with { Start = start, Length = Math.Max(MinLength(start), Math.Abs(b - a)) };
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_drag is not { } d || Track is not { } track) return;
        _drag = null;
        e.Pointer.Capture(null);
        if (!d.Moved) { InvalidateVisual(); return; }
        store.Checkpoint();
        if (d.Mode == "draw") { store.SetClips(trackId, MidiStore.Place(track, d.Draft)); Open(d.Draft.Id); return; }
        if (d.Mode == "move" && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            var copy = d.Draft with { Id = MidiStore.NewId(track) };
            store.SetClips(trackId, MidiStore.Place(track, copy, track.Clips));
            Open(copy.Id);
            return;
        }
        store.SetClips(trackId, MidiStore.Place(track, d.Draft));
    }

    /// <summary>The mouse was taken away in the middle of a drag (another window came up): the clip stays as it was.</summary>
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_drag is null) return;
        _drag = null;
        InvalidateVisual();
    }

    /// <summary>A clip's menu (right-click): what its keys and the clip view do.</summary>
    private ContextMenu ClipMenu(MidiTrack track, MidiClip clip)
    {
        MenuItem Item(string header, KeyGesture? key, Action act)
        {
            var item = new MenuItem { Header = header, InputGesture = key };
            item.Click += (_, _) => act();
            return item;
        }
        return new ContextMenu
        {
            ItemsSource = new[]
            {
                Item("Rename…", null, async () =>
                {
                    if (TopLevel.GetTopLevel(this) is not Window owner || await Prompt.Ask(owner, "Name of the clip", clip.Name ?? "") is not { } name) return;
                    if (store.Clip(trackId, clip.Id) is not { } now) return;
                    store.Checkpoint();
                    store.SetClip(trackId, now with { Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim() });
                }),
                Item("Duplicate", new KeyGesture(Avalonia.Input.Key.D, KeyModifiers.Control), () => studio.Say(Duplicate(store, track, clip), info: true)),
                Item("Delete", new KeyGesture(Avalonia.Input.Key.Delete), () => { store.Checkpoint(); store.SetClips(trackId, [.. (store.Track(trackId)?.Clips ?? []).Where(x => x.Id != clip.Id)]); }),
            },
        };
    }

    /// <summary>The clip once more, right after itself.</summary>
    private static string Duplicate(MidiStore store, MidiTrack track, MidiClip clip)
    {
        var copy = clip with { Id = MidiStore.NewId(track), Start = clip.Start + clip.Length };
        store.Checkpoint();
        store.SetClips(track.Id, MidiStore.Place(track, copy));
        store.Selected = (track.Id, copy.Id);
        return "Clip duplicated.";
    }

    // ---- Keys on the selected clip: Ctrl+C/X/V/D, Delete, Ctrl+E ------------------------------

    private static MidiClip? _clipboard;

    /// <summary>One cell of the grid in use at a time, in seconds.</summary>
    private static double CellOf(HSAssist.Core.Beats.BeatGrid grid, Editing editing, double at)
    {
        int division = Math.Max(1, editing.Division(grid));
        double beat = grid.BeatPosition(at);
        return grid.TimeAt(beat + 1.0 / division) - grid.TimeAt(beat);
    }

    public static string? Key(MidiStore store, Editing editing, KeyEventArgs e, double startPoint)
    {
        if (MidiStore.TrackOf(editing.SelectedLane) is not { } trackId || store.Track(trackId) is not { } track) return null;
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var clip = store.SelectedClip is { } c && store.Selected?.Track == trackId ? c : null;
        void Edit(List<MidiClip> clips) { store.Checkpoint(); store.SetClips(trackId, clips); }
        switch (e.Key)
        {
            case Avalonia.Input.Key.C when ctrl && clip is not null: _clipboard = clip; return "Clip copied.";
            case Avalonia.Input.Key.X when ctrl && clip is not null: _clipboard = clip; Edit([.. track.Clips!.Where(x => x.Id != clip.Id)]); return "Clip cut.";
            case Avalonia.Input.Key.Delete or Avalonia.Input.Key.Back when clip is not null: Edit([.. track.Clips!.Where(x => x.Id != clip.Id)]); return "";
            case Avalonia.Input.Key.D when ctrl && clip is not null: return Duplicate(store, track, clip);
            case Avalonia.Input.Key.V when ctrl && _clipboard is not null:
            {
                var copy = _clipboard with { Id = MidiStore.NewId(track), Start = Math.Max(0, editing.SnapTime(startPoint)) };
                Edit(MidiStore.Place(track, copy));
                store.Selected = (trackId, copy.Id);
                return "Clip pasted.";
            }
            // Lining a clip up with the song: Alt+Left/Right 5 ms (Shift: 1 ms), Ctrl+Alt a grid step.
            case Avalonia.Input.Key.Left or Avalonia.Input.Key.Right when clip is not null && e.KeyModifiers.HasFlag(KeyModifiers.Alt):
            {
                int dir = e.Key == Avalonia.Input.Key.Right ? 1 : -1;
                double step = ctrl && store.Grid is { } grid ? CellOf(grid, editing, clip.Start)
                            : e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 0.001 : 0.005;
                var moved = clip with { Start = Math.Max(0, clip.Start + dir * step) };
                Edit(MidiStore.Place(track, moved));
                store.Selected = (trackId, clip.Id);
                return $"Clip moved {(moved.Start - clip.Start) * 1000:+0.0;-0.0} ms (now at {moved.Start:0.000} s).";
            }
            case Avalonia.Input.Key.E when ctrl && clip is not null:
                Edit(MidiStore.Split(track, clip, editing.SnapTime(startPoint)));
                return "Clip split at the start point.";
        }
        return null;
    }
}
