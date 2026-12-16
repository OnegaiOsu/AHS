using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>
/// The open project in Live's fixed layout: the browser on the left, the arrangement (timeline) in the
/// middle, the detail view (clip or devices of the selected lane) below it, with splitters between them.
/// </summary>
public sealed class ProjectView : Grid
{
    private readonly Studio _studio;

    public ProjectView(Studio studio, Func<double> cursor, Action<double> setCursor)
    {
        _studio = studio;
        ColumnDefinitions = new ColumnDefinitions("270,4,*");
        RowDefinitions = new RowDefinitions("*,4,230");

        Timeline = new Timeline.TimelinePanel(studio, cursor, setCursor);
        Browser = new BrowserPanel(studio, () => Timeline.Editing.SelectedLane, Refresh);      // the arrangement and the detail view (a device added shows at once)
        SetColumn(Browser, 0);
        SetRowSpan(Browser, 3);
        Children.Add(Browser);
        Children.Add(Splitter(column: 1, row: 0, rowSpan: 3));

        var arrangement = new Border { Background = Look.BgBrush, Child = Timeline, ClipToBounds = true };
        SetColumn(arrangement, 2);
        Children.Add(arrangement);
        var split = Splitter(column: 2, row: 1);
        split.ResizeDirection = GridResizeDirection.Rows;
        Children.Add(split);

        _detailRow = RowDefinitions[2];
        _browserColumn = ColumnDefinitions[0];
        Detail = new DetailPanel(studio, () => Timeline);
        SetColumn(Detail, 2);
        SetRow(Detail, 2);
        Children.Add(Detail);
        Timeline.Editing.LaneSelected += () => { Detail.Refresh(); Browser.UpdateHint(); };
        // Another MIDI clip of the same track clicked: the piano roll opens that clip (it kept the first).
        studio.Midi.SelectionChanged += () => { if (VisualRoot is not null) Detail.Refresh(); };
        Detail.Refresh();
    }

    public Timeline.TimelinePanel Timeline { get; }
    public BrowserPanel Browser { get; }
    public DetailPanel Detail { get; }

    private readonly RowDefinition _detailRow;
    private readonly ColumnDefinition _browserColumn;
    private GridLength _browserWidth = new(270), _detailHeight = new(230);

    /// <summary>Ctrl+Alt+B: the browser shown or hidden (its width is kept).</summary>
    public void ToggleBrowser()
    {
        bool shown = _browserColumn.Width.Value > 0;
        if (shown) _browserWidth = _browserColumn.Width;
        _browserColumn.Width = shown ? new GridLength(0) : _browserWidth;
        Browser.IsVisible = !shown;
    }

    /// <summary>The app menu's Timing: the timing editor in the detail view (shown if it was hidden).</summary>
    public void ShowTiming()
    {
        if (_detailRow.Height.Value <= 0) _detailRow.Height = _detailHeight;
        Detail.IsVisible = true;
        Detail.ShowTiming();
    }

    /// <summary>Ctrl+Alt+3 / Ctrl+Alt+4: the clip or device view; again (already showing it) hides the detail view.</summary>
    public void ToggleDetail(bool device)
    {
        bool shown = _detailRow.Height.Value > 0;
        if (shown && Detail.ShowingDevice == device && !Detail.ShowingTiming)
        {
            _detailHeight = _detailRow.Height;
            _detailRow.Height = new GridLength(0);
            Detail.IsVisible = false;
            return;
        }
        _detailRow.Height = shown ? _detailRow.Height : _detailHeight;
        Detail.IsVisible = true;
        Detail.Show(device);
    }

    private static GridSplitter Splitter(int column, int row, int rowSpan = 1)
    {
        var s = new GridSplitter { Background = Look.LineBrush };
        SetColumn(s, column);
        SetRow(s, row);
        SetRowSpan(s, rowSpan);
        return s;
    }

    /// <summary>After an edit, undo or redo.</summary>
    public void Refresh()
    {
        Timeline.Rebuild();
        Detail.Refresh();
    }

    /// <summary>Keys for the views around the arrangement: Q uses the browser's sample, Tab switches the detail view.</summary>
    public bool Key(Avalonia.Input.KeyEventArgs e)
    {
        bool ctrl = e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Control);
        bool alt = e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Alt);
        if (ctrl && alt && e.Key == Avalonia.Input.Key.B) { ToggleBrowser(); return true; }
        if (ctrl && alt && e.Key is Avalonia.Input.Key.D3 or Avalonia.Input.Key.D4) { ToggleDetail(e.Key == Avalonia.Input.Key.D4); return true; }
        if (e.Key == Avalonia.Input.Key.Q && !ctrl) { Browser.UseSelected(); return true; }
        if (e.Key == Avalonia.Input.Key.Tab && !ctrl) { Detail.Toggle(); return true; }
        if (e.Key == Avalonia.Input.Key.T && !ctrl && Detail.Tap()) return true;
        return Timeline.Key(e);
    }
}
