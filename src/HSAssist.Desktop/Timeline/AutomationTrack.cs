using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using HSAssist.Core.Automation;
using HSAssist.Server;
using SkiaSharp;

namespace HSAssist.Desktop.Timeline;

/// <summary>What an automation lane edits: the lane's mixer parameter, or one automated plug-in parameter ("deviceId:parameterId").</summary>
public sealed class AutomationTarget
{
    public AutomationParameter Parameter { get; set; } = AutomationParameter.Volume;
    /// <summary>Null: the mixer; else a device curve's key.</summary>
    public string? DeviceKey { get; set; }

    /// <summary>A plug-in's knob turned while the lane shows its automation: its name, the value it stands at, and how many steps it has (0: it slides).</summary>
    public sealed record Knob(string Label, double Value, int Steps)
    {
        /// <summary>What a curve made for it is rounded to.</summary>
        public double Step => AutomationFile.StepFor(Steps);
    }

    /// <summary>The knobs turned so far, by key: one without a curve is shown as a line at its value.</summary>
    public Dictionary<string, Knob> Knobs { get; } = new(StringComparer.Ordinal);

    /// <summary>The curve as it is being recorded (a hand is on the knob while the song plays).</summary>
    public (string Key, List<AutomationPoint> Points)? Recording { get; set; }
}

/// <summary>
/// An automation lane under a track (A shows them): the curve on the same timeline as the hits. Click
/// adds a point (on the grid), drag moves it, Shift+drag draws, right-click deletes, double-click
/// switches a point between a step and a slide. The dots are the value each hit takes, rounded to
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
    /// <summary>The automation while a point is dragged: kept in memory, handed to the engine, written once on release.</summary>
    private AutomationFile? _dragFile;

    private string FilePath => AutomationEndpoints.PathOf(studio.Project!);

    /// <summary>The curve edited, its range and its default.</summary>
    private (List<AutomationPoint> Points, double Step, double Min, double Max, double Default) Curve(AutomationFile file)
    {
        if (target.DeviceKey is { } key)
        {
            var c = file.Devices.GetValueOrDefault(lane)?.GetValueOrDefault(key);
            var knob = target.Knobs.GetValueOrDefault(key);
            return ([.. c?.Points ?? []], c?.Step ?? knob?.Step ?? AutomationFile.DefaultDeviceStep, 0, 1, c?.Default ?? knob?.Value ?? 0.5);
        }
        var (min, max, def, step) = AutomationFile.Range(target.Parameter);
        var curve = file.Lanes.GetValueOrDefault(lane)?.GetValueOrDefault(target.Parameter);
        return ([.. curve?.Points ?? []], curve?.Step ?? step, min, max, def);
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
        if (_dragFile is not { } file) return;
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

    public void SetStep(double step)
    {
        var (points, now, _, _, _) = Curve(AutomationFile.Shared(FilePath));
        if (points.Count > 0 && Math.Abs(now - step) > 1e-9) Save(points, Math.Max(0, step));       // showing another curve's step is no edit
    }
    public void Clear() => Save([]);

    protected override Action<SKCanvas, float, float>? Paint()
    {
        if (studio.Project is not { } p) return null;
        var (points, step, min, max, def) = Curve(_dragFile ?? AutomationFile.Shared(FilePath));
        bool recording = target.Recording is { } take && take.Key == target.DeviceKey;
        if (recording) points = target.Recording!.Value.Points;
        var grid = p.Grid;
        double start = view.Start, pps = view.PxPerSec;
        var hits = p.Hits.Where(h => string.Equals(h.Instrument, lane, StringComparison.OrdinalIgnoreCase) && !h.Silent).Select(h => h.OutputTime).ToArray();
        var curve = new AutomationCurve(points, step);
        bool device = target.DeviceKey is not null;
        // Which knob it is (the box on the head is too narrow for a plug-in's and a parameter's name), and where it stands while it is turned.
        string? name = target.DeviceKey is not { } shown ? null : AutomationEndpoints.Read(p).Devices.GetValueOrDefault(lane)?.GetValueOrDefault(shown)?.Label ?? target.Knobs.GetValueOrDefault(shown)?.Label;
        if (name is not null && target.Knobs.GetValueOrDefault(target.DeviceKey!) is { } turned && (recording || points.Count == 0)) name += $"  {turned.Value * 100:0} %";
        var parameter = target.Parameter;
        return (c, w, h) =>
        {
            if (Overlay)
            {
                using var wash = new SKPaint { Color = Paints.Bg.WithAlpha(110) };
                c.DrawRect(0, 0, w, h, wash);
            }
            else
            {
                c.Clear(Paints.Sunken);
                Paints.Grid(c, grid, start, pps, w, h, 1);
            }
            float Y(double v) => (float)(h - 6 - (v - min) / (max - min) * (h - 12));
            float X(double t) => (float)((t - start) * pps);
            using var line = new SKPaint { Color = Paints.LineStrong };
            c.DrawRect(0, (float)Math.Round(Y(def)), w, 1, line);
            using var stroke = new SKPaint { Color = recording ? Paints.Record : Paints.Accent, Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, IsAntialias = true };
            using var path = new SKPath();
            if (points.Count == 0) { path.MoveTo(0, Y(def)); path.LineTo(w, Y(def)); }
            else
            {
                path.MoveTo(0, Y(points[0].Value));
                for (int i = 0; i < points.Count; i++)
                {
                    path.LineTo(X(points[i].Time), Y(i > 0 && points[i - 1].Hold ? points[i - 1].Value : points[i].Value));
                    path.LineTo(X(points[i].Time), Y(points[i].Value));
                }
                path.LineTo(w, Y(points[^1].Value));
            }
            c.DrawPath(path, stroke);
            using var dot = new SKPaint { Color = Paints.Accent, IsAntialias = true };
            for (int i = 0; i < points.Count && !recording; i++)
            {
                var pt = points[i];
                float x = X(pt.Time);
                if (x < -8 || x > w + 8) continue;
                // A recorded curve's points lie close together: small, or they hide the line.
                bool close = i > 0 && x - X(points[i - 1].Time) is > 0 and < 10 || i < points.Count - 1 && X(points[i + 1].Time) - x is > 0 and < 10;
                float r = close ? 2 : 4;
                if (pt.Hold) c.DrawRect(x - r, Y(pt.Value) - r, 2 * r, 2 * r, dot);
                else c.DrawCircle(x, Y(pt.Value), r, dot);
            }
            if (name is not null)
            {
                using var ink = new SKPaint { Color = recording ? Paints.Record : Paints.Accent, IsAntialias = true };
                using var behind = new SKPaint { Color = Paints.Bg.WithAlpha(170) };
                c.DrawRect(4, 3, Paints.Small.MeasureText(name) + 8, 15, behind);
                c.DrawText(name, 8, 14, Paints.Small, ink);
            }
            using var value = new SKPaint { Color = Paints.Flag };
            foreach (double t in hits)
            {
                float x = X(t);
                if (x < -2 || x > w + 2) continue;
                double v = device ? curve.DeviceAt(t, def) : AutomationFile.Quantise(curve.At(t, def), step, parameter);
                c.DrawRect((float)Math.Round(x) - 1, (float)Math.Round(Y(v)) - 1, 3, 3, value);
            }
        };
    }

    private (double Time, double Value) At(Point p, double min, double max)
    {
        double h = Bounds.Height;
        double value = Math.Clamp(min + (h - 6 - p.Y) / (h - 12) * (max - min), min, max);
        return (Math.Max(0, editing.SnapTime(view.Time(p.X))), value);
    }

    private int PointAt(List<AutomationPoint> points, Point at, double min, double max)
    {
        double h = Bounds.Height;
        return points.FindIndex(pt => Math.Abs(view.X(pt.Time) - at.X) <= 6 && Math.Abs(h - 6 - (pt.Value - min) / (max - min) * (h - 12) - at.Y) <= 6);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (studio.Project is null) return;
        var loaded = AutomationFile.Load(FilePath);
        var (points, _, min, max, _) = Curve(loaded);
        var at = e.GetPosition(this);
        int hit = PointAt(points, at, min, max);
        var props = e.GetCurrentPoint(this).Properties;
        e.Handled = true;
        if (props.IsRightButtonPressed)
        {
            if (hit >= 0) { points.RemoveAt(hit); Save(points); }
            else CurveMenu(points, min, max).Open(this);
            return;
        }
        if (!props.IsLeftButtonPressed) return;
        if (e.ClickCount == 2 && hit >= 0) { points[hit] = points[hit] with { Hold = !points[hit].Hold }; Save(points); return; }
        e.Pointer.Capture(this);
        if (hit >= 0) { _drag = hit; _drawing = false; _dragFile = loaded; return; }
        var (t, v) = At(at, min, max);
        points.RemoveAll(pt => Math.Abs(pt.Time - t) < 1e-6);
        // Inserted in time order, after any point at the same time (a stable order: points that share
        // a time, a vertical step, keep the order they were made in).
        int insert = points.FindLastIndex(pt => pt.Time <= t) + 1;
        points.Insert(insert, new AutomationPoint(t, v));
        _drag = insert;
        _drawing = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        _dragFile = loaded;
        Save(points);
    }

    /// <summary>A whole curve copied (any lane, any parameter): its points and the range its values were in.</summary>
    private static (List<AutomationPoint> Points, double Min, double Max, string What)? _copied;

    /// <summary>Right-click on the curve's empty space: copy this curve, or paste the copied one over it (values carried across ranges).</summary>
    private ContextMenu CurveMenu(List<AutomationPoint> points, double min, double max)
    {
        string what = target.DeviceKey ?? target.Parameter.ToString();
        var copy = new MenuItem { Header = $"Copy this curve ({points.Count} points)", IsEnabled = points.Count > 0 };
        copy.Click += (_, _) => _copied = ([.. points], min, max, $"{lane} {what}");
        var paste = new MenuItem { Header = _copied is { } c ? $"Paste {c.What} here" : "Paste a curve here", IsEnabled = _copied is not null };
        paste.Click += (_, _) =>
        {
            if (_copied is not { } from) return;
            double Map(double v) => max - min < 1e-12 || from.Max - from.Min < 1e-12 ? v : min + (v - from.Min) / (from.Max - from.Min) * (max - min);
            Save([.. from.Points.Select(pt => pt with { Value = Math.Clamp(Map(pt.Value), min, max) })]);
        };
        return new ContextMenu { ItemsSource = new[] { copy, paste } };
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (_drag < 0 || studio.Project is null) return;
        var (points, _, min, max, _) = Curve(_dragFile ?? AutomationFile.Shared(FilePath));
        var (t, v) = At(e.GetPosition(this), min, max);
        if (_drawing) { points.RemoveAll(pt => Math.Abs(pt.Time - t) < 1e-6); points.Add(new AutomationPoint(t, v)); Save(points); return; }
        if (_drag >= points.Count) return;
        // As in Live: a point moves between its neighbours and never past them, so points sharing a
        // time (a vertical step) keep their order instead of swapping on every move.
        double earliest = _drag > 0 ? points[_drag - 1].Time : 0;
        double latest = _drag < points.Count - 1 ? points[_drag + 1].Time : double.MaxValue;
        points[_drag] = points[_drag] with { Time = Math.Clamp(t, earliest, latest), Value = v };
        Save(points);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        EndDrag();
        e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        EndDrag();
        base.OnPointerCaptureLost(e);
    }

    /// <summary>The automation lane's head: what it edits (Mixer volume, pan or pitch, or an automated plug-in parameter), the step, Clear.</summary>
    /// <summary>The automation's controls on one line for a lane head (parameter, step, Clear), with the curve drawn over the lane.</summary>
    public static Control Controls(Studio studio, string lane, AutomationTarget target, AutomationTrack track)
    {
        var head = (Border)Head(studio, lane, target, track, SKColors.Transparent);
        var stack = (StackPanel)((DockPanel)head.Child!).Children[1];
        var which = (ComboBox)stack.Children[0];
        var line = (StackPanel)stack.Children[1];
        var step = line.Children[1];
        var clear = line.Children[2];
        stack.Children.Clear();
        line.Children.Clear();
        which.Width = 112;
        which.Height = 20;
        ((Control)step).Width = 30;
        ((Control)step).MinWidth = 0;
        ((Control)clear).MinWidth = 0;
        if (clear is Button b) { b.Padding = new Thickness(4, 0); b.Content = "Clear"; }
        ToolTip.SetTip(which, "Automation (A)");
        return new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, Height = 20, Children = { which, step, clear } };
    }

    public static Control Head(Studio studio, string lane, AutomationTarget target, AutomationTrack track, SKColor colour)
    {
        var p = studio.Project!;
        var file = AutomationEndpoints.Read(p);
        var deviceCurves = file.Devices.GetValueOrDefault(lane)?.ToList() ?? [];
        var choices = new List<(string Label, AutomationParameter? Parameter, string? Key)>();
        foreach (var x in Enum.GetValues<AutomationParameter>())
            choices.Add(($"Mixer: {x}{(file.Lanes.GetValueOrDefault(lane)?.ContainsKey(x) == true ? " •" : "")}", x, null));
        foreach (var (key, curve) in deviceCurves) choices.Add(($"{curve.Label} •", null, key));
        foreach (var (key, knob) in target.Knobs)
            if (!deviceCurves.Any(c => c.Key == key)) choices.Add((knob.Label, null, key));
        var which = new ComboBox { ItemsSource = choices.Select(c => c.Label).ToList(), Classes = { "compact" }, HorizontalAlignment = HorizontalAlignment.Stretch, Height = 22 };
        which.SelectedIndex = Math.Max(0, choices.FindIndex(c => target.DeviceKey is { } k ? c.Key == k : c.Parameter == target.Parameter));
        var step = new NumericUpDown { Minimum = 0, Maximum = 100, FormatString = "0.###", Width = 70, Classes = { "compact" }, MinHeight = 0, Height = 20, ShowButtonSpinner = false };
        void ShowStep()
        {
            var f = AutomationEndpoints.Read(p);
            step.Value = (decimal)(target.DeviceKey is { } k ? f.Devices.GetValueOrDefault(lane)?.GetValueOrDefault(k)?.Step ?? target.Knobs.GetValueOrDefault(k)?.Step ?? AutomationFile.DefaultDeviceStep
                : f.Lanes.GetValueOrDefault(lane)?.GetValueOrDefault(target.Parameter)?.Step ?? AutomationFile.Range(target.Parameter).Step);
            step.Increment = target.DeviceKey is not null ? 0.025m : target.Parameter == AutomationParameter.Volume ? 5 : target.Parameter == AutomationParameter.Pan ? 0.25m : 1;
        }
        ShowStep();
        which.SelectionChanged += (_, _) =>
        {
            var c = choices[Math.Max(0, which.SelectedIndex)];
            target.DeviceKey = c.Key;
            if (c.Parameter is { } x) target.Parameter = x;
            ShowStep();
            track.InvalidateVisual();
        };
        step.ValueChanged += (_, _) => track.SetStep((double)(step.Value ?? 0));
        ToolTip.SetTip(step, "Step");
        var clear = new Button { Content = "Clear", FontSize = 11, Padding = new Thickness(6, 0), Height = 20, MinHeight = 0 };
        clear.Click += (_, _) => track.Clear();
        return new Border
        {
            Background = Look.SurfaceBrush, BorderBrush = Look.LineBrush, BorderThickness = new Thickness(0, 0, 1, 1), ClipToBounds = true,
            Child = new DockPanel
            {
                Children =
                {
                    new Border { Width = 4, Background = new SolidColorBrush(Color.FromArgb(120, colour.Red, colour.Green, colour.Blue)), [DockPanel.DockProperty] = Dock.Left },
                    new StackPanel
                    {
                        Margin = new Thickness(8, 4, 8, 4), Spacing = 4, VerticalAlignment = VerticalAlignment.Top,
                        Children = { which, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { new TextBlock { Text = "step", FontSize = 11, Foreground = Look.MutedBrush, VerticalAlignment = VerticalAlignment.Center }, step, clear } } },
                    },
                },
            },
        };
    }
}
