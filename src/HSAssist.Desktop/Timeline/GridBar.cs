using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using HSAssist.Core.Beats;

namespace HSAssist.Desktop.Timeline;

/// <summary>
/// The grid, as Live shows it under the arrangement and the clip: Auto (follows the zoom) or a fixed
/// 1/1 to 1/16 of a beat, named as in osu!'s editor; T for triplets (1/3, 1/6, 1/12, 1/24); and snap on or off. One setting for
/// the arrangement and the piano roll; Ctrl+1 to Ctrl+5 change it too.
/// </summary>
public sealed class GridBar : StackPanel
{
    private static readonly int[] Choices = [0, 1, 2, 4, 8, 16];
    /// <summary>The list's names: with triplets on, each step is called what it then is.</summary>
    private static readonly string[] Straight = [.. Choices.Select(d => StepName(d, false))], Triplet = [.. Choices.Select(d => StepName(d, true))];
    private static string StepName(int division, bool triplets) => division == 0 ? "Auto" : GridNames.PerBeat(GridNames.Steps(division, triplets));
    private readonly Editing _editing;
    private readonly ComboBox _size = new() { Classes = { "compact" }, Height = 22, Width = 78, ItemsSource = Straight };
    private readonly ToggleButton _triplet = new() { Content = "T", Padding = new Thickness(7, 0), VerticalContentAlignment = VerticalAlignment.Center, Height = 22, MinHeight = 0, FontSize = 11 };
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
        ToolTip.SetTip(_size, "Grid step, in parts of a beat (Ctrl+1/2, Ctrl+5: Auto)");
        ToolTip.SetTip(_triplet, "Triplets: 1/3, 1/6, 1/12 (Ctrl+3)");
        ToolTip.SetTip(_snap, "Snap (Ctrl+4)");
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
        int division = Choices[Math.Max(0, _size.SelectedIndex)];
        _editing.SetGrid(division, _triplet.IsChecked == true, _snap.IsChecked == true);
    }

    private void Show()
    {
        _showing = true;
        var names = _editing.Triplets ? Triplet : Straight;
        if (!ReferenceEquals(_size.ItemsSource, names)) _size.ItemsSource = names;
        _size.SelectedIndex = Math.Max(0, Array.IndexOf(Choices, _editing.FixedDivision));
        _triplet.IsChecked = _editing.Triplets;
        _triplet.IsEnabled = _editing.FixedDivision != 1;
        _snap.IsChecked = _editing.Snap;
        _showing = false;
    }
}
