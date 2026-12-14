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
        ColumnDefinitions = new ColumnDefinitions("250,4,*");
        RowDefinitions = new RowDefinitions("*,4,230");

        Timeline = new Timeline.TimelinePanel(studio, cursor, setCursor);
        Browser = new BrowserPanel(studio, () => Timeline.Editing.SelectedLane, () => Timeline.Rebuild());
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

        Detail = new DetailPanel(studio, () => Timeline);
        SetColumn(Detail, 2);
        SetRow(Detail, 2);
        Children.Add(Detail);
        Timeline.Editing.LaneSelected += () => { Detail.Refresh(); Browser.UpdateHint(); };
        Detail.Refresh();
    }

    public Timeline.TimelinePanel Timeline { get; }
    public BrowserPanel Browser { get; }
    public DetailPanel Detail { get; }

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
        if (e.Key == Avalonia.Input.Key.Q && !ctrl) { Browser.UseSelected(); return true; }
        if (e.Key == Avalonia.Input.Key.Tab && !ctrl) { Detail.Toggle(); return true; }
        if (e.Key == Avalonia.Input.Key.T && !ctrl && Detail.Tap()) return true;
        return Timeline.Key(e);
    }
}
