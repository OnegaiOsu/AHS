using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace HSAssist.Desktop;

/// <summary>
/// A plug-in that takes long: which, how long by now, and a way not to wait for it. On the status bar, and in a window that covers it
/// and may be what waits.
/// </summary>
public sealed class SlowNotice : DockPanel
{
    private readonly TextBlock _text = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _stop = new() { Content = "Stop it", FontSize = 11, Padding = new Thickness(8, 1), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    public event Action? StopClicked;

    public SlowNotice()
    {
        IsVisible = false;
        SetDock(_stop, Dock.Right);
        Children.Add(_stop);
        Children.Add(_text);
        _stop.Click += (_, _) => StopClicked?.Invoke();
    }

    public TextWrapping Wrapping { set => _text.TextWrapping = value; }

    /// <summary>Says which plug-in takes long (null: none does).</summary>
    /// <param name="stops">What the click does.</param>
    public void Show(string? text, string stops)
    {
        IsVisible = text is not null;
        _text.Text = text;
        _text.Foreground = Look.FlagBrush;         // the theme's, as it is now
        ToolTip.SetTip(_stop, stops);
    }
}
