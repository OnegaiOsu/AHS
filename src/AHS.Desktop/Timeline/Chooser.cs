using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace HSAssist.Desktop.Timeline;

/// <summary>Pieces the small drawn controls share: one line of text that ends in an ellipsis, and Live's automation dot.</summary>
internal static class Drawn
{
    /// <summary>A form box's fill and border, for every box drawn here.</summary>
    public static readonly IBrush Box = Look.FieldBrush, BoxLine = Look.FieldLineBrush;
    private static readonly Typeface Face = new(Look.Ui);

    private static FormattedText Line(string text, IBrush brush, double size) => new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, size, brush);

    public static double WidthOf(string text, double size = TextSize.Body) => Line(text, Look.InkBrush, size).Width;

    /// <summary>A line of text in a box, in the middle of its height. Returns whether it had to be cut.</summary>
    public static bool Text(DrawingContext context, string text, Rect box, IBrush brush, double size = TextSize.Body, bool right = false)
    {
        if (text.Length == 0 || box.Width <= 0) return false;
        var line = Line(text, brush, size);
        bool cut = line.Width > box.Width;
        if (cut) { line.MaxTextWidth = box.Width; line.MaxLineCount = 1; line.Trimming = TextTrimming.CharacterEllipsis; }
        context.DrawText(line, new Point(right && !cut ? box.Right - line.Width : box.X, box.Y + (box.Height - line.Height) / 2));
        return cut;
    }

    /// <summary>The automation dot: lit while the curve plays, grey while a hand on the control overrides it.</summary>
    public static void Dot(DrawingContext context, Point at, bool overridden) =>
        context.DrawEllipse(overridden ? Look.FaintBrush : Look.RecordBrush, null, at, 2.75, 2.75);

    public static void Icon(DrawingContext context, string name, Point at, double size, IBrush brush)
    {
        using (context.PushTransform(Matrix.CreateScale(size / 16, size / 16) * Matrix.CreateTranslation(at.X, at.Y))) Icons.Draw(context, name, brush);
    }
}

/// <summary>A line of a chooser's list. <paramref name="Dot"/>: automated (Live's LED), <paramref name="Overridden"/>: but overridden by hand.</summary>
public sealed record ChooserItem(string Text, object? Value, bool Dot = false, bool Overridden = false, bool Current = false);

/// <summary>
/// A compact menu button as Live's automation choosers: the current item on one line (cut with an ellipsis, whole in the
/// tooltip) and a list of low rows under it, with a filter once it is long and one command at the end after a line. Up, Down,
/// Page Up and Page Down move in the list, Enter picks, Esc closes; keys pressed in it never reach the app's shortcuts.
/// </summary>
public sealed class Chooser : Panel
{
    public const double RowHeight = 21, FaceHeight = 17;
    /// <summary>Lists longer than this get the filter.</summary>
    public const int Long = 12;
    private const int Shown = 14;

    private readonly ChooserFace _face;
    private readonly Popup _popup;
    private readonly Border _content;
    private readonly TextBox _filter;
    private readonly ScrollViewer _scroll;
    private readonly ChooserRows _rows = new(), _last = new();
    private readonly TextBlock _note = new() { FontSize = TextSize.Text, Foreground = Look.MutedBrush, Margin = new Thickness(10, 5), TextWrapping = TextWrapping.Wrap };
    private readonly Border _line = new() { Height = 1, Background = Look.LineBrush, Margin = new Thickness(0, 2) };
    private IReadOnlyList<ChooserItem> _all = [], _every = [];

    public Chooser(string name)
    {
        Name_ = name;
        Focusable = true;
        Height = FaceHeight;
        Background = Brushes.Transparent;
        Avalonia.Automation.AutomationProperties.SetName(this, name);
        _face = new ChooserFace(this);
        _filter = new TextBox { Classes = { "compact", "quiet" }, Height = 20, Margin = new Thickness(4, 4, 4, 2), PlaceholderText = "Filter" };
        _filter.TextChanged += (_, _) => Fill(keep: false);
        _scroll = new ScrollViewer { Content = _rows, MaxHeight = RowHeight * Shown, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _scroll.ScrollChanged += (_, _) => _rows.InvalidateVisual();
        _content = new Border
        {
            Background = Look.FieldBrush, BorderBrush = Look.FieldLineBrush, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3), Padding = new Thickness(0, 2), Focusable = true,
            Child = new StackPanel { Children = { _filter, _scroll, _note, _line, _last } },
        };
        _popup = new Popup { PlacementTarget = _face, Placement = PlacementMode.BottomEdgeAlignedLeft, IsLightDismissEnabled = true, InheritsTransform = true, VerticalOffset = 1, Child = _content };
        // A row coming into view scrolls this list, not the timeline the button sits in. Nor does the wheel at the list's end, or a
        // press beside its rows, go on to what the button is in.
        _content.AddHandler(RequestBringIntoViewEvent, (_, e) => e.Handled = true);
        _content.PointerWheelChanged += (_, e) => e.Handled = true;
        _content.PointerPressed += (_, e) => e.Handled = true;
        // A press beside the rows (the scroll bar, the edge) leaves the filter the keys.
        _content.GotFocus += (_, e) => { if (e.Source == _content && _filter.IsVisible) _filter.Focus(); };
        _popup.Closed += (_, _) => { _face.InvalidateVisual(); Focus(); };
        Children.Add(_face);
        Children.Add(_popup);
        _rows.Clicked += i => Pick(_rows.Items[i]);
        _last.Clicked += _ => Finish();
        _rows.Entered += i => Hot(i);
        _last.Entered += _ => Hot(_rows.Items.Count);
        _content.AddHandler(KeyDownEvent, OnListKey, RoutingStrategies.Tunnel);
        // What the filter does not type stays here: a letter must not start one of the app's shortcuts.
        _content.KeyDown += (_, e) => { if (e.Source is not TextBox) e.Handled = true; };
    }

    private string Name_ { get; }

    /// <summary>The text size of the button (the list's is the body's).</summary>
    public double FaceText { get; init; } = TextSize.Body;
    /// <summary>What the list holds, asked for each time it opens (and by <see cref="Update"/>).</summary>
    public Func<IReadOnlyList<ChooserItem>> Items { get; set; } = () => [];
    /// <summary>What the filter searches when the list shows only a part of it (null: the list).</summary>
    public Func<IReadOnlyList<ChooserItem>?>? Every { get; set; }
    /// <summary>The list is about to open: the time to have it read anew.</summary>
    public event Action? Opening;
    /// <summary>A quiet line under the list: that it is still being filled, or that it is empty (null: none).</summary>
    public Func<string?> Note { get; set; } = () => null;
    public event Action<ChooserItem>? Picked;
    /// <summary>The command after the line at the end of the list: its text now, and what it does.</summary>
    public (Func<string> Text, Action Do)? Last { get; set; }

    public bool IsOpen => _popup.IsOpen;
    /// <summary>The list as it is filtered now (the checks).</summary>
    public IReadOnlyList<ChooserItem> Listed => _rows.Items;
    /// <summary>The text shown on the button (the checks).</summary>
    public string Text { get; private set; } = "";
    internal bool Lit { get; private set; }
    internal bool LitGrey { get; private set; }
    internal bool Faint { get; private set; }

    /// <summary>What the button shows: the item's name, its dot, and whether it only asks for a choice.</summary>
    public void Show(string text, bool dot = false, bool overridden = false, bool faint = false, string? tip = null)
    {
        (Text, Lit, LitGrey, Faint) = (text, dot, overridden, faint);
        ToolTip.SetTip(this, tip ?? $"{Name_}: {text}");
        _face.InvalidateVisual();
    }

    public void Open()
    {
        if (_popup.IsOpen || !IsEffectivelyEnabled) return;
        Opening?.Invoke();
        Read();
        _filter.Text = "";
        // As wide as its longest names, within reason (measured on the longest by letters: a synth has thousands).
        double widest = _every.OrderByDescending(i => i.Text.Length).Take(12).Select(i => Drawn.WidthOf(i.Text)).Append(Last is { } l ? Drawn.WidthOf(l.Text()) : 0).Max();
        _content.Width = Math.Max(Bounds.Width, Math.Min(340, Math.Ceiling(widest) + ChooserRows.TextAt + 22));
        Fill(keep: false);
        _popup.IsOpen = true;
        _face.InvalidateVisual();
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (!_popup.IsOpen) return;
            if (_filter.IsVisible) _filter.Focus(); else _content.Focus();
            IntoView(_rows.Hot);
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    public void Close() => _popup.IsOpen = false;

    /// <summary>The list changed while it is open (a plug-in's controls arrived).</summary>
    public void Update()
    {
        if (!_popup.IsOpen) return;
        bool filtered = _filter.IsVisible;
        Read();
        if (_filter.IsVisible && !filtered) _filter.Focus();
        Fill(keep: true);
    }

    private void Read()
    {
        _all = Items();
        _every = Every?.Invoke() ?? _all;
        bool part = _every.Count > _all.Count;
        _filter.IsVisible = _filter.IsVisible && _popup.IsOpen || part || _all.Count > Long;
        _filter.PlaceholderText = part ? $"Search all {_every.Count}" : "Filter";
    }

    /// <summary>Types into the filter (the checks).</summary>
    internal void FilterBy(string text) { _filter.Text = text; Fill(keep: false); }
    internal TextBox Filter => _filter;
    internal Border List => _content;

    private void Fill(bool keep)
    {
        var words = (_filter.Text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        object? hot = keep && _rows.Hot >= 0 && _rows.Hot < _rows.Items.Count ? _rows.Items[_rows.Hot].Value : null;
        _rows.Items = words.Length == 0 ? _all : [.. _every.Where(i => words.All(w => HSAssist.Server.AutomationMenu.Matches(i.Text, w)))];
        _last.Items = Last is { } last ? [new ChooserItem(last.Text(), null)] : [];
        _line.IsVisible = _last.IsVisible = _last.Items.Count > 0;
        string? note = words.Length > 0 ? _rows.Items.Count == 0 ? "Nothing matches" : null : Note();
        _note.Text = note;
        _note.IsVisible = note is not null;
        int at = _rows.Items.ToList().FindIndex(i => hot is not null ? Equals(i.Value, hot) : i.Current);
        Hot(at >= 0 ? at : words.Length > 0 ? 0 : -1);
        IntoView(_rows.Hot);
    }

    private void Hot(int index)
    {
        _rows.Hot = index < _rows.Items.Count ? index : -1;
        _last.Hot = index == _rows.Items.Count && _last.Items.Count > 0 ? 0 : -1;
    }

    private void IntoView(int index)
    {
        if (index < 0) return;
        double top = index * RowHeight, height = Math.Min(_scroll.MaxHeight, _rows.Items.Count * RowHeight), now = _scroll.Offset.Y;
        if (top < now) _scroll.Offset = new Vector(0, top);
        else if (top + RowHeight > now + height) _scroll.Offset = new Vector(0, top + RowHeight - height);
    }

    private void Pick(ChooserItem item) { Close(); Picked?.Invoke(item); }
    private void Finish() { Close(); Last?.Do(); }

    private void OnListKey(object? sender, KeyEventArgs e)
    {
        int count = _rows.Items.Count, end = count + _last.Items.Count - 1, now = _last.Hot == 0 ? count : _rows.Hot;
        int? to = e.Key switch
        {
            Key.Down => Math.Min(end, now + 1),
            Key.Up => Math.Max(0, now < 0 ? end : now - 1),
            Key.PageDown => Math.Min(end, Math.Max(0, now) + Shown - 1),
            Key.PageUp => Math.Max(0, now - Shown + 1),
            _ => null,
        };
        if (to is { } next) { if (end >= 0) { Hot(next); IntoView(_rows.Hot); } }
        else if (e.Key == Key.Escape) Close();
        else if (e.Key is Key.Enter) { if (_last.Hot == 0) Finish(); else if (_rows.Hot >= 0) Pick(_rows.Items[_rows.Hot]); }
        else return;
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.Source is Visual v && _content.IsVisualAncestorOf(v)) return;
        e.Handled = true;
        Open();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_popup.IsOpen || e.Key is not (Key.Enter or Key.F4) && !(e.Key == Key.Down && e.KeyModifiers == KeyModifiers.Alt)) return;
        e.Handled = true;
        Open();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsPointerOverProperty || change.Property == IsEffectivelyEnabledProperty || change.Property == IsKeyboardFocusWithinProperty) _face?.InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Close();
        base.OnDetachedFromVisualTree(e);
    }
}

/// <summary>A chooser's button as Live's: a square dark box, the name in the highlight colour, a small filled triangle.</summary>
internal sealed class ChooserFace(Chooser owner) : Control
{
    public override void Render(DrawingContext context)
    {
        var r = new Rect(Bounds.Size);
        bool on = owner.IsEffectivelyEnabled, lit = on && (owner.IsPointerOver || owner.IsOpen);
        context.FillRectangle(lit ? Look.ButtonHoverBrush : Drawn.Box, r);
        context.DrawRectangle(new Pen(owner.IsOpen ? Look.LineStrongBrush : Drawn.BoxLine, 1), r.Deflate(0.5));
        double x = 5;
        if (owner.Lit) { Drawn.Dot(context, new Point(7, r.Height / 2), owner.LitGrey); x = 13; }
        Drawn.Text(context, owner.Text, new Rect(x, 0, r.Width - x - 13, r.Height), !on ? Look.FaintBrush : owner.Faint ? Look.MutedBrush : Look.InkBrush, owner.FaceText);
        if (on) Drawn.Icon(context, "fold-open", new Point(r.Width - 12, (r.Height - 9) / 2 + 0.5), 9, Look.InkBrush);
    }
}

/// <summary>A chooser's rows, drawn: only those in view, so a list of thousands opens at once.</summary>
internal sealed class ChooserRows : Control
{
    /// <summary>Where names start: after the check mark's and the dot's columns.</summary>
    public const double TextAt = 31;
    private IReadOnlyList<ChooserItem> _items = [];
    private int _hot = -1;

    public IReadOnlyList<ChooserItem> Items { get => _items; set { _items = value; InvalidateMeasure(); InvalidateVisual(); } }
    public int Hot { get => _hot; set { if (_hot == value) return; _hot = value; InvalidateVisual(); } }
    public event Action<int>? Clicked, Entered;

    protected override Size MeasureOverride(Size available) => new(0, _items.Count * Chooser.RowHeight);

    public override void Render(DrawingContext context)
    {
        double top = 0, bottom = Bounds.Height;
        if (this.FindAncestorOfType<ScrollViewer>() is { } scroll) { top = scroll.Offset.Y; bottom = top + scroll.Viewport.Height; }
        bool scrolls = bottom - top < Bounds.Height - 0.5;
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));      // a row is hit anywhere on it
        for (int i = Math.Max(0, (int)(top / Chooser.RowHeight)); i < _items.Count && i * Chooser.RowHeight < bottom; i++)
        {
            var item = _items[i];
            var row = new Rect(0, i * Chooser.RowHeight, Bounds.Width, Chooser.RowHeight);
            if (i == _hot) context.FillRectangle(Look.ButtonHoverBrush, row);
            if (item.Current) Drawn.Icon(context, "check", new Point(6, row.Y + (row.Height - 11) / 2), 11, Look.InkBrush);
            if (item.Dot) Drawn.Dot(context, new Point(24, row.Center.Y), item.Overridden);
            // The scroll bar has its own strip: names end before it.
            Drawn.Text(context, item.Text, new Rect(TextAt, row.Y, row.Width - TextAt - (scrolls ? 16 : 8), row.Height), Look.InkBrush);
        }
    }

    private int At(PointerEventArgs e) => (int)(e.GetPosition(this).Y / Chooser.RowHeight) is var i && i >= 0 && i < _items.Count ? i : -1;

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        int at = At(e);
        if (at < 0 || at == _hot) return;
        Entered?.Invoke(at);
        string text = _items[at].Text;
        ToolTip.SetTip(this, Drawn.WidthOf(text) > Bounds.Width - TextAt - 16 ? text : null);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left || At(e) is not (>= 0 and var at) || !new Rect(Bounds.Size).Contains(e.GetPosition(this))) return;
        e.Handled = true;
        Clicked?.Invoke(at);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e) => e.Handled = true;
}
