using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;

namespace HSAssist.Desktop.Timeline;

/// <summary>
/// The grid, as Live shows it under the arrangement and the clip: Auto (follows the zoom) or a fixed
/// 1/4, 1/8, 1/16, 1/32; T for triplets (1/8T, 1/16T, 1/32T); and snap on or off. One setting for
/// the arrangement and the piano roll; Ctrl+1 to Ctrl+5 change it too.
/// </summary>
public sealed class GridBar : StackPanel
{
    private static readonly (string Label, int Division)[] Choices = [("Auto", 0), ("1/4", 1), ("1/8", 2), ("1/16", 4), ("1/32", 8)];
    private readonly Editing _editing;
    private readonly ComboBox _size = new() { Classes = { "compact" }, Height = 22, Width = 78, ItemsSource = Choices.Select(c => c.Label).ToList() };
    private readonly ToggleButton _triplet = new() { Content = "T", Padding = new Thickness(7, 0), Height = 22, MinHeight = 0, FontSize = 11 };
    private readonly ToggleButton _snap = new() { Content = Icons.Get("snap", 13), Padding = new Thickness(6, 0), Height = 22, MinHeight = 0 };
    private bool _showing;

    public GridBar(Editing editing)
    {
        _editing = editing;
        Orientation = Orientation.Horizontal;
        Spacing = 3;
        VerticalAlignment = VerticalAlignment.Center;
        Children.Add(new TextBlock { Text = "Grid", FontSize = 11, Foreground = Look.MutedBrush, VerticalAlignment = VerticalAlignment.Center });
        Children.Add(_size);
        Children.Add(_triplet);
        Children.Add(_snap);
        ToolTip.SetTip(_size, "Grid: Auto follows the zoom; or a fixed note value (Ctrl+1 narrower, Ctrl+2 wider, Ctrl+5 Auto)");
        ToolTip.SetTip(_triplet, "Triplet grid: 1/8T, 1/16T, 1/32T (Ctrl+3)");
        ToolTip.SetTip(_snap, "Snap to the grid (Ctrl+4)");
        _size.SelectionChanged += (_, _) => Apply();
        _triplet.Click += (_, _) => Apply();
        _snap.Click += (_, _) => Apply();
        editing.Changed += Show;
        AttachedToVisualTree += (_, _) => Show();
        DetachedFromVisualTree += (_, _) => editing.Changed -= Show;
        Show();
    }

    private void Apply()
    {
        if (_showing) return;
        int division = Choices[Math.Max(0, _size.SelectedIndex)].Division;
        _editing.SetGrid(division, _triplet.IsChecked == true, _snap.IsChecked == true);
    }

    private void Show()
    {
        _showing = true;
        _size.SelectedIndex = Math.Max(0, Array.FindIndex(Choices, c => c.Division == _editing.FixedDivision));
        _triplet.IsChecked = _editing.Triplets;
        _triplet.IsEnabled = _editing.FixedDivision != 1;
        _snap.IsChecked = _editing.Snap;
        _showing = false;
    }
}
