using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using HSAssist.Core.Automation;
using HSAssist.Desktop.Timeline;
using HSAssist.Plugins;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>
/// A plug-in's parameters unfolded inside its device card, as in Live: those changed from their default and the automated ones,
/// in low rows in columns, under a small search over all of them. One turned in the plug-in's window joins them as it moves.
/// </summary>
public sealed class ParameterPanel : DockPanel
{
    private readonly Studio _studio;
    private readonly string _lane;
    private readonly ChainDevice _device;
    private readonly ParameterShelf.Shelf _shelf;
    private readonly Action<double> _follow;
    private readonly Func<TimelinePanel> _timeline;
    private readonly Func<double> _room;
    private readonly TextBox _search;
    private readonly ToggleButton _all;
    private readonly TextBlock _count = Look.Dim("", Drawn.Small);
    private readonly TextBlock _note = new() { FontSize = Drawn.Small, Foreground = Look.MutedBrush, Margin = new Thickness(6, 8), TextWrapping = TextWrapping.Wrap };
    private readonly ScrollViewer _scroll;

    internal ParameterRows Rows { get; }
    internal TextBox Search => _search;

    public ParameterPanel(Studio studio, string lane, ChainDevice device, Func<TimelinePanel> timeline, Func<double> room)
    {
        (_studio, _lane, _device, _timeline, _room) = (studio, lane, device, timeline, room);
        _shelf = studio.Parameters.Of(lane, device.Id);
        _search = new TextBox { Classes = { "compact", "quiet" }, Height = 20, Width = 150, PlaceholderText = "Search parameters", Text = _shelf.Search };
        _all = new ToggleButton { Content = "Show all", FontSize = Drawn.Small, Height = 20, MinHeight = 0, Padding = new Thickness(8, 0), IsChecked = _shelf.All };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 0, 0, 4), Children = { _search, _all, _count } };
        SetDock(head, Dock.Top);
        Children.Add(head);
        Rows = new ParameterRows(this);
        _scroll = new ScrollViewer { Content = Rows, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _scroll.ScrollChanged += (_, _) => { Rows.InvalidateVisual(); if (Rows.IsVisible && Rows.Bounds.Height > 0) _shelf.Offset = _scroll.Offset.Y; };
        SetDock(_note, Dock.Top);
        Children.Add(_note);
        Children.Add(_scroll);
        _search.TextChanged += (_, _) => { _shelf.Search = _search.Text ?? ""; Fill(); };
        _search.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            // First the search goes, then the keyboard is the app's again.
            if (!string.IsNullOrEmpty(_search.Text)) _search.Text = ""; else TopLevel.GetTopLevel(this)?.Focus();
            e.Handled = true;
        };
        _all.Click += (_, _) => { _shelf.All = _all.IsChecked == true; Fill(); };
        _follow = Rows.Follow;
        double offset = _shelf.Offset;
        Fill();
        if (offset > 0) Avalonia.Threading.Dispatcher.UIThread.Post(() => _scroll.Offset = new Vector(0, offset), Avalonia.Threading.DispatcherPriority.Loaded);
        studio.Parameters.Load(lane, device, again: true);
    }

    /// <summary>As many columns as the rows and the room (of the whole view) ask for.</summary>
    internal static int ColumnsFor(int count, double room) => count <= 7 ? 1 : count <= 14 || room <= 1250 ? 2 : 3;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _studio.Parameters.Changed += OnParameters;
        _studio.ProjectChanged += OnProject;
        _timeline().PlayFrame += _follow;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _studio.Parameters.Changed -= OnParameters;
        _studio.ProjectChanged -= OnProject;
        _timeline().PlayFrame -= _follow;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnParameters(string lane, string device) { if (device == _device.Id && string.Equals(lane, _lane, StringComparison.OrdinalIgnoreCase)) Fill(); }
    private void OnProject() { if (_studio.Project is not null) Fill(); }

    internal string KeyOf(ParameterInfo x) => $"{_device.Id}:{x.Id}";
    internal AutomationFile Automation => AutomationEndpoints.Read(_studio.Project!);
    internal bool Automated(ParameterInfo x) => Automation.HasDevice(_lane, KeyOf(x));
    internal bool Overridden(ParameterInfo x) => Automation.Overridden.Contains(AutomationFile.DeviceKeyOf(_lane, KeyOf(x)));
    /// <summary>A group has no automation of its own; some parameters allow none.</summary>
    internal bool CanShow(ParameterInfo x) => (x.Automatable || Automated(x)) && !_lane.StartsWith("group:", StringComparison.Ordinal);

    internal void Fill()
    {
        var all = _shelf.List;
        Rows.Items = all is null ? [] : AutomationMenu.Listed(all, _shelf.Search, _shelf.All, Automated, _shelf.Kept);
        _all.IsVisible = all is not null;
        _shelf.Columns = Math.Max(_shelf.Columns, ColumnsFor(Rows.Items.Count, _room()));
        Width = _shelf.Columns * ParameterRows.ColumnWidth + ParameterRows.BarWidth;
        _count.Text = all is null ? "" : Rows.Items.Count == all.Count ? $"{all.Count}" : $"{Rows.Items.Count} of {all.Count}";
        ToolTip.SetTip(_count, all is null ? null : $"{all.Count} parameters · latency {_shelf.Latency} samples{(_shelf.Live ? " · the live instance" : "")}");
        _note.Text = all is null ? _shelf.Error ?? "Reading the plug-in's parameters…"
            : Rows.Items.Count > 0 ? "" : _shelf.Search.Trim().Length > 0 ? "Nothing matches" : "No changed parameters. Turn a knob in the plug-in or search.";
        _note.IsVisible = _note.Text.Length > 0;
        Rows.InvalidateVisual();
    }

    // ---- What a row does ----------------------------------------------------------------------------

    internal void ShowAutomation(ParameterInfo x)
    {
        if (!CanShow(x)) return;
        _timeline().ShowDeviceAutomation(_lane, KeyOf(x), new($"{_device.Name}: {x.Title}", x.Value, x.StepCount) { Drawn = true });
    }

    internal void DeleteAutomation(ParameterInfo x)
    {
        if (!AutomationEndpoints.Change(_studio.Project!, f => { if (!f.HasDevice(_lane, KeyOf(x))) return false; f.SetDevice(_lane, KeyOf(x), new DeviceCurve([], 0, "", 0)); return true; })) return;
        _studio.Changed();
        _studio.Say($"Deleted the automation of {_device.Name}: {x.Title}.", info: true);
    }

    internal void Reenable(ParameterInfo x)
    {
        AutomationEndpoints.SetOverride(_studio.Project!, AutomationFile.DeviceKeyOf(_lane, KeyOf(x)), false);
        _studio.Changed();
    }

    /// <summary>A hand on a parameter: from here on it wins over its curve (until re-enabled).</summary>
    internal void TakeOver(ParameterInfo x)
    {
        if (!Automated(x) || Overridden(x)) return;
        AutomationEndpoints.SetOverride(_studio.Project!, AutomationFile.DeviceKeyOf(_lane, KeyOf(x)), true);
        _studio.Changed();
        _studio.Say($"{_device.Name} {x.Title}: automation overridden.", info: true);
    }

    internal void Set(ParameterInfo x, double value)
    {
        Expose(x, value);
        _ = _studio.Parameters.Set(_lane, _device, x.Id, value);
    }

    /// <summary>A hand on a slider: the track's automation goes to that control (or remembers it, while it is not shown).</summary>
    internal void Expose(ParameterInfo x, double value)
    {
        if (CanShow(x)) _timeline().ShowKnob(_lane, KeyOf(x), new($"{_device.Name}: {x.Title}", value, x.StepCount) { Drawn = true });
    }

    /// <summary>What the curves play now, by key (overridden ones not among them).</summary>
    internal SortedDictionary<string, double> Playing(double time) => Automation.DeviceValuesAt(_lane, time);
}

/// <summary>
/// The parameters' rows, drawn: only those in view, so a synth's thousands scroll as well as ten. Drag a slider (Shift:
/// fine; a switch flips on a click; double-click: default); double-click a name, or its button, to show its automation;
/// right-click for the rest.
/// </summary>
internal sealed class ParameterRows(ParameterPanel panel) : Control
{
    public const double RowHeight = 21, ColumnWidth = 292, BarWidth = 14;
    private const double NameAt = 16, NameWidth = 122, SliderAt = 144, SliderWidth = 62, ValueAt = 212, ValueWidth = 56, ButtonAt = 270;

    private IReadOnlyList<ParameterInfo> _items = [];
    private Dictionary<uint, double> _playing = [];
    private int _hot = -1;
    private (ParameterInfo Item, double DownX, double From, double Value, bool Moved)? _drag;
    private static readonly Cursor Slide = new(StandardCursorType.SizeWestEast), Hand = new(StandardCursorType.Hand);

    public IReadOnlyList<ParameterInfo> Items { get => _items; set { _items = value; InvalidateMeasure(); } }
    /// <summary>How many rows the last picture drew (the checks: not all of them).</summary>
    public int Drawn_ { get; private set; }

    private int Columns => Math.Max(1, (int)((Bounds.Width - BarWidth + 0.5) / ColumnWidth));
    private double Column => (Bounds.Width - BarWidth) / Columns;

    protected override Size MeasureOverride(Size available)
    {
        int columns = double.IsFinite(available.Width) ? Math.Max(1, (int)((available.Width - BarWidth + 0.5) / ColumnWidth)) : 1;
        return new Size(0, Math.Ceiling(_items.Count / (double)columns) * RowHeight);
    }

    internal Rect RowAt(int i) => new(i % Columns * Column, i / Columns * RowHeight, Column - 8, RowHeight);

    private int At(Point p)
    {
        int c = (int)(p.X / Column), i = (int)(p.Y / RowHeight) * Columns + c;
        return p.X >= 0 && p.Y >= 0 && c < Columns && i < _items.Count ? i : -1;
    }

    private enum Part { Name, Slider, Button }
    private Part PartAt(int i, Point p) => p.X - RowAt(i).X is var x && x >= ButtonAt - 3 ? Part.Button : x >= SliderAt - 4 && x < ValueAt - 2 ? Part.Slider : Part.Name;

    public override void Render(DrawingContext context)
    {
        double top = 0, bottom = Bounds.Height;
        if (this.FindAncestorOfType<ScrollViewer>() is { } scroll) { top = scroll.Offset.Y; bottom = top + scroll.Viewport.Height; }
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        Drawn_ = 0;
        for (int i = Math.Max(0, (int)(top / RowHeight)) * Columns; i < _items.Count && i / Columns * RowHeight < bottom; i++)
        {
            Drawn_++;
            var x = _items[i];
            var row = RowAt(i);
            bool automated = panel.Automated(x), overridden = automated && panel.Overridden(x);
            if (i == _hot) context.FillRectangle(Look.HoverBrush, row, 2);
            if (automated) Drawn.Dot(context, new Point(row.X + 8, row.Center.Y), overridden);
            Drawn.Text(context, x.Title, new Rect(row.X + NameAt, row.Y, NameWidth, row.Height), Look.InkBrush);
            bool dragged = _drag is { } d && d.Item.Id == x.Id, follows = !dragged && _playing.ContainsKey(x.Id);
            double value = dragged ? _drag!.Value.Value : follows ? _playing[x.Id] : x.Value;
            double y = row.Center.Y, at = SliderWidth * Math.Clamp(value, 0, 1);
            context.FillRectangle(Drawn.Box, new Rect(row.X + SliderAt, y - 1.5, SliderWidth, 3), 1.5f);
            context.FillRectangle(Look.AccentBrush, new Rect(row.X + SliderAt, y - 1.5, at, 3), 1.5f);
            context.FillRectangle(Look.InkBrush, new Rect(row.X + SliderAt + at - 1, y - 4.5, 2, 9));
            // The plug-in's own text; while it moves, where it is.
            string text = dragged && _drag!.Value.Moved || follows ? $"{value * 100:0} %" : ValueText(x);
            Drawn.Text(context, text, new Rect(row.X + ValueAt, row.Y, ValueWidth, row.Height), Look.MutedBrush);
            if (i == _hot && panel.CanShow(x)) Drawn.Icon(context, "automation", new Point(row.X + ButtonAt, row.Y + (row.Height - 13) / 2), 13, Look.InkBrush);
        }
    }

    private static string ValueText(ParameterInfo x) =>
        x.Units.Length > 0 && !x.Display.EndsWith(x.Units, StringComparison.OrdinalIgnoreCase) ? $"{x.Display} {x.Units}" : x.Display;

    /// <summary>While the song plays: the automated ones move with their curves.</summary>
    public void Follow(double time)
    {
        var now = new Dictionary<uint, double>();
        if (_items.Any(panel.Automated))
        {
            var playing = panel.Playing(time);
            foreach (var x in _items) if (playing.TryGetValue(panel.KeyOf(x), out double v)) now[x.Id] = v;
        }
        if (now.Count == _playing.Count && now.All(kv => _playing.TryGetValue(kv.Key, out double was) && was == kv.Value)) return;
        _playing = now;
        InvalidateVisual();
    }

    private void Hot(int i, Point p)
    {
        Cursor = i < 0 ? null : PartAt(i, p) switch { Part.Slider => Slide, Part.Button when panel.CanShow(_items[i]) => Hand, _ => null };
        string? tip = i < 0 ? null : PartAt(i, p) == Part.Button ? panel.CanShow(_items[i]) ? "Show automation" : null : $"{_items[i].Title}: {ValueText(_items[i])}";
        if (!Equals(ToolTip.GetTip(this), tip)) ToolTip.SetTip(this, tip);
        if (_hot == i) return;
        _hot = i;
        InvalidateVisual();
    }

    /// <summary>The pointer over a row (the checks).</summary>
    internal void Hover(int i) { _hot = i; InvalidateVisual(); }

    protected override void OnPointerExited(PointerEventArgs e) { if (_drag is null) Hot(-1, default); }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        var p = e.GetPosition(this);
        int i = At(p);
        if (i < 0) return;
        var x = _items[i];
        var properties = e.GetCurrentPoint(this).Properties;
        if (properties.IsRightButtonPressed) { e.Handled = true; Menu(x).Open(this); return; }
        if (!properties.IsLeftButtonPressed) return;
        e.Handled = true;
        switch (PartAt(i, p))
        {
            case Part.Button: panel.ShowAutomation(x); break;
            case Part.Name: if (e.ClickCount == 2) panel.ShowAutomation(x); break;
            case Part.Slider when e.ClickCount == 2 && x.StepCount != 1: _drag = null; Change(x, x.Default); break;
            case Part.Slider:
                double from = _playing.TryGetValue(x.Id, out double now) ? now : x.Value;
                _drag = (x, p.X, from, from, false);
                e.Pointer.Capture(this);
                break;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        var p = e.GetPosition(this);
        if (_drag is not { } d) { Hot(At(p), p); return; }
        if (!d.Moved && Math.Abs(p.X - d.DownX) < 2) return;
        if (!d.Moved) { panel.TakeOver(d.Item); panel.Expose(d.Item, d.From); }
        double value = Math.Clamp(d.From + (p.X - d.DownX) / SliderWidth * (e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 0.1 : 1), 0, 1);
        if (d.Item.StepCount > 0) value = Math.Round(value * d.Item.StepCount) / d.Item.StepCount;
        _drag = d with { Value = value, Moved = true };
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_drag is not { } d) return;
        // A click on a switch flips it; on a slider it does nothing.
        if (!d.Moved && d.Item.StepCount == 1) { _drag = null; Change(d.Item, d.From >= 0.5 ? 0 : 1); }
        e.Pointer.Capture(null);
        Drop();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) => Drop();

    private void Drop()
    {
        if (_drag is not { } d) return;
        _drag = null;
        if (d.Moved && d.Value != d.From) panel.Set(d.Item, d.Value);
        InvalidateVisual();
    }

    private void Change(ParameterInfo x, double value) { panel.TakeOver(x); panel.Set(x, value); InvalidateVisual(); }

    internal ContextMenu Menu(ParameterInfo x)
    {
        MenuItem Item(string text, bool enabled, Action act)
        {
            var item = new MenuItem { Header = text, IsEnabled = enabled };
            item.Click += (_, _) => act();
            return item;
        }
        bool automated = panel.Automated(x);
        return new ContextMenu
        {
            Classes = { "compact" },
            ItemsSource = new[]
            {
                Item("Show automation", panel.CanShow(x), () => panel.ShowAutomation(x)),
                Item("Delete automation", automated, () => panel.DeleteAutomation(x)),
                Item("Re-enable automation", automated && panel.Overridden(x), () => panel.Reenable(x)),
            },
        };
    }
}
