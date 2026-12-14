using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace HSAssist.Desktop.Timeline;

/// <summary>
/// A Live-style number box (a track's volume or pan, a clip's gain): drag up or down to change it,
/// as in Live the pointer hides while dragging and the value follows the mouse's own movement (it
/// never runs into the screen's edge), then the pointer comes back where it was; Shift is finer;
/// double-click for its default. Changed fires while dragging, Committed on release.
/// </summary>
public sealed class DragBox : Control
{
    private readonly Func<double, string> _format;
    private readonly double _min, _max, _default, _perPixel;
    private readonly IBrush _fill;
    private double _value, _downValue, _exact;
    private PixelPoint? _origin;
    private bool _moved;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);
    private static readonly Cursor Hidden = new(StandardCursorType.None), Drag = new(StandardCursorType.SizeNorthSouth);

    public DragBox(double value, double min, double max, double @default, double perPixel, Func<double, string> format, IBrush fill, string tip)
    {
        _min = min; _max = max; _default = @default; _perPixel = perPixel; _format = format; _fill = fill;
        _value = Math.Clamp(value, min, max);
        Width = 38;
        Height = 17;
        Cursor = Drag;
        ToolTip.SetTip(this, tip);
    }

    public event Action<double>? Changed, Committed;

    /// <summary>Automation on this control (Live's dot): none, playing it, or overridden by hand (a grey dot).</summary>
    public enum Automated { None, On, Overridden }

    private Automated _automated;
    public Automated Automation { get => _automated; set { _automated = value; InvalidateVisual(); } }

    /// <summary>The first move of an automated control: from now on the hand wins (the dot goes grey).</summary>
    public event Action? Overriding;

    private static readonly IBrush Dot = new SolidColorBrush(Color.Parse("#e0564e")), GreyDot = new SolidColorBrush(Color.Parse("#7b7b7b"));

    public double Value => _value;

    private void TakeOver()
    {
        if (_automated != Automated.On) return;
        Automation = Automated.Overridden;
        Overriding?.Invoke();
    }

    /// <summary>Shows a value set from outside (no events).</summary>
    public void Show(double value) { _value = Math.Clamp(value, _min, _max); InvalidateVisual(); }

    private void Set(double value)
    {
        value = Math.Clamp(value, _min, _max);
        if (value == _value) return;
        _value = value;
        InvalidateVisual();
        Changed?.Invoke(value);
    }

    public override void Render(DrawingContext context)
    {
        var r = new Rect(Bounds.Size);
        context.FillRectangle(IsEnabled ? _fill : Look.SunkenBrush, r, 2);
        var text = new FormattedText(_format(_value), System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(Look.Mono), 10, Brushes.Black);
        context.DrawText(text, new Point((r.Width - text.Width) / 2, (r.Height - text.Height) / 2));
        if (_automated != Automated.None)
            context.DrawEllipse(_automated == Automated.On ? Dot : GreyDot, new Pen(Brushes.Black, 0.8), new Point(4, 4), 2.6, 2.6);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        if (e.ClickCount == 2) { TakeOver(); Set(_default); Committed?.Invoke(_value); return; }
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        _origin = top.PointToScreen(e.GetPosition(top));
        _downValue = _exact = _value;
        _moved = false;
        e.Pointer.Capture(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (_origin is not { } origin || TopLevel.GetTopLevel(this) is not { } top) return;
        var now = top.PointToScreen(e.GetPosition(top));
        int dy = origin.Y - now.Y;
        if (dy == 0) return;
        if (!_moved) { _moved = true; Cursor = Hidden; TakeOver(); }
        // Live's feel: about 200 px for a box's whole range, Shift a fifth of that; the pointer is put
        // back each time, so only the mouse's movement counts and the screen's edge never stops it.
        double step = _perPixel * (e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 0.2 : 1);
        _exact = Math.Clamp(_exact + dy * step, _min, _max);
        Set(_exact);
        if (OperatingSystem.IsWindows()) SetCursorPos(origin.X, origin.Y);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_origin is not { } origin) return;
        _origin = null;
        e.Pointer.Capture(null);
        Cursor = Drag;
        if (OperatingSystem.IsWindows()) SetCursorPos(origin.X, origin.Y);
        if (_value != _downValue) Committed?.Invoke(_value);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        if (_origin is null) return;
        _origin = null;
        Cursor = Drag;
        if (_value != _downValue) Committed?.Invoke(_value);
    }

    // ---- Volume and pan, as Live shows them --------------------------------------------------

    /// <summary>Below this a volume box reads -inf (silent).</summary>
    public const double Floor = -70;

    /// <summary>A fader position (gain = its square; √2 is +6 dB) as dB, and back.</summary>
    public static double DbOf(double level) => level <= 0 ? Floor : Math.Max(Floor, 40 * Math.Log10(level));
    public static double LevelOf(double db) => db <= Floor ? 0 : Math.Pow(10, db / 40);

    public static string Db(double db) => db <= Floor ? "-inf" : db > -10 ? db.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) : db.ToString("0", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Pan in Live's units (-50..50): C, 14L, 30R.</summary>
    public static string Pan(double v) => Math.Round(v) switch { 0 => "C", < 0 => $"{-Math.Round(v)}L", _ => $"{Math.Round(v)}R" };

    public static readonly IBrush VolumeFill = new SolidColorBrush(Color.Parse("#3fb5b0")), PanFill = new SolidColorBrush(Color.Parse("#9aa4ad"));
}

/// <summary>
/// A track's level meter (the right edge of its head, as in Live): the peak since the last status,
/// falling back slowly, with a short peak hold; green, then yellow from -12 dB, red from -1 dB.
/// </summary>
public sealed class MiniMeter : Control
{
    private double _level, _hold;
    private DateTime _holdAt;
    private static readonly IBrush Green = new SolidColorBrush(Color.Parse("#5fbf6a")), Yellow = new SolidColorBrush(Color.Parse("#e0c650")), Red = new SolidColorBrush(Color.Parse("#e0564e"));

    public MiniMeter() { Width = 6; IsHitTestVisible = false; }

    private static double Fraction(double linear) => linear <= 0 ? 0 : Math.Clamp((20 * Math.Log10(linear) + 60) / 66, 0, 1);   // -60..+6 dB

    /// <summary>A new peak (linear) from a status: the meter jumps up to it at once.</summary>
    public void Push(double peak)
    {
        double f = Fraction(peak);
        if (f <= _level && f < _hold) return;
        if (f > _level) _level = f;
        if (f >= _hold) { _hold = f; _holdAt = DateTime.UtcNow; }
        InvalidateVisual();
    }

    /// <summary>
    /// Every display frame (<paramref name="seconds"/> since the last): the bar falls smoothly at about
    /// 30 dB a second, and the peak line after it has held 1.2 s.
    /// </summary>
    public void Tick(double seconds)
    {
        if (Quiet) return;
        double fall = seconds * 30 / 66;
        _level = Math.Max(0, _level - fall);
        if ((DateTime.UtcNow - _holdAt).TotalSeconds > 1.2) _hold = Math.Max(_level, _hold - fall);
        if (_hold < 0.01) _hold = 0;
        InvalidateVisual();
    }

    public bool Quiet => _level <= 0 && _hold <= 0;

    public override void Render(DrawingContext context)
    {
        var r = new Rect(Bounds.Size);
        context.FillRectangle(Look.SunkenBrush, r);
        if (_level > 0)
        {
            double h = r.Height * _level, top = r.Height - h;
            double yellowAt = r.Height * (1 - Fraction(Math.Pow(10, -12 / 20.0))), redAt = r.Height * (1 - Fraction(Math.Pow(10, -1 / 20.0)));
            context.FillRectangle(Green, new Rect(0, Math.Max(top, yellowAt), r.Width, r.Height - Math.Max(top, yellowAt)));
            if (top < yellowAt) context.FillRectangle(Yellow, new Rect(0, Math.Max(top, redAt), r.Width, yellowAt - Math.Max(top, redAt)));
            if (top < redAt) context.FillRectangle(Red, new Rect(0, top, r.Width, redAt - top));
        }
        if (_hold > 0.02)
        {
            double y = r.Height * (1 - _hold);
            context.FillRectangle(_hold > Fraction(Math.Pow(10, -1 / 20.0)) ? Red : Look.InkBrush, new Rect(0, y, r.Width, 1));
        }
    }
}

/// <summary>Live's clip colour palette, for a track's colour (right-click the head, or click its colour strip).</summary>
public static class Swatches
{
    public static readonly string[][] Rows =
    [
        ["#FF94A6", "#FFA529", "#CC9927", "#F7F47C", "#BFFB00", "#1AFF2F", "#25FFA8", "#5CFFE8", "#8BC5FF", "#5480E4", "#92A7FF", "#D86CE4", "#E553A0", "#FFFFFF"],
        ["#FF3636", "#F66C03", "#99724B", "#FFF034", "#87FF67", "#3DC300", "#00BFAF", "#19E9FF", "#10A4EE", "#007DC0", "#886CE4", "#B677C6", "#FF39D4", "#D0D0D0"],
        ["#E2675A", "#FFA374", "#D3AD71", "#EDFFAE", "#D2E498", "#BAD074", "#9BC48D", "#D4FDE1", "#CDF1F8", "#B9C1E3", "#CDBBE4", "#AE98E5", "#E5DCE1", "#A9A9A9"],
        ["#C6928B", "#B78256", "#99836A", "#BFBA69", "#A6BE00", "#7DB04D", "#88C2BA", "#9BB3C4", "#85A5C2", "#8393CC", "#A595B5", "#BF9FBE", "#BC7196", "#7B7B7B"],
        ["#AF3333", "#A95131", "#724F41", "#DBC300", "#85961F", "#539F31", "#0A9C8E", "#236384", "#1A2F96", "#2F52A2", "#624BAD", "#A34BAD", "#CC2E6E", "#3C3C3C"],
    ];

    /// <summary>A flyout of swatches; <paramref name="pick"/> gets #RRGGBB, or null for the lane type's own colour.</summary>
    public static Flyout Picker(Action<string?> pick)
    {
        var flyout = new Flyout { Placement = PlacementMode.RightEdgeAlignedTop };
        var grid = new StackPanel { Spacing = 2 };
        foreach (var row in Rows)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            foreach (string hex in row)
            {
                var swatch = new Button { Width = 18, Height = 18, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), Background = new SolidColorBrush(Color.Parse(hex)), BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(2) };
                swatch.Click += (_, _) => { flyout.Hide(); pick(hex); };
                line.Children.Add(swatch);
            }
            grid.Children.Add(line);
        }
        var reset = new Button { Content = "The lane type's colour", FontSize = 11, Margin = new Thickness(0, 4, 0, 0) };
        reset.Click += (_, _) => { flyout.Hide(); pick(null); };
        grid.Children.Add(reset);
        flyout.Content = grid;
        return flyout;
    }
}

/// <summary>
/// Track heights (Alt+wheel over a track, or drag the bottom edge of its head), kept per project in
/// view.json next to its refine.json (not an edit: not in the undo history).
/// </summary>
public sealed class RowHeights
{
    public const double Min = 28, Max = 260;
    private readonly string? _path;
    private readonly Dictionary<string, double> _heights = new(StringComparer.OrdinalIgnoreCase);

    public RowHeights(string? projectFolder)
    {
        if (projectFolder is null) return;
        _path = Path.Combine(projectFolder, "view.json");
        try
        {
            if (File.Exists(_path) && JsonSerializer.Deserialize<ViewFile>(File.ReadAllText(_path)) is { Heights: { } saved })
                foreach (var (k, v) in saved) _heights[k] = Math.Clamp(v, Min, Max);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
    }

    private sealed record ViewFile(Dictionary<string, double>? Heights);

    public double Of(string key, double fallback) => _heights.TryGetValue(key, out double h) ? h : fallback;

    public double Set(string key, double height)
    {
        height = Math.Round(Math.Clamp(height, Min, Max));
        _heights[key] = height;
        return height;
    }

    public void Save()
    {
        if (_path is null) return;
        try { File.WriteAllText(_path, JsonSerializer.Serialize(new ViewFile(new(_heights)))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
