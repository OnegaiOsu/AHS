using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;

namespace HSAssist.Desktop;

/// <summary>"Press the key that records this lane": the next key pressed (Esc cancels; Space and Enter stay the transport's).</summary>
public static class KeyPicker
{
    public static async Task<Key?> Ask(Window owner, string lane, Key current)
    {
        Key? picked = null;
        var text = new TextBlock { Text = $"Press the key that records {lane}.\nNow: {Timeline.TimelinePanel.KeyName(current)}. Esc cancels.", TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var dialog = new Window
        {
            Title = "Record key", Width = 320, SizeToContent = SizeToContent.Height, CanResize = false, Background = Look.SurfaceBrush,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Border { Padding = new Thickness(18), Child = new StackPanel { Spacing = 8, Children = { text } } },
        };
        dialog.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            e.Handled = true;
            if (e.Key == Key.Escape) { dialog.Close(); return; }
            if (e.Key is Key.Space or Key.Enter or Key.Tab or Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
            {
                text.Text = $"{e.Key} is kept for the transport and shortcuts: press another key for {lane}.";
                return;
            }
            picked = e.Key;
            dialog.Close();
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        await dialog.ShowDialog(owner);
        return picked;
    }
}
