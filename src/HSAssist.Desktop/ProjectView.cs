using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>
/// The open project in Live's fixed layout: the browser on the left, the arrangement in the middle,
/// the detail view below it, with splitters between them. In this first build the arrangement lists
/// the lanes; the timeline comes next.
/// </summary>
public sealed class ProjectView : Grid
{
    private readonly Studio _studio;
    private readonly StackPanel _lanes = new() { Spacing = 1 };
    private readonly StackPanel _browser = new() { Spacing = 2, Margin = new Thickness(10) };

    public ProjectView(Studio studio)
    {
        _studio = studio;
        ColumnDefinitions = new ColumnDefinitions("240,4,*");
        RowDefinitions = new RowDefinitions("*,4,200");

        var browser = Panel(_browser, Look.SurfaceBrush);
        SetColumn(browser, 0);
        SetRowSpan(browser, 3);
        Children.Add(browser);
        Children.Add(Splitter(column: 1, row: 0, rowSpan: 3));

        var arrangement = Panel(new ScrollViewer { Content = _lanes }, Look.BgBrush);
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

        _lanes.Children.Clear();
        var plan = p.Plan();
        _lanes.Children.Add(new Border
        {
            Background = Look.SurfaceBrush, Padding = new Thickness(10, 6),
            Child = Look.Dim($"{p.Mix.DurationSeconds / 60:0}:{p.Mix.DurationSeconds % 60:00} · {plan.Count} section(s): {string.Join(", ", plan.Select(s => s.Name))}"),
        });
        if (p.Lanes.Count == 0)
            _lanes.Children.Add(new TextBlock { Text = "No lanes yet.", Foreground = Look.MutedBrush, Margin = new Thickness(12) });
        foreach (var lane in p.Lanes)
        {
            var hits = p.Hits.Count(h => string.Equals(h.Instrument, lane.Id, StringComparison.OrdinalIgnoreCase) && !h.Silent);
            var sample = p.LaneSamples(lane.Id).Files.FirstOrDefault();
            var row = new DockPanel { Margin = new Thickness(0) };
            var name = new Border
            {
                Width = 200, Background = Look.RaisedBrush, Padding = new Thickness(10, 8),
                Child = new StackPanel
                {
                    Spacing = 2,
                    Children = { Look.Label(lane.Name ?? lane.Id, 13, FontWeight.SemiBold), Look.Dim(sample is null ? "no sample" : Path.GetFileNameWithoutExtension(sample), 11) },
                },
            };
            DockPanel.SetDock(name, Dock.Left);
            row.Children.Add(name);
            row.Children.Add(new Border { Background = Look.SunkenBrush, Padding = new Thickness(12, 8), Child = Look.Dim($"{hits} hits", 12) });
            _lanes.Children.Add(row);
        }
        _lanes.Children.Add(new TextBlock
        {
            Text = "The timeline (waveform, hits, editing) comes in the next build. Space plays the project live now.",
            Foreground = Look.FaintBrush, Margin = new Thickness(12), FontSize = 12,
        });
    }
}
