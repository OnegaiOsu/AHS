using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace HSAssist.Desktop.Timeline;

/// <summary>
/// A compact volume control for a track head (as in Live's header): a thin bar with its dB value.
/// Drag sideways to set it (Shift for fine steps), double-click for its default. Value is the slider
/// position (0..1); the gain is its square, so the dB shown is 40·log10(value).
/// </summary>
public sealed class MiniFader : Control
{
    private readonly double _default;
    private double _value;
    private Point? _down;
    private double _downValue;

    public MiniFader(double value, double fallback)
    {
        _value = Math.Clamp(value, 0, 1);
        _default = fallback;
        Height = 16;
        MinWidth = 60;
        Cursor = new Cursor(StandardCursorType.SizeWestEast);
        ToolTip.SetTip(this, "Volume: drag sideways (Shift: fine), double-click for full");
    }

    /// <summary>While dragging and on release.</summary>
    public event Action<double>? ValueChanged;

    public double Value
    {
        get => _value;
        set { _value = Math.Clamp(value, 0, 1); InvalidateVisual(); }
    }

    public static string Db(double value) => value <= 0.0005 ? "-inf dB" : $"{40 * Math.Log10(value):0.0} dB";

    public override void Render(DrawingContext context)
    {
        var r = new Rect(Bounds.Size);
        context.FillRectangle(Look.SunkenBrush, r, 2);
        context.FillRectangle(Look.AccentSoftBrush, new Rect(0, 0, r.Width * _value, r.Height), 2);
        context.FillRectangle(Look.AccentBrush, new Rect(Math.Max(0, r.Width * _value - 2), 0, 2, r.Height));
        var text = new FormattedText(Db(_value), System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(Look.Mono), 10, Look.InkBrush);
        context.DrawText(text, new Point(4, (r.Height - text.Height) / 2));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2) { Value = _default; ValueChanged?.Invoke(_value); e.Handled = true; return; }
        _down = e.GetPosition(this);
        _downValue = _value;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (_down is not { } down) return;
        double scale = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 0.1 : 1;
        Value = _downValue + (e.GetPosition(this).X - down.X) / Math.Max(40, Bounds.Width) * scale;
        ValueChanged?.Invoke(_value);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_down is null) return;
        _down = null;
        e.Pointer.Capture(null);
    }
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
