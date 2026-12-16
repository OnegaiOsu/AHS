using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>The start screen: saved projects (most recent first; double-click or Enter opens one) and Import a song.</summary>
public sealed class OpenScreen : Border
{
    public OpenScreen(Studio studio, Action<string> open, Action import)
    {
        Padding = new Thickness(48, 36);
        var projects = studio.State.SavedProjects();
        var list = new ListBox
        {
            ItemsSource = projects,
            Background = Look.SurfaceBrush,
            BorderBrush = Look.LineBrush,
            BorderThickness = new Thickness(1),
            MaxHeight = 520,
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<SavedProject>((p, _) =>
            {
                if (p is null) return new Panel();          // a recycled row with no item yet
                var row = new DockPanel { Margin = new Thickness(4, 3) };
                var when = Look.Dim(p.Saved.ToLocalTime().ToString("d MMM HH:mm"), 11);
                DockPanel.SetDock(when, Dock.Right);
                row.Children.Add(when);
                var text = new StackPanel { Spacing = 1 };
                text.Children.Add(Look.Label(p.Name, 14, FontWeight.SemiBold));
                text.Children.Add(Look.Dim(p.Instruments is { Count: > 0 } lanes ? string.Join(" · ", lanes) : "no lanes yet", 11));
                row.Children.Add(text);
                return row;
            }),
        };
        void OpenSelected() { if (list.SelectedItem is SavedProject p) open(p.Folder); }
        list.DoubleTapped += (_, _) => OpenSelected();
        list.KeyDown += (_, e) => { if (e.Key == Key.Enter) { OpenSelected(); e.Handled = true; } };
        if (projects.Count > 0) list.SelectedIndex = 0;

        var openButton = new Button { Content = "Open", Classes = { "primary" }, IsEnabled = projects.Count > 0 };
        openButton.Click += (_, _) => OpenSelected();
        var importButton = new Button { Content = "Import a song…" };
        ToolTip.SetTip(importButton, "Copies the song into a new project (the original is never changed) and splits its stems");
        importButton.Click += (_, _) => import();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(openButton);
        buttons.Children.Add(importButton);
        // Stem separation is the GPU's work on import; off, a song imports in seconds on any computer.
        var stems = new CheckBox { Content = "Split stems on import", IsChecked = HSAssist.Server.AppSettings.Load().SeparateStems, VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(stems, "Drum and kit stems for the stem lanes (an NVIDIA GPU makes it quick). Off: no stems, the song plays whole");
        stems.IsCheckedChanged += (_, _) => (HSAssist.Server.AppSettings.Load() with { SeparateStems = stems.IsChecked == true }).Save();
        buttons.Children.Add(stems);

        var column = new StackPanel { Spacing = 12, Width = 640, HorizontalAlignment = HorizontalAlignment.Center };
        column.Children.Add(Look.Label("HSAssist", 26, FontWeight.SemiBold));
        column.Children.Add(Look.Dim("Place your own drum samples on a song's beat grid, hear them live through your plug-ins, and export osu! hitsounds.", 13));
        column.Children.Add(new Border { Height = 8 });
        column.Children.Add(Look.Label(projects.Count == 0 ? "No projects yet" : $"Projects ({projects.Count})", 14, FontWeight.SemiBold));
        if (projects.Count > 0) column.Children.Add(list);
        column.Children.Add(buttons);
        Child = column;
        AttachedToVisualTree += (_, _) => list.Focus();
    }
}
