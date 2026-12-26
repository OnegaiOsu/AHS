using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>The app's own windows at the UI size of the main one, none larger than the screen.</summary>
public static class DialogSize
{
    /// <summary>
    /// What is inside the dialog drawn at the UI size, and its own sizes with it, held to the screen
    /// <paramref name="owner"/> is on: a window that would be larger scrolls instead. Call it once, before showing it.
    /// </summary>
    public static Window Scaled(this Window dialog, Window owner)
    {
        double size = AppSettings.Load().UiScale;
        var screen = owner.Screens.ScreenFromWindow(owner);
        // The room for the inside of a window: the screen without its taskbar, less the frame and title bar.
        double width = screen is null ? double.PositiveInfinity : screen.WorkingArea.Width / screen.Scaling - 16;
        double height = screen is null ? double.PositiveInfinity : screen.WorkingArea.Height / screen.Scaling - 40;
        Fit(dialog, size, width, height);
        return dialog;
    }

    internal static void Fit(Window dialog, double size, double width, double height)
    {
        dialog.MinWidth = Math.Min(dialog.MinWidth * size, width);
        dialog.MinHeight = Math.Min(dialog.MinHeight * size, height);
        if (!double.IsNaN(dialog.Width)) dialog.Width = Math.Min(dialog.Width * size, width);
        if (!double.IsNaN(dialog.Height)) dialog.Height = Math.Min(dialog.Height * size, height);
        var content = dialog.Content as Control;
        dialog.Content = null;
        if (dialog.SizeToContent != SizeToContent.Manual)
        {
            // As large as what is in it: past the screen it scrolls.
            dialog.MaxWidth = width;
            dialog.MaxHeight = height;
            content = new ScrollViewer { Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        }
        dialog.Content = new LayoutTransformControl { Child = content, LayoutTransform = Math.Abs(size - 1) < 0.001 ? null : new ScaleTransform(size, size) };
    }
}

/// <summary>Esc and Enter in a dialog, as in every Windows dialog.</summary>
public static class DialogKeys
{
    /// <summary>
    /// Esc closes the dialog (unless <paramref name="stay"/> says it is busy); Enter presses <paramref name="enter"/>, where
    /// there is one. An open list keeps both keys, a text of several lines and a focused button keep Enter.
    /// </summary>
    public static void Attach(Window dialog, Button? enter = null, Func<bool>? stay = null) => dialog.AddHandler(InputElement.KeyDownEvent, (_, e) =>
    {
        if (e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Escape or Key.Enter)) return;
        var from = e.Source as ILogical;
        if (from?.FindLogicalAncestorOfType<ComboBox>(includeSelf: true) is { IsDropDownOpen: true }) return;
        if (e.Key == Key.Escape)
        {
            if (stay?.Invoke() != true) dialog.Close();
            e.Handled = true;
            return;
        }
        if (enter is null || from?.FindLogicalAncestorOfType<TextBox>(includeSelf: true) is { AcceptsReturn: true }) return;
        if (from?.FindLogicalAncestorOfType<Button>(includeSelf: true) is { } button and not ToggleButton) return;
        e.Handled = true;
        if (!enter.IsEffectivelyEnabled) return;
        enter.Focus();      // a number box takes what was typed when it loses the focus, as on a click
        enter.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }, RoutingStrategies.Tunnel);
}

/// <summary>A one-line question (Enter answers, Esc cancels).</summary>
public static class Prompt
{
    public static async Task<string?> Ask(Window owner, string question, string value)
    {
        string? answer = null;
        var box = new TextBox { Text = value, MinWidth = 360 };
        var dialog = new Window
        {
            Title = "AHS", SizeToContent = SizeToContent.WidthAndHeight, CanResize = false, Background = Look.SurfaceBrush,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var ok = new Button { Content = "OK", Classes = { "primary" } };
        var cancel = new Button { Content = "Cancel" };
        ok.Click += (_, _) => { answer = box.Text ?? ""; dialog.Close(); };
        cancel.Click += (_, _) => dialog.Close();
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { answer = box.Text ?? ""; dialog.Close(); }
            else if (e.Key == Key.Escape) dialog.Close();
        };
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(18), Spacing = 10,
            Children =
            {
                Look.Label(question),
                box,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, ok } },
            },
        };
        dialog.Opened += (_, _) => { box.Focus(); box.SelectAll(); };
        await dialog.Scaled(owner).ShowDialog(owner);
        return answer;
    }
}

/// <summary>A question before something goes: its button (or Enter) does it, Cancel or Esc does not.</summary>
public static class Confirm
{
    public static async Task<bool> Ask(Window owner, string title, string text, string yes)
    {
        bool answer = false;
        var dialog = new Window
        {
            Title = "AHS", SizeToContent = SizeToContent.WidthAndHeight, CanResize = false, Background = Look.SurfaceBrush,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var ok = new Button { Content = yes, Classes = { "primary" } };
        var cancel = new Button { Content = "Cancel" };
        ok.Click += (_, _) => { answer = true; dialog.Close(); };
        cancel.Click += (_, _) => dialog.Close();
        DialogKeys.Attach(dialog, enter: ok);
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(18), Spacing = 10, Width = 400,
            Children =
            {
                new TextBlock { Text = title, FontSize = TextSize.Title, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = text, FontSize = TextSize.Text, Foreground = Look.MutedBrush, TextWrapping = TextWrapping.Wrap },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, ok } },
            },
        };
        await dialog.Scaled(owner).ShowDialog(owner);
        return answer;
    }
}

/// <summary>Something to know that must not go by in the status bar, with a file it can show in its folder. Enter and Esc close it.</summary>
public static class Notice
{
    public static async Task Show(Window owner, string title, string text, string reveal)
    {
        var dialog = new Window
        {
            Title = "AHS", SizeToContent = SizeToContent.WidthAndHeight, CanResize = false, Background = Look.SurfaceBrush,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var show = new Button { Content = "Show in folder" };
        var ok = new Button { Content = "OK", Classes = { "primary" } };
        show.Click += (_, _) => Shell.Reveal(reveal);
        ok.Click += (_, _) => dialog.Close();
        DialogKeys.Attach(dialog, enter: ok);
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(18), Spacing = 10, Width = 400,
            Children =
            {
                new TextBlock { Text = title, FontSize = TextSize.Title, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = text, FontSize = TextSize.Text, Foreground = Look.MutedBrush, TextWrapping = TextWrapping.Wrap },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { show, ok } },
            },
        };
        await dialog.Scaled(owner).ShowDialog(owner);
    }
}

/// <summary>Ctrl+T: the new lane's sound type, with how many lanes of each the project has; or any other sound by name.</summary>
public static class NewLaneDialog
{
    public static async Task<(string Type, string? Name)?> Ask(Window owner, ProjectSession project)
    {
        (string, string?)? choice = null;
        var dialog = new Window
        {
            Title = "New Sample lane", SizeToContent = SizeToContent.WidthAndHeight, CanResize = false, Background = Look.SurfaceBrush,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var grid = new WrapPanel { Width = 420 };
        foreach (var (type, label) in TrackNames.Types)
        {
            int count = project.Lanes.Count(l => l.Type == type);
            var colour = Timeline.Paints.Lane(type);
            var button = new Button
            {
                Width = 132, Height = 54, Margin = new Thickness(3),
                Content = new StackPanel
                {
                    Children =
                    {
                        new Border { Height = 3, Width = 40, HorizontalAlignment = HorizontalAlignment.Left, Background = Look.Brush(Look.Mark(Color.FromRgb(colour.Red, colour.Green, colour.Blue))) },
                        Look.Label(label, FontWeight.SemiBold),
                        Look.Dim(count == 0 ? "new" : $"{count} already"),
                    },
                },
            };
            button.Click += (_, _) => { choice = (type, null); dialog.Close(); };
            grid.Children.Add(button);
        }
        var other = new TextBox { PlaceholderText = "Other sound (shaker, cowbell…)", Width = 300 };
        var add = new Button { Content = "Add" };
        void AddOther() { if (!string.IsNullOrWhiteSpace(other.Text)) { choice = ("perc", other.Text.Trim()); dialog.Close(); } }
        add.Click += (_, _) => AddOther();
        other.KeyDown += (_, e) => { if (e.Key == Key.Enter) AddOther(); };
        dialog.KeyDown += (_, e) => { if (e.Key == Key.Escape) dialog.Close(); };
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(16), Spacing = 10,
            Children =
            {
                Look.Title("New Sample lane: pick its sound"),
                grid,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { other, add } },
            },
        };
        await dialog.Scaled(owner).ShowDialog(owner);
        return choice;
    }
}
