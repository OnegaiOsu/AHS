using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>
/// The open project in Live's fixed layout: the browser on the left, the arrangement (timeline) in the
/// middle, the detail view below it, with splitters between them.
/// </summary>
public sealed class ProjectView : Grid
{
    private readonly Studio _studio;
    private readonly StackPanel _browser = new() { Spacing = 2, Margin = new Thickness(10) };

    public ProjectView(Studio studio, Func<double> cursor, Action<double> setCursor)
    {
        _studio = studio;
        ColumnDefinitions = new ColumnDefinitions("240,4,*");
        RowDefinitions = new RowDefinitions("*,4,200");

        var browser = Panel(_browser, Look.SurfaceBrush);
        SetColumn(browser, 0);
        SetRowSpan(browser, 3);
        Children.Add(browser);
        Children.Add(Splitter(column: 1, row: 0, rowSpan: 3));

        Timeline = new Timeline.TimelinePanel(studio, cursor, setCursor);
        var arrangement = Panel(Timeline, Look.BgBrush);
        SetColumn(arrangement, 2);
        Children.Add(arrangement);
        var split = Splitter(column: 2, row: 1);
        split.ResizeDirection = GridResizeDirection.Rows;
        Children.Add(split);

        var detail = Panel(new TextBlock
        {
            Text = "Detail view: the selected lane's clip, its device chain and automation (next builds).",
            Foreground = Look.MutedBrush, Margin = new Thickness(12), TextWrapping = TextWrapping.Wrap,
        }, Look.SurfaceBrush);
        SetColumn(detail, 2);
        SetRow(detail, 2);
        Children.Add(detail);
        Refresh();
    }

    public Timeline.TimelinePanel Timeline { get; }

    private static Border Panel(Control child, IBrush background) => new() { Background = background, Child = child, ClipToBounds = true };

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
        if (_studio.Project is not { } p) return;
        _browser.Children.Clear();
        _browser.Children.Add(Look.Label("Lanes", 13, FontWeight.SemiBold));
        foreach (var lane in p.Lanes) _browser.Children.Add(Look.Dim($"{lane.Name ?? lane.Id}  ·  {lane.Type}", 12));
        _browser.Children.Add(new Border { Height = 10 });
        _browser.Children.Add(Look.Label("Kit stems", 13, FontWeight.SemiBold));
        foreach (string stem in p.Kit.Names) _browser.Children.Add(Look.Dim(stem, 12));
        _browser.Children.Add(new Border { Height = 10 });
        _browser.Children.Add(Look.Dim($"Sample library: {_studio.State.Library.Roots.Count} folder(s)", 11));
        Timeline.Rebuild();
    }
}
