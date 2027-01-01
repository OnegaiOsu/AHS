using Avalonia.Controls;
using Avalonia.Input;
using AHS.Core.Beats;
using AHS.Desktop.Timeline;
using AHS.Server;
using SkiaSharp;

namespace AHS.Desktop.Midi;

/// <summary>
/// A MIDI track in the arrangement, made of clips as in Live: double-click an empty bar for a
/// one-bar clip or drag over empty space to draw one; drag a clip to move it (Ctrl copies), drag its
/// ends to resize it (the start keeps the notes where they sound); click a clip to edit it in the
/// piano roll. Ctrl or Shift+click selects several, which are then dragged, copied and deleted together.
/// A clip that lands on others cuts them back.
/// </summary>
public sealed class MidiLane(Studio studio, TimelineView view, Editing editing, MidiStore store, string trackId) : SkiaControl
{
    /// <summary>The strip on top of a clip, with its name.</summary>
    internal const float Header = 12;
    private const float Edge = 6;
    private static readonly Cursor Cross = new(StandardCursorType.Cross), Sides = new(StandardCursorType.SizeWestEast), Hand = new(StandardCursorType.Hand);
    private (string Mode, MidiClip Original, double DownX, double DownTime, bool Moved, MidiClip Draft)? _drag;

    private MidiTrack? Track => store.Track(trackId);

    /// <summary>The lowest and the highest pitch of a track's clips, and room around them.</summary>
    private (int Low, int High) Pitches(MidiTrack track)
    {
        if (ReferenceEquals(track, _pitches.Of)) return (_pitches.Low, _pitches.High);
        int low = 60, high = 72;
        foreach (var clip in track.Clips ?? [])
            foreach (var n in clip.Notes) (low, high) = (Math.Min(low, n.Pitch), Math.Max(high, n.Pitch));
        _pitches = (track, low, high);
        return (low, high);
    }
    private (MidiTrack? Of, int Low, int High) _pitches;

    protected override Action<SKCanvas, float, float>? Paint()
    {
        if (Track is not { } track || studio.Project is not { } p) return null;
        var clips = track.Clips ?? [];
        var drag = _drag;
        var grid = p.Grid;
        double start = view.Start, pps = view.PxPerSec;
        int division = editing.Division(grid);
        var (low, high) = Pitches(track);
        var selected = clips.Where(x => store.IsSelected(trackId, x.Id)).Select(x => x.Id).ToHashSet();
        var moving = store.Dragging;
        // The time selection over this track, and while it is dragged, what it takes along.
        var range = editing.Covers(MidiStore.LaneOf(trackId)) ? editing.Selection : null;
        var taking = range is null ? null : editing.Dragging;
        var taken = range is { } r && taking is not null ? MidiStore.Inside(clips, r) : [];
        bool muted = track.Muted;
        var colour = track.Colour is { } own && SKColor.TryParse(Look.Shown(own), out var parsed) ? parsed : Paints.Midi;
        // What the track is heard over, drawn faintly behind its clips: the song without its drums (null while hidden or loading).
        var wave = editing.Overlay?.For(MidiStore.LaneOf(trackId));
        // The clips that lie still are kept: those dragged, and the time selection, are drawn over them.
        var still = clips.Where(x => !(moving is { Copy: false } && selected.Contains(x.Id)) && !(drag is { Moved: true, Mode: "start" or "end" } d && d.Original.Id == x.Id)).ToList();
        var lane = Keep("lane", (track, grid, (start, pps, division), wave, Marks: string.Join('\n', still.Select(x => selected.Contains(x.Id) ? $"{x.Id}\t" : x.Id))), () => (c, w, h) =>
        {
            c.Clear(Paints.Sunken);
            if (wave is not null)
            {
                c.Save();
                c.Translate(0, 1);
                wave.Draw(c, start, pps, w, h - 2, Paints.Mark(colour).WithAlpha(72));
                c.Restore();
            }
            Paints.Grid(c, grid, start, pps, w, h, division);
            foreach (var clip in still) Draw(c, w, h, clip, false);
        });
        float X(double t) => (float)((t - start) * pps);
        void Draw(SKCanvas c, float w, float h, MidiClip clip, bool faded)
        {
            float x0 = X(clip.Start), x1 = X(clip.Start + clip.Length);
            if (x1 < 0 || x0 > w) return;
            byte a = faded ? (byte)120 : (byte)255;
            using var body = new SKPaint { Color = Paints.Raised.WithAlpha(a) };
            var title = muted ? Paints.LineStrong : colour;
            using var head = new SKPaint { Color = title.WithAlpha(a) };
            c.DrawRect(x0, 0, x1 - x0, h, body);
            c.DrawRect(x0, 0, x1 - x0, Header, head);
            c.Save();
            c.ClipRect(new SKRect(x0, 0, x1, h));
            using var text = new SKPaint { Color = Paints.TextOn(title), IsAntialias = true };
            c.DrawText($"{clip.Name ?? "Clip"}{(clip.Loop > 0 ? " · loop" : "")}", Math.Max(x0, 0) + 4, 10, Paints.Small, text);      // a clip that began before the view keeps its name in it
            int rows = Math.Max(1, high - low + 1);
            float body2 = h - Header - 4;
            using var note = new SKPaint();
            // A note is at least 2 px wide.
            foreach (var (n, pass) in MidiStore.Played(clip, start - 3 / pps, start + (w + 1) / pps))
            {
                note.Color = (muted ? Paints.LineStrong : Paints.Mark(colour)).WithAlpha((byte)(a * (pass > 0 ? 0.45 : 1) * (0.4 + 0.6 * n.Velocity)));
                c.DrawRect(X(n.Time), Header + 2 + (high - n.Pitch) / (float)rows * (body2 - 2), Math.Max(2, (float)(n.Length * pps)), Math.Max(2, body2 / rows), note);
            }
            c.Restore();
            using var edge = new SKPaint { Color = selected.Contains(clip.Id) && !faded ? Paints.Ink : Paints.LineStrong, Style = SKPaintStyle.Stroke, StrokeWidth = 1 };
            c.DrawRect(x0 + 0.5f, 0.5f, Math.Max(1, x1 - x0 - 1), h - 1, edge);
        }
        return (c, w, h) =>
        {
            lane(c);
            if (moving is { } go) foreach (var clip in clips.Where(x => selected.Contains(x.Id))) Draw(c, w, h, clip with { Start = clip.Start + go.By }, true);
            else if (drag is { Moved: true } dd) Draw(c, w, h, dd.Draft, true);
            if (range is { } s)
            {
                double by = taking?.Offset ?? 0;
                foreach (var clip in taken) Draw(c, w, h, clip with { Start = clip.Start + by }, true);
                Paints.Selection(c, X(s.Start + by), X(s.End + by), h);
            }
        };
    }

    private MidiClip? ClipAt(double t) => (Track?.Clips ?? []).LastOrDefault(c => t >= c.Start && t < c.Start + c.Length);
    private double MinLength(double start) => Math.Max(0.02, editing.SnapTime(start + 0.25) - start);
    private static double Bars(BeatGrid g, double start, int bars) => g.TimeAt(g.BeatPosition(start) + bars * g.BeatsPerBar) - start;

    private void Open(string clip) => Select(() => store.Selected = (trackId, clip));

    private void Select(Action pick)
    {
        pick();
        // Hits still selected would take the clip's Delete, copy and duplicate keys.
        if (editing.Selection is not null) editing.Select(null, null);
        editing.SelectedLane = MidiStore.LaneOf(store.Selected?.Track ?? trackId);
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
            // One of several selected: the menu is for them all.
            Select(() => store.Pick(store.IsSelected(trackId, clip.Id) ? store.SelectedClips : [], (trackId, clip.Id)));
            ClipMenu(clip).Open(this);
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
            _drag = ("draw", draft, x, t, false, draft);
            return;
        }
        // Ctrl selects one more once it is let go (a drag copies); one of several selected is dragged with them.
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control), shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (shift && !ctrl) Select(() => store.PickTo(trackId, clip.Id));
        else if (!ctrl && (e.ClickCount == 2 || !store.IsSelected(trackId, clip.Id))) Open(clip.Id);
        else if (!ctrl) Select(() => store.Pick(store.SelectedClips, (trackId, clip.Id)));
        if (e.ClickCount == 2 && !ctrl && !shift) { _drag = null; e.Pointer.Capture(null); editing.AskDetail(false); return; }
        double x0 = view.X(clip.Start), x1 = view.X(clip.Start + clip.Length);
        string mode = x1 - x < Edge ? "end" : x - x0 < Edge ? "start" : "move";
        _drag = (mode, clip, x, t, false, clip);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        double x = e.GetPosition(this).X, t = view.Time(x);
        if (_drag is not { } d)
        {
            var c = ClipAt(t);
            double x0 = c is null ? 0 : view.X(c.Start), x1 = c is null ? 0 : view.X(c.Start + c.Length);
            Cursor = c is null ? Cross : x1 - x < Edge || x - x0 < Edge ? Sides : Hand;
            return;
        }
        if (!d.Moved && Math.Abs(x - d.DownX) < 4) return;
        var o = d.Original;
        // The other selected clips go along with one that is moved; one is resized by itself.
        if (!d.Moved && d.Mode != "draw" && !(d.Mode == "move" && store.IsSelected(trackId, o.Id))) Open(o.Id);
        if (d.Mode == "move")
        {
            double first = store.SelectedClips.Select(c => store.Clip(c.Track, c.Clip)!.Start).DefaultIfEmpty(o.Start).Min();
            double start = Math.Max(o.Start - first, editing.SnapTime(o.Start + t - d.DownTime));
            _drag = d with { Moved = true, Draft = o with { Start = start } };
            store.Dragging = (start - o.Start, e.KeyModifiers.HasFlag(KeyModifiers.Control));
            return;
        }
        double end = o.Start + o.Length;
        MidiClip draft = d.Mode switch
        {
            "end" => o with { Length = Math.Max(MinLength(o.Start), editing.SnapTime(t) - o.Start) },
            "start" => StartAt(o, Math.Max(0, Math.Min(end - MinLength(o.Start), editing.SnapTime(t)))),
            _ => Drawn(o, d.DownTime, t),
        };
        _drag = d with { Moved = true, Draft = draft };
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
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        _drag = null;
        store.Dragging = null;
        e.Pointer.Capture(null);
        if (!d.Moved)
        {
            if (d.Mode == "draw") store.PickOne();
            else if (ctrl) Select(() => store.PickAlso(trackId, d.Original.Id));
            else if (!e.KeyModifiers.HasFlag(KeyModifiers.Shift)) store.PickOne();
            InvalidateVisual();
            return;
        }
        if (d.Mode == "move")
        {
            var clips = store.CopyClips();
            if (clips.Count > 0 && Math.Abs(d.Draft.Start - d.Original.Start) > 1e-9)
            {
                int curves = store.PutClips(clips, d.Draft.Start - (d.Original.Start - clips[0].Clip.Start), move: !ctrl).Curves;
                if (curves > 0) studio.Say($"{Said(clips.Count, ctrl ? "copied" : "moved")}{Editing.AutomationNote(curves, " with")}.", info: true);
            }
            return;
        }
        store.Checkpoint();
        if (d.Mode == "draw") { store.SetClips(trackId, MidiStore.Place(track, d.Draft)); Open(d.Draft.Id); return; }
        store.SetClips(trackId, MidiStore.Place(track, d.Draft));
    }

    /// <summary>The mouse was taken away in the middle of a drag (another window came up): the clips stay as they were.</summary>
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_drag is null) return;
        _drag = null;
        store.Dragging = null;
        InvalidateVisual();
    }

    /// <summary>A clip's menu (right-click): what its keys and the clip view do.</summary>
    private ContextMenu ClipMenu(MidiClip clip)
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
                Item("Duplicate", new KeyGesture(Avalonia.Input.Key.D, KeyModifiers.Control), () => studio.Say(Duplicate(store), info: true)),
                Item("Delete", new KeyGesture(Avalonia.Input.Key.Delete), store.DeleteClips),
            },
        };
    }

    /// <summary>"Clip cut", "3 clips cut".</summary>
    private static string Said(int clips, string done) => clips == 1 ? $"Clip {done}" : $"{clips} clips {done}";

    private static string Duplicate(MidiStore store)
    {
        int clips = store.SelectedClips.Count;
        return $"{Said(clips, "duplicated")}{Editing.AutomationNote(store.DuplicateClips().Curves, " with")}.";
    }

    // ---- Keys on the selected clips: Ctrl+C/X/V/D, Delete, Alt+arrows; on the open one Ctrl+E ------------

    private static List<CopiedClip>? _clipboard;

    public static string? Key(MidiStore store, Editing editing, KeyEventArgs e, double startPoint)
    {
        if (MidiStore.TrackOf(editing.SelectedLane) is not { } trackId || store.Track(trackId) is not { } track) return null;
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var clip = store.SelectedClip is { } c && store.Selected?.Track == trackId ? c : null;
        int Copy() { _clipboard = store.CopyClips(); CopiedLast.PutOther(); return _clipboard.Count; }
        switch (e.Key)
        {
            case Avalonia.Input.Key.C when ctrl && clip is not null: return $"{Said(Copy(), "copied")}.";
            case Avalonia.Input.Key.X when ctrl && clip is not null:
            {
                (_clipboard, int curves) = store.CutClips();
                CopiedLast.PutOther();
                return $"{Said(_clipboard.Count, "cut")}{Editing.AutomationNote(curves, " with")}.";
            }
            case Avalonia.Input.Key.Delete or Avalonia.Input.Key.Back when clip is not null: store.DeleteClips(); return "";
            case Avalonia.Input.Key.D when ctrl && clip is not null: return Duplicate(store);
            case Avalonia.Input.Key.V when ctrl && _clipboard is not null:
            {
                // From one track they go onto the selected one, from several onto the same tracks (as hits do).
                bool one = _clipboard.Select(c => c.Track).Distinct().Count() == 1;
                var clips = _clipboard.Select(c => one ? c with { Track = trackId } : c).Where(c => store.Track(c.Track) is not null).ToList();
                if (clips.Count == 0) return "Nothing pasted. The tracks of these clips are not in this project.";
                var done = store.PutClips(clips, Math.Max(0, editing.SnapTime(startPoint)));
                int left = _clipboard.Count - clips.Count;
                return $"{Said(clips.Count, "pasted")}{Editing.AutomationNote(done.Curves, " with")}.{done.Note(one ? track.Name : "the track")}{(left > 0 ? $" Left out, as the track is not there: {left}." : "")}";
            }
            // Lining a clip up with the song: Alt+Left/Right 5 ms (Shift: 1 ms), Ctrl+Alt a grid step.
            case Avalonia.Input.Key.Left or Avalonia.Input.Key.Right when clip is not null && e.KeyModifiers.HasFlag(KeyModifiers.Alt):
            {
                int dir = e.Key == Avalonia.Input.Key.Right ? 1 : -1;
                double step = ctrl ? editing.CellAt(clip.Start)
                            : e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 0.001 : 0.005;
                var clips = store.CopyClips();
                double first = clips[0].Clip.Start, at = Math.Max(0, first + dir * step);
                if (at != first) store.PutClips(clips, at, move: true);
                return $"{Said(clips.Count, "moved")} {(at - first) * 1000:+0.0;-0.0} ms{(clips.Count == 1 ? $" (now at {at:0.000} s)" : "")}.";
            }
            case Avalonia.Input.Key.E when ctrl && clip is not null:
                store.Checkpoint();
                store.SetClips(trackId, MidiStore.Split(track, clip, editing.SnapTime(startPoint)));
                return "Clip split at the start point.";
        }
        return null;
    }
}
