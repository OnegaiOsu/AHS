using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using HSAssist.Core.Drums;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>A one-line question (Enter answers, Esc cancels).</summary>
public static class Prompt
{
    public static async Task<string?> Ask(Window owner, string question, string value)
    {
        string? answer = null;
        var box = new TextBox { Text = value, MinWidth = 360 };
        var dialog = new Window
        {
            Title = "HSAssist", SizeToContent = SizeToContent.WidthAndHeight, CanResize = false, Background = Look.SurfaceBrush,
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
        await dialog.ShowDialog(owner);
        return answer;
    }
}

/// <summary>Ctrl+T: the new lane's sound type, with how many lanes of each the project has; or any other sound by name.</summary>
public static class NewLaneDialog
{
    private static readonly (string Type, string Label)[] Types =
        [("kick", "Kick"), ("snare", "Snare"), ("clap", "Clap"), ("hat", "Closed hat"), ("openhat", "Open hat"), ("tom", "Toms"), ("crash", "Crash"), ("ride", "Ride")];

    public static async Task<(string Type, string? Name)?> Ask(Window owner, ProjectSession project)
    {
        (string, string?)? choice = null;
        var dialog = new Window
        {
            Title = "New lane", SizeToContent = SizeToContent.WidthAndHeight, CanResize = false, Background = Look.SurfaceBrush,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var grid = new WrapPanel { Width = 420 };
        foreach (var (type, label) in Types)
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
                        new Border { Height = 3, Width = 40, HorizontalAlignment = HorizontalAlignment.Left, Background = new SolidColorBrush(Color.FromRgb(colour.Red, colour.Green, colour.Blue)) },
                        Look.Label(label, 13, FontWeight.SemiBold),
                        Look.Dim(count == 0 ? "new" : $"{count} already", 11),
                    },
                },
            };
            button.Click += (_, _) => { choice = (type, null); dialog.Close(); };
            grid.Children.Add(button);
        }
        var other = new TextBox { PlaceholderText = "Other sound: its name (shaker, cowbell, FX…)", Width = 300 };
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
                Look.Label("New lane: pick its sound", 15, FontWeight.SemiBold),
                grid,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { other, add } },
            },
        };
        await dialog.ShowDialog(owner);
        return choice;
    }
}
