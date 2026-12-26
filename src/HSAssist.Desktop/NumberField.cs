using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using HSAssist.Desktop.Timeline;

namespace HSAssist.Desktop;

/// <summary>
/// A number in a form box, with its unit: drag up or down to change it (Shift: finer), the wheel or the arrow keys
/// for a step, click to type one (Enter keeps it, Esc does not). Changed fires while dragging, Committed at the end.
/// </summary>
public sealed partial class NumberField : Decorator
{
    private readonly double _min, _max, _step, _fine;
    private readonly Func<double, string> _format;
    private readonly TextBox _typed;
    private double _value, _down, _exact;
    private string? _text;
    private bool _faint, _moved;
    private PixelPoint? _origin;
    private static readonly Cursor Hidden = new(StandardCursorType.None), UpDown = new(StandardCursorType.SizeNorthSouth);

    public NumberField(string name, double value, double min, double max, double step, double fine, Func<double, string> format, string tip)
    {
        (_min, _max, _step, _fine, _format) = (min, max, step, fine, format);
        _value = Math.Clamp(value, min, max);
        Height = 20;
        MinWidth = 36;
        Focusable = true;
        Cursor = UpDown;
        ToolTip.SetTip(this, tip);
        Avalonia.Automation.AutomationProperties.SetName(this, name);
        _typed = new TextBox { Classes = { "compact" }, FontSize = TextSize.Small, IsVisible = false, MinWidth = 0 };
        _typed.KeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Enter or Key.Escape)) return;
            e.Handled = true;
            Typed(keep: e.Key == Key.Enter);
            Focus();
        };
        _typed.LostFocus += (_, _) => Typed(keep: true);
        Child = _typed;
    }

    public event Action<double>? Changed, Committed;
    public double Value => _value;
    /// <summary>During an event: the number was typed, not dragged or stepped to.</summary>
    public bool IsTyped { get; private set; }
    /// <summary>A bar behind the number: how far along its range the value is.</summary>
    public bool Bar { get; init; }
    /// <summary>What typing starts from (null: the number without its unit).</summary>
    public Func<double, string>? Plain { get; init; }

    /// <summary>Shows a value set from outside (no events). <paramref name="text"/>: shown for it, such as a range; <paramref name="faint"/>: it stands for what comes next.</summary>
    public void Show(double value, string? text = null, bool faint = false)
    {
        (_value, _text, _faint) = (Math.Clamp(value, _min, _max), text, faint);
        InvalidateVisual();
    }

    /// <summary>The text shown now (the checks).</summary>
    public string Text => _text ?? _format(_value);

    private bool Set(double value)
    {
        value = Math.Clamp(value, _min, _max);
        if (value == _value) return false;
        (_value, _text) = (value, null);
        InvalidateVisual();
        return true;
    }

    private void Step(double by) { if (Set(Math.Round((_value + by) / _fine) * _fine)) { Changed?.Invoke(_value); Committed?.Invoke(_value); } }

    /// <summary>Opens the box for typing.</summary>
    public void Edit()
    {
        _typed.Text = Plain?.Invoke(_value) ?? NumberIn().Match(_format(_value)).Value;
        _typed.IsVisible = true;
        // After the click that opened it: the press gives the focus to this control.
        Dispatcher.UIThread.Post(() => { _typed.Focus(); _typed.SelectAll(); });
    }

    [GeneratedRegex(@"-?\d+([.,]\d+)?")] private static partial Regex NumberIn();

    internal void Typed(bool keep, string? text = null)
    {
        if (!_typed.IsVisible) return;
        _typed.IsVisible = false;
        if (!keep || NumberIn().Match(text ?? _typed.Text ?? "") is not { Success: true } m || !double.TryParse(m.Value.Replace(',', '.'), CultureInfo.InvariantCulture, out double v)) return;
        // A range ("64–100") typed over with one of its ends is a change too.
        bool range = _text is not null && !_faint;
        if (!Set(v) && !range) return;
        IsTyped = true;
        (_text, v) = (null, _value);
        Changed?.Invoke(v);
        Committed?.Invoke(v);
        IsTyped = false;
    }

    public override void Render(DrawingContext context)
    {
        var r = new Rect(Bounds.Size);
        bool on = IsEffectivelyEnabled;
        context.FillRectangle(on && IsPointerOver ? Look.ButtonHoverBrush : Look.FieldBrush, r, 1);
        if (Bar && on && _max > _min) context.FillRectangle(Look.FieldBarBrush, new Rect(1, 1, Math.Max(0, (r.Width - 2) * (_value - _min) / (_max - _min)), r.Height - 2));
        context.DrawRectangle(new Pen(IsFocused ? Look.AccentBrush : Look.FieldLineBrush, 1), r.Deflate(0.5), 1);
        Drawn.Text(context, Text, r.Deflate(new Thickness(6, 0)), !on ? Look.FaintBrush : _faint ? Look.MutedBrush : Look.InkBrush, TextSize.Small);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsPointerOverProperty || change.Property == IsFocusedProperty || change.Property == IsEffectivelyEnabledProperty) InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_typed.IsVisible || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || TopLevel.GetTopLevel(this) is not { } top) return;
        e.Handled = true;
        Focus();
        _origin = top.PointToScreen(e.GetPosition(top));
        _down = _exact = _value;
        _moved = false;
        e.Pointer.Capture(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_origin is not { } origin || TopLevel.GetTopLevel(this) is not { } top) return;
        int dy = origin.Y - top.PointToScreen(e.GetPosition(top)).Y;
        if (!_moved && Math.Abs(dy) < 3) return;
        if (!_moved) { _moved = true; Cursor = Hidden; }
        // A step every few pixels; the pointer is put back each time, so the screen's edge never stops it.
        double step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? _fine : _step;
        _exact = Math.Clamp(_exact + dy * step / 4, _min, _max);
        if (Set(Math.Round(_exact / step) * step)) Changed?.Invoke(_value);
        if (OperatingSystem.IsWindows()) DragBox.SetCursorPos(origin.X, origin.Y);
        else _origin = top.PointToScreen(e.GetPosition(top));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_origin is not { } origin) return;
        e.Pointer.Capture(null);
        if (OperatingSystem.IsWindows() && _moved) DragBox.SetCursorPos(origin.X, origin.Y);
        if (!Finish()) Edit();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) { base.OnPointerCaptureLost(e); if (_origin is not null) Finish(); }

    /// <summary>The end of a press: whether it was a drag.</summary>
    private bool Finish()
    {
        _origin = null;
        Cursor = UpDown;
        if (_moved) Committed?.Invoke(_value);
        return _moved;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        // Only the box in hand: a wheel passing over it scrolls the column.
        if (!IsKeyboardFocusWithin || _typed.IsVisible || e.Delta.Y == 0) return;
        e.Handled = true;
        Step(Math.Sign(e.Delta.Y) * (e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? _fine : _step));
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || _typed.IsVisible) return;
        double step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? _fine : _step;
        if (e.Key == Key.Up) Step(step);
        else if (e.Key == Key.Down) Step(-step);
        else if (e.Key is Key.Enter or Key.F2) Edit();
        else return;
        e.Handled = true;
    }
}
