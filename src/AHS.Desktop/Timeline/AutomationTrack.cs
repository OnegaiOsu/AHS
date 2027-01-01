using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using AHS.Core.Automation;
using AHS.Server;
using SkiaSharp;

namespace AHS.Desktop.Timeline;

/// <summary>What an automation lane edits: the lane's mixer parameter, or one plug-in parameter ("deviceId:parameterId").</summary>
public sealed class AutomationTarget
{
    private string? _key, _waiting;
    private bool _none;

    public AutomationParameter Parameter { get; set; } = AutomationParameter.Volume;
    /// <summary>Null: the mixer; else a device curve's key. Setting it shows it.</summary>
    public string? DeviceKey { get => _key; set { _key = value; _waiting = null; _none = false; if (value is not null) Last[AutomationMenu.DeviceOf(value)] = value; } }
    /// <summary>No curve shown (Live's None): the track's hits are edited under the open header.</summary>
    public bool None { get => _none; set { _none = value; if (value) _key = _waiting = null; } }
    /// <summary>A device picked whose control is still to be picked (its id).</summary>
    public string? Waiting { get => _waiting; set { _waiting = value; if (value is not null) { _key = null; _none = false; } } }
    /// <summary>Whether a curve is shown and edited.</summary>
    public bool Shows => !_none && _waiting is null;
    /// <summary>Live's "Show automated parameters only": both choosers as one list of the controls with a curve.</summary>
    public bool AutomatedOnly { get; set; }
    /// <summary>The control shown last, by device (the mixer's by its name).</summary>
    public Dictionary<string, string> Last { get; } = new(StringComparer.Ordinal);
    /// <summary>Steps set before there is a curve to keep them, by control.</summary>
    public Dictionary<string, double> Steps { get; } = new(StringComparer.Ordinal);
    /// <summary>What <see cref="Steps"/> knows the shown control by.</summary>
    public string Id => _key ?? Parameter.ToString();

    /// <summary>
    /// A device's control shown without a curve of its own (turned in the plug-in's window, or picked in the menus): its name,
    /// the value it stands at, and how many steps it has (0: it slides).
    /// </summary>
    public sealed record Knob(string Label, double Value, int Steps)
    {
        /// <summary>Picked, not turned: a curve drawn for it gets the coarser step of drawn curves (each value is another exported file).</summary>
        public bool Drawn { get; init; }
        /// <summary>What a curve made for it is rounded to.</summary>
        public double Step => Drawn && Steps == 0 ? AutomationFile.DefaultDeviceStep : AutomationFile.StepFor(Steps);
    }

    /// <summary>These controls, by key: one without a curve is shown as a line at its value.</summary>
    public Dictionary<string, Knob> Knobs { get; } = new(StringComparer.Ordinal);

    /// <summary>The curve as it is being recorded (a hand is on the knob while the song plays).</summary>
    public (string Key, List<AutomationPoint> Points)? Recording { get; set; }
}

/// <summary>
/// An automation lane under a track (A shows them): the curve on the same timeline as the hits. Click
/// adds a point (on the grid), drag moves it (Shift: in fine steps), Shift+drag on empty space draws, Ctrl+drag there selects
/// points, which then move together, right-click opens its menu (edit its value,
/// delete it), double-click switches a point between a step and a slide. The dots are the value each hit takes, rounded to
/// the curve's step. Saved to automation.json at once (live playback follows it).
/// </summary>
public sealed class AutomationTrack(Studio studio, TimelineView view, Editing editing, string lane, AutomationTarget target) : SkiaControl
{
    /// <summary>
    /// Drawn over the lane's own track (Live's automation mode, A): no background of its own, a light
    /// wash so the curve reads over the hits; while it shows, clicks edit the curve.
    /// </summary>
    public bool Overlay { get; init; }

    private int _drag = -1;
    private bool _drawing;
    /// <summary>A drag of points: the curve as it was, which of them move, where the hand is and where it has brought them (Shift: slower).</summary>
    private (List<AutomationPoint> Points, HashSet<int> Moved, bool Picked, Point Hand, Point Start, Point Now, bool New)? _move;
    /// <summary>Ctrl+drag over empty space: the range selected, in pixels.</summary>
    private (double From, double To)? _band;
    /// <summary>The point under the pointer or in the hand, whose value shows beside it.</summary>
    private AutomationPoint? _label;

    /// <summary>A point is dragged: the curve in the hand and the point's time (the head's box shows its value), and the drag's end.</summary>
    public Action<AutomationFile, double>? PointHeld { get; init; }
    public Action? PointLeft { get; init; }

    /// <summary>The value shown beside the pointer now (the checks).</summary>
    internal string? Label => _label is { } p && studio.Project is { } open ? $"{TextOf(p.Value)}   {ViewChoices.BarText(open.Grid, p.Time)}" : null;

    /// <summary>The playhead moves over it.</summary>
    protected override bool Replays => true;

    private readonly HeldAutomation _held = new();
    private int _heldAt = -1;
    /// <summary>The project's automation, for what is drawn or asked at every move of the pointer: no file is looked at while nothing changed.</summary>
    private AutomationFile Held()
    {
        if (_heldAt != studio.Version) { _held.Forget(); _heldAt = studio.Version; }
        return _held.Of(studio.Project!);
    }

    private HashSet<int> Picked(List<AutomationPoint> points) => editing.PickedPoints?.In(lane, target.Id, points) ?? [];
    /// <summary>The automation while a point is dragged: kept in memory, handed to the engine, written once on release.</summary>
    private AutomationFile? _dragFile;

    private string FilePath => AutomationEndpoints.PathOf(studio.Project!);

    /// <summary>The curve edited, its range and its default; the points are a copy, to change.</summary>
    private (List<AutomationPoint> Points, double Step, double Min, double Max, double Default) Curve(AutomationFile file)
    {
        var (points, step, min, max, def) = Shown(file);
        return ([.. points], step, min, max, def);
    }

    /// <summary>The same to read: the points are the file's own.</summary>
    private (IReadOnlyList<AutomationPoint> Points, double Step, double Min, double Max, double Default) Shown(AutomationFile file)
    {
        if (target.DeviceKey is { } key)
        {
            var c = file.Devices.GetValueOrDefault(lane)?.GetValueOrDefault(key);
            var knob = target.Knobs.GetValueOrDefault(key);
            return (c?.Points ?? [], c?.Step ?? (target.Steps.TryGetValue(key, out double own) ? own : knob?.Step ?? AutomationFile.DefaultDeviceStep), 0, 1, c?.Default ?? knob?.Value ?? 0.5);
        }
        var (min, max, def, step) = AutomationFile.Range(target.Parameter);
        var curve = file.Lanes.GetValueOrDefault(lane)?.GetValueOrDefault(target.Parameter);
        return (curve?.Points ?? [], curve?.Step ?? (target.Steps.TryGetValue(target.Id, out double set) ? set : step), min, max, def);
    }

    /// <summary>Puts this track's curve into a file (points in time order).</summary>
    private void Put(AutomationFile file, List<AutomationPoint> points, double? step)
    {
        var (_, oldStep, _, _, def) = Curve(file);
        points = [.. points.OrderBy(p => p.Time)];
        if (target.DeviceKey is { } key)
        {
            var old = file.Devices.GetValueOrDefault(lane)?.GetValueOrDefault(key);
            file.SetDevice(lane, key, new DeviceCurve(points, step ?? oldStep, old?.Label ?? target.Knobs.GetValueOrDefault(key)?.Label ?? key, old?.Default ?? def));
        }
        else file.Set(lane, target.Parameter, new AutomationCurve(points, step ?? oldStep));
    }

    private void Save(List<AutomationPoint> points, double? step = null)
    {
        if (studio.Project is not { } p) return;
        if (_dragFile is not null)
        {
            // Mid-drag: the engine follows a copy of the in-memory curve (it reads it on another thread while the drag
            // goes on), one update at a time, the newest; the file waits for the release.
            Put(_dragFile, points, step);
            studio.Engine.SetLiveAutomation(_dragFile.Copy(), p);
            studio.SyncPlayback();
            InvalidateVisual();
            return;
        }
        AutomationEndpoints.Change(p, file => { Put(file, points, step); return true; });
        studio.Changed();
        InvalidateVisual();
    }

    /// <summary>The drag ends (or is lost): the curve is written once, the engine goes back to the file, the project knows it changed.</summary>
    private void EndDrag()
    {
        _drag = -1;
        _move = null;
        _band = null;
        PointLeft?.Invoke();
        if (_dragFile is not { } file) { InvalidateVisual(); return; }
        _dragFile = null;
        if (studio.Project is { } p)
        {
            // Only this curve: anything else in the file may have changed since the drag began.
            var (points, step, _, _, _) = Curve(file);
            AutomationEndpoints.Change(p, now => { Put(now, points, step); return true; });
        }
        studio.Engine.SetLiveAutomation(null);
        studio.Changed();
        InvalidateVisual();
    }

    /// <summary>A point is being dragged or the curve drawn.</summary>
    public bool Editing => _drag >= 0;

    /// <summary>The step the shown curve's values are rounded to (0: none).</summary>
    public double Step => Shown(AutomationFile.Shared(FilePath)).Step;

    public void SetStep(double step)
    {
        step = Math.Max(0, step);
        var (points, now, _, _, _) = Curve(AutomationFile.Shared(FilePath));
        target.Steps[target.Id] = step;       // for the curve that is still to be drawn
        if (points.Count > 0 && Math.Abs(now - step) > 1e-9) Save(points, step);
        else InvalidateVisual();
    }

    protected override Action<SKCanvas, float, float>? Paint()
    {
        if (studio.Project is not { } p || !target.Shows) return null;
        var automation = Held();
        var (all, step, min, max, def) = Shown(_dragFile ?? automation);
        bool recording = target.Recording is { } take && take.Key == target.DeviceKey;
        if (recording) all = target.Recording!.Value.Points;
        var grid = p.Grid;
        double start = view.Start, pps = view.PxPerSec, reach = 24 / pps, seenFrom = start - reach, seenTo = start + Bounds.Width / pps + reach;
        // What shows of the curve: the points in view, and one more on either side, where the line comes from and goes to.
        int first = Math.Max(0, FirstAt(all, seenFrom) - 1), last = Math.Min(all.Count, FirstAt(all, seenTo) + 1);
        bool begins = first == 0, ends = last == all.Count;
        var points = new AutomationPoint[last - first];
        for (int i = 0; i < points.Length; i++) points[i] = all[first + i];
        // The value each hit in view takes.
        var curve = new AutomationCurve(all, step);
        var values = LaneHits.Of(p, lane).Where(h => !h.Silent && h.OutputTime >= seenFrom && h.OutputTime <= seenTo)
            .Select(h => (Time: h.OutputTime, Value: target.DeviceKey is not null ? curve.DeviceAt(h.OutputTime, def) : AutomationFile.Quantise(curve.At(h.OutputTime, def), step, target.Parameter))).ToArray();
        // Which knob it is (the box on the head is too narrow for a plug-in's and a parameter's name), and where it stands while it is turned.
        string? name = target.DeviceKey is not { } shown ? null : automation.Devices.GetValueOrDefault(lane)?.GetValueOrDefault(shown)?.Label ?? target.Knobs.GetValueOrDefault(shown)?.Label;
        if (name is not null && target.Knobs.GetValueOrDefault(target.DeviceKey!) is { } turned && (recording || all.Count == 0))
            name += $"  {AutomationMenu.Text(target.Parameter, AutomationMenu.NativeOf(Chains.Read(p).Of(lane), target.DeviceKey), true, turned.Value)}";
        var choices = Native?.Choices;
        var picked = editing.PickedPoints?.In(lane, target.Id, points) ?? [];
        var band = _band;
        string? label = recording ? null : Label;
        var at = _label;
        // A MIDI track's clips have their names on top: the knob's name goes under them.
        float top = Midi.MidiStore.TrackOf(lane) is null ? 0 : Midi.MidiLane.Header;
        (double, double)[] clips = Midi.MidiStore.TrackOf(lane) is { } midi ? [.. (studio.Midi.Track(midi)?.Clips ?? []).Select(x => (x.Start, x.Start + x.Length))] : [];
        return (c, w, h) =>
        {
            if (Overlay)
            {
                // The track shows through, darker; the names of its clips stay as they are.
                using var wash = new SKPaint { Color = Paints.Bg.WithAlpha(110) };
                c.Save();
                foreach (var (from, to) in clips) c.ClipRect(new SKRect((float)((from - start) * pps), 0, (float)((to - start) * pps), top), SKClipOperation.Difference);
                c.DrawRect(0, 0, w, h, wash);
                c.Restore();
            }
            else
            {
                c.Clear(Paints.Sunken);
                Paints.Grid(c, grid, start, pps, w, h, 1);
            }
            float Y(double v) => (float)Level(v, min, max, h);
            float X(double t) => (float)((t - start) * pps);
            using var line = new SKPaint { Color = Paints.LineStrong };
            c.DrawRect(0, (float)Math.Round(Y(def)), w, 1, line);
            float HeightOf(int choice) => (float)Math.Round(Y(choice / (double)(choices!.Count - 1)));
            for (int i = 0; i < choices?.Count; i++) c.DrawRect(0, HeightOf(i), w, 1, line);
            using var stroke = new SKPaint { Color = recording ? Paints.Record : Paints.Accent, Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, IsAntialias = true };
            using var path = new SKPath();
            if (points.Length == 0) { path.MoveTo(0, Y(def)); path.LineTo(w, Y(def)); }
            else
            {
                path.MoveTo(begins ? 0 : X(points[0].Time), Y(points[0].Value));
                for (int i = begins ? 0 : 1; i < points.Length; i++)
                {
                    path.LineTo(X(points[i].Time), Y(i > 0 && points[i - 1].Hold ? points[i - 1].Value : points[i].Value));
                    path.LineTo(X(points[i].Time), Y(points[i].Value));
                }
                if (ends) path.LineTo(w, Y(points[^1].Value));
            }
            c.DrawPath(path, stroke);
            using var dot = new SKPaint { Color = Paints.Accent, IsAntialias = true };
            for (int i = 0; i < points.Length && !recording; i++)
            {
                var pt = points[i];
                float x = X(pt.Time);
                if (x < -8 || x > w + 8) continue;
                // A recorded curve's points lie close together: small, or they hide the line.
                bool close = i > 0 && x - X(points[i - 1].Time) is > 0 and < 10 || i < points.Length - 1 && X(points[i + 1].Time) - x is > 0 and < 10;
                float r = close ? 2 : 4;
                bool own = picked.Contains(i);
                if (own) r += 1.5f;
                dot.Color = own ? Paints.Ink : Paints.Accent;
                if (pt.Hold) c.DrawRect(x - r, Y(pt.Value) - r, 2 * r, 2 * r, dot);
                else c.DrawCircle(x, Y(pt.Value), r, dot);
            }
            if (name is not null)
            {
                using var ink = new SKPaint { Color = Paints.Sk(recording ? Look.RecordText : Look.AccentText), IsAntialias = true };
                using var behind = new SKPaint { Color = Paints.Bg.WithAlpha(170) };
                c.DrawRect(4, top + 3, Paints.Text.MeasureText(name) + 8, 16, behind);
                c.DrawText(name, 8, top + 15, Paints.Text, ink);
            }
            // Each choice's name on its line, when there is room for them all.
            for (int i = 0; i < choices?.Count && Y(0) - Y(1) >= 14 * (choices.Count - 1); i++)
            {
                using var ink = new SKPaint { Color = Paints.Muted, IsAntialias = true };
                using var behind = new SKPaint { Color = Paints.Bg.WithAlpha(170) };
                float wide = Paints.Small.MeasureText(choices[i]) + 8, y = Math.Clamp(HeightOf(i) - 7, 0, Math.Max(0, h - 14));
                c.DrawRect(w - wide - 2, y, wide, 14, behind);
                c.DrawText(choices[i], w - wide + 2, y + 11, Paints.Small, ink);
            }
            using var value = new SKPaint { Color = Paints.Ink };
            foreach (var (t, v) in values)
            {
                float x = X(t);
                if (x < -2 || x > w + 2) continue;
                c.DrawRect((float)Math.Round(x) - 1, (float)Math.Round(Y(v)) - 1, 3, 3, value);
            }
            if (band is { } b)
            {
                using var over = new SKPaint { Color = Paints.Ink.WithAlpha(40) };
                c.DrawRect((float)Math.Min(b.From, b.To), 0, (float)Math.Abs(b.To - b.From), h, over);
            }
            if (label is not null && at is { } point)
            {
                // Beside the point, over it when there is room; at the right edge on its other side.
                float wide = Paints.Text.MeasureText(label) + 10, x = X(point.Time) + 9, y = Math.Clamp(Y(point.Value) - 19, 1, Math.Max(1, h - 17));
                if (x + wide > w - 2) x = Math.Max(2, X(point.Time) - 9 - wide);
                using var box = new SKPaint { Color = Paints.Bg.WithAlpha(235) };
                using var edge = new SKPaint { Color = Paints.LineStrong, Style = SKPaintStyle.Stroke, StrokeWidth = 1 };
                using var words = new SKPaint { Color = Paints.Ink, IsAntialias = true };
                c.DrawRect(x, y, wide, 16, box);
                c.DrawRect(x + 0.5f, y + 0.5f, wide - 1, 15, edge);
                c.DrawText(label, x + 5, y + 12, Paints.Text, words);
            }
        };
    }

    private (double Time, double Value) At(Point p, double min, double max)
    {
        double h = Bounds.Height;
        double value = Math.Clamp(min + (h - 6 - p.Y) / (h - 12 - Names(h)) * (max - min), min, max);
        // One of several choices: nothing lies between two of them.
        if (Native is { Choices: not null } list) value = list.Normalized(list.Value(value));
        return (Math.Clamp(editing.SnapTime(view.Time(p.X)), 0, view.Duration), value);
    }

    /// <summary>Room the curve leaves on top for the names of a MIDI track's clips (a low row has none to spare).</summary>
    private double Names(double h) => Midi.MidiStore.TrackOf(lane) is not null && h >= 48 ? Midi.MidiLane.Header : 0;

    private double Level(double value, double min, double max, double h) => h - 6 - (value - min) / (max - min) * (h - 12 - Names(h));

    /// <summary>Where a point is drawn.</summary>
    private Point Spot(AutomationPoint p, double min, double max) => new(view.X(p.Time), Level(p.Value, min, max, Bounds.Height));

    private int PointAt(IReadOnlyList<AutomationPoint> points, Point at, double min, double max)
    {
        double h = Bounds.Height;
        for (int i = FirstAt(points, view.Time(at.X - 7)); i < points.Count && view.X(points[i].Time) <= at.X + 7; i++)
            if (Math.Abs(view.X(points[i].Time) - at.X) <= 6 && Math.Abs(Level(points[i].Value, min, max, h) - at.Y) <= 6) return i;
        return -1;
    }

    /// <summary>The first point at a time or after it (they are in time order); how many there are, when there is none.</summary>
    private static int FirstAt(IReadOnlyList<AutomationPoint> points, double time)
    {
        int low = 0, high = points.Count;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (points[middle].Time < time) low = middle + 1; else high = middle;
        }
        return low;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (studio.Project is null || !target.Shows) return;
        var loaded = AutomationFile.Load(FilePath);
        var (points, _, min, max, _) = Curve(loaded);
        var at = e.GetPosition(this);
        int hit = PointAt(points, at, min, max);
        var props = e.GetCurrentPoint(this).Properties;
        e.Handled = true;
        if (props.IsRightButtonPressed)
        {
            Menu(points, hit).Open(this);
            return;
        }
        if (!props.IsLeftButtonPressed) return;
        if (e.ClickCount != 2) e.Pointer.Capture(this);
        Press(at, e.ClickCount, e.KeyModifiers.HasFlag(KeyModifiers.Shift), e.KeyModifiers.HasFlag(KeyModifiers.Control));
    }

    /// <summary>The point pressed on and not moved yet: let go like that, it is deleted (as in Live). And the one a click just deleted.</summary>
    private Point? _pressed;
    private AutomationPoint? _clicked;

    /// <summary>
    /// The left button goes down: on a point, it is picked up (or, on a double-click, holds its value until the next one or no longer);
    /// elsewhere a point is made.
    /// </summary>
    internal void Press(Point at, int clicks, bool draw = false, bool pick = false)
    {
        _move = null;
        _band = null;
        var loaded = AutomationFile.Load(FilePath);
        var (points, _, min, max, _) = Curve(loaded);
        var clicked = _clicked;
        _clicked = null;
        _pressed = null;
        // The first click of a double-click deleted the point: it comes back.
        if (clicks == 2 && clicked is { } back) points.Insert(points.FindLastIndex(pt => pt.Time < back.Time) + 1, back);
        int hit = clicks == 2 && clicked is { } known ? points.IndexOf(known) : PointAt(points, at, min, max);
        if (clicks == 2 && hit >= 0) { points[hit] = points[hit] with { Hold = !points[hit].Hold }; Save(points); return; }
        if (hit >= 0)
        {
            _drag = hit;
            _drawing = false;
            _dragFile = loaded;
            _pressed = clicks == 1 ? at : null;
            // One of several selected points takes them all along; any other moves alone.
            var spot = Spot(points[hit], min, max);
            var all = Picked(points);
            _move = (points, all.Contains(hit) ? all : [hit], all.Contains(hit), at, spot, spot, false);
            return;
        }
        if (pick) { _band = (at.X, at.X); return; }
        editing.PickedPoints = null;
        var (t, v) = At(at, min, max);
        points.RemoveAll(pt => Math.Abs(pt.Time - t) < 1e-6);
        // Inserted in time order, after any point at the same time (a stable order: points that share
        // a time, a vertical step, keep the order they were made in).
        int insert = points.FindLastIndex(pt => pt.Time <= t) + 1;
        // From one choice a slide would pass through those between: it stays until the next point.
        points.Insert(insert, new AutomationPoint(t, v, Hold: Native is { Choices: not null }));
        _drag = insert;
        _drawing = draw;
        _dragFile = loaded;
        _move = (points, [insert], false, at, at, at, true);
        _label = points[insert];
        Save(points);
    }

    /// <summary>What the lane's head adds to this menu: its clears.</summary>
    public Func<IEnumerable<Control>>? More { get; set; }

    /// <summary>
    /// Right-click: on a point, type its value or delete it; anywhere, copy this curve or paste what was copied (see
    /// <see cref="Paste"/>), and clear envelopes.
    /// </summary>
    internal ContextMenu Menu(List<AutomationPoint> points, int hit)
    {
        var items = new List<Control>();
        if (hit >= 0)
        {
            var point = points[hit];
            var edit = new MenuItem { Header = "Edit value…" };
            edit.Click += async (_, _) =>
            {
                if (TopLevel.GetTopLevel(this) is not Window owner || await Prompt.Ask(owner, "Value of this point", TextOf(point.Value)) is not { } typed) return;
                SetValue(point, typed);
            };
            var delete = new MenuItem { Header = "Delete point" };
            delete.Click += (_, _) => Save([.. Curve(AutomationFile.Shared(FilePath)).Points.Where(x => x != point)]);
            var hold = new MenuItem { Header = "Hold value until the next point", ToggleType = MenuItemToggleType.CheckBox, IsChecked = point.Hold };
            hold.Click += (_, _) => Save([.. Curve(AutomationFile.Shared(FilePath)).Points.Select(x => x == point ? x with { Hold = !x.Hold } : x)]);
            items.AddRange([edit, hold, delete, new Separator()]);
        }
        var copy = new MenuItem { Header = $"Copy this curve ({Count(points.Count)})", IsEnabled = points.Count > 0 };
        copy.Click += (_, _) => studio.Say(CopyCurve(), info: true);
        // Names as text: an underscore in one is no access key.
        var paste = new MenuItem { Header = new TextBlock { Text = PasteText }, IsEnabled = CopiedLast.Curves is not null };
        paste.Click += (_, _) => studio.Say(PasteAsked?.Invoke() ?? "", info: true);
        items.AddRange([copy, paste]);
        if (More?.Invoke().ToList() is { Count: > 0 } more) { items.Add(new Separator()); items.AddRange(more); }
        return new ContextMenu { Classes = { "compact" }, ItemsSource = items };
    }

    // ---- Copy and paste ---------------------------------------------------------------------------

    /// <summary>What was copied is to be pasted on this track: the timeline does it, and says what happened.</summary>
    public Func<string>? PasteAsked { get; init; }

    private static string PasteText => CopiedLast.Curves switch
    {
        null => "Paste a curve here",
        { What: CopyOf.Points, Copy: var points } => $"Paste {Count(points.Curves[0].Piece.Own.Count())} at the playhead",
        { What: CopyOf.Track, Name: var track } => $"Paste all automation of {track}",
        { Name: var curve } => $"Paste {curve} here",
    };

    private static string Count(int points) => $"{points} point{(points == 1 ? "" : "s")}";

    /// <summary>The curve's name: "Kick Volume", "Kick Pro-Q 3: Band 1 Gain".</summary>
    private string NameOf(AutomationFile file) => $"{studio.NameOf(lane)} {ControlName(file)}";
    private string ControlName(AutomationFile file) => target.DeviceKey is not { } key ? target.Parameter.ToString()
        : file.Devices.GetValueOrDefault(lane)?.GetValueOrDefault(key)?.Label ?? target.Knobs.GetValueOrDefault(key)?.Label ?? key;

    private void Copy(CopyOf what, AutomationFile file, CurvePiece piece)
    {
        var p = studio.Project!;
        var (_, step, _, _, standing) = Curve(file);
        var curve = AutomationCopy.Curve(Chains.Read(p).Of(lane), target.DeviceKey is null ? target.Parameter : null, target.DeviceKey, piece, step, ControlName(file), standing);
        CopiedLast.Put(what, new AutomationCopy(p.OutDir, lane, [curve]), NameOf(file));
    }

    /// <summary>The whole curve copied, for the same place on another one.</summary>
    internal string CopyCurve()
    {
        if (studio.Project is null || !target.Shows) return "No curve is shown.";
        var file = AutomationFile.Shared(FilePath);
        var points = Curve(file).Points;
        if (points.Count == 0) return $"{NameOf(file)} has no automation.";
        Copy(CopyOf.Curve, file, new CurvePiece(points, 0));
        return $"Copied {NameOf(file)} ({Count(points.Count)}).";
    }

    /// <summary>The selected points as a piece of the curve, and where they begin. Null: none is selected on the curve that is shown.</summary>
    private (CurvePiece Piece, double Start)? PickedPiece(AutomationFile file)
    {
        if (studio.Project is null || !target.Shows || _drag >= 0) return null;
        var points = Curve(file).Points;
        var picked = Picked(points);
        return picked.Count == 0 ? null : (CurvePieces.Of(points, picked, editing.CellAt(points[picked.Max()].Time)), points[picked.Min()].Time);
    }

    /// <summary>The selected points copied. Null when none is, as for the two below.</summary>
    internal string? CopyPicked()
    {
        var file = AutomationFile.Shared(FilePath);
        if (PickedPiece(file) is not { Piece: var piece }) return null;
        Copy(CopyOf.Points, file, piece);
        return $"Copied {Count(piece.Own.Count())}.";
    }

    internal string? CutPicked() => CopyPicked() is null ? null : $"Cut {Count(DeletePicked())}.";

    /// <summary>The selected points once more, right after themselves.</summary>
    internal string? DuplicatePicked()
    {
        if (PickedPiece(AutomationFile.Shared(FilePath)) is not var (piece, start)) return null;
        return $"Duplicated {Count(PutIn(piece, start + piece.Next(editing.CellAt(start))))}.";
    }

    /// <summary>A piece put into the curve at a time, its points selected: one step. How many points it has.</summary>
    private int PutIn(CurvePiece piece, double at, double? step = null)
    {
        var (points, _, _, _, standing) = Curve(AutomationFile.Load(FilePath));
        studio.History.Commit();
        Save(CurvePieces.Put(points, standing, piece, at), step);
        HashSet<AutomationPoint> own = [.. piece.Own.Select(x => x with { Time = at + x.Time })];
        Pick(own);
        return own.Count;
    }

    /// <summary>
    /// Copied points go into the curve at <paramref name="playhead"/> (on the grid); a copied curve takes the place of the whole one.
    /// From a control with another range they keep their shape. One step.
    /// </summary>
    internal string Paste(CopiedLast.Automation copied, double playhead)
    {
        if (studio.Project is not { } p || !target.Shows || _drag >= 0) return "";
        var file = AutomationFile.Load(FilePath);
        var (points, _, min, max, _) = Curve(file);
        var from = copied.Copy.Curves[0];
        var piece = from.ScaledTo(min, max);
        // A curve is rounded as it was where it comes from, unless that means something else here.
        int steps = target.DeviceKey is { } key ? target.Knobs.GetValueOrDefault(key)?.Steps ?? 0 : 0;
        double? step = from.Mixer != (target.DeviceKey is null ? target.Parameter : null) ? null : steps > 0 ? AutomationFile.StepFor(steps) : from.Step;
        if (copied.What == CopyOf.Points)
        {
            int put = PutIn(piece, Math.Max(0, editing.SnapTime(playhead)), points.Count > 0 || target.Steps.ContainsKey(target.Id) ? null : step);
            return $"Pasted {Count(put)} on {NameOf(file)}.";
        }
        studio.History.Commit();
        editing.PickedPoints = null;
        // A hand on the control overrode the curve that goes, not this one.
        if (points.Count > 0) AutomationEndpoints.SetOverride(p, target.DeviceKey is { } own ? AutomationFile.DeviceKeyOf(lane, own) : AutomationFile.KeyOf(lane, target.Parameter), false);
        Save([.. piece.Points], step);
        return $"Pasted {copied.Name} onto {NameOf(file)}.";
    }

    /// <summary>These points are what the keys are for now: nothing else stays selected.</summary>
    private void Pick(HashSet<AutomationPoint> points)
    {
        editing.Select(null, null);
        studio.Midi.Selected = null;
        editing.SelectedLane = lane;
        editing.PickedPoints = new PointPick(lane, target.Id, points);
        InvalidateVisual();
    }

    private Core.Effects.NativeParameter? Native => AutomationMenu.NativeOf(Chains.Read(studio.Project!).Of(lane), target.DeviceKey);
    internal string TextOf(double value) => AutomationMenu.Text(target.Parameter, Native, target.DeviceKey is not null, value);

    /// <summary>A point's value as typed, with or without its unit.</summary>
    internal bool SetValue(AutomationPoint point, string typed)
    {
        if (AutomationMenu.Parse(target.Parameter, Native, target.DeviceKey is not null, typed) is not { } value) { studio.Say($"\"{typed}\" is not a value here.", info: true); return false; }
        var points = Curve(AutomationFile.Shared(FilePath)).Points;
        int at = points.IndexOf(point);
        if (at < 0) return false;
        points[at] = point with { Value = value };
        Save(points);
        return true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        Drag(e.GetPosition(this), e.KeyModifiers.HasFlag(KeyModifiers.Shift));
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_drag < 0) Point(null);
    }

    private void Point(AutomationPoint? point)
    {
        if (_label == point) return;
        _label = point;
        InvalidateVisual();
    }

    /// <summary>The selected points of the shown curve deleted, as one step; how many.</summary>
    internal int DeletePicked()
    {
        if (studio.Project is null || !target.Shows || _drag >= 0) return 0;
        var points = Curve(AutomationFile.Load(FilePath)).Points;
        var picked = Picked(points);
        if (picked.Count == 0) return 0;
        studio.History.Commit();
        editing.PickedPoints = null;
        _label = null;
        Save([.. points.Where((_, i) => !picked.Contains(i))]);
        return picked.Count;
    }

    /// <summary>The pointer moved: a point in the hand goes with it, <paramref name="fine"/> (Shift) a tenth as far; else the point under it shows its value.</summary>
    internal void Drag(Point at, bool fine = false)
    {
        if (studio.Project is null) return;
        if (_band is { } b) { _band = (b.From, at.X); InvalidateVisual(); return; }
        if (_drag < 0)
        {
            var (now, _, low, high, _) = Shown(Held());
            int over = target.Shows ? PointAt(now, at, low, high) : -1;
            Point(over < 0 ? null : now[over]);
            return;
        }
        // A hand that shakes a little while it clicks does not move the point.
        if (_pressed is { } from && Math.Abs(at.X - from.X) <= 3 && Math.Abs(at.Y - from.Y) <= 3) return;
        // The move is a step of its own: what was changed before it is settled first.
        if (_pressed is not null) studio.History.Commit();
        _pressed = null;
        var (points, _, min, max, _) = Curve(_dragFile ?? AutomationFile.Shared(FilePath));
        if (_drawing)
        {
            var (t, v) = At(at, min, max);
            points.RemoveAll(pt => Math.Abs(pt.Time - t) < 1e-6);
            var drawn = new AutomationPoint(t, v, Hold: Native is { Choices: not null });
            points.Add(drawn);
            _label = drawn;
            Save(points);
            PointHeld?.Invoke(_dragFile!, t);
            return;
        }
        if (_move is not { } m || _drag >= m.Points.Count) return;
        m.Now += (at - m.Hand) * (fine ? PointEdits.Fine : 1);
        m.Hand = at;
        _move = m;
        var held = m.Points[_drag];
        var (time, wanted) = At(m.Now, min, max);
        // Straight up or down, a point keeps its time, on the grid or off it.
        if (!m.New && Math.Abs(m.Now.X - m.Start.X) <= 3) time = held.Time;
        // As in Live: points move between their neighbours and never past them, so points sharing a
        // time (a vertical step) keep their order instead of swapping on every move.
        var next = PointEdits.Move(m.Points, m.Moved, time - held.Time, wanted - held.Value, min, max, view.Duration);
        if (m.Picked) editing.PickedPoints = new PointPick(lane, target.Id, [.. m.Moved.Select(i => next[i])]);
        _label = next[_drag];
        Save(next);
        PointHeld?.Invoke(_dragFile!, next[_drag].Time);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        Release();
        e.Pointer.Capture(null);
    }

    internal void Release()
    {
        if (_band is { } band)
        {
            _band = null;
            var there = PointEdits.Between(Curve(AutomationFile.Shared(FilePath)).Points, view.Time(band.From), view.Time(band.To));
            if (Math.Abs(band.To - band.From) < 4 || there.Count == 0) { editing.PickedPoints = null; InvalidateVisual(); return; }
            Pick(there);
            studio.Say($"{there.Count} automation point{(there.Count == 1 ? "" : "s")} selected.", info: true);
            return;
        }
        if (_pressed is null || _drag < 0) { EndDrag(); return; }
        (_pressed, int at) = (null, _drag);
        (_drag, _dragFile, _move, _label) = (-1, null, null, null);
        var points = Curve(AutomationFile.Shared(FilePath)).Points;
        if (at >= points.Count) return;
        _clicked = points[at];
        points.RemoveAt(at);
        Save(points);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        _pressed = null;
        EndDrag();
        base.OnPointerCaptureLost(e);
    }
}
