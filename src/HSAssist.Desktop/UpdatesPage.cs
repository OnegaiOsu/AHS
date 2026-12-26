using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HSAssist.Core.Packs;
using HSAssist.Core.Updates;

namespace HSAssist.Desktop;

/// <summary>Settings > Updates: the version, one button that goes through check, download and install, and what is new.</summary>
public static class UpdatesPage
{
    /// <param name="atStart">The "check at start" box; Settings saves it with the rest.</param>
    public static Control Build(Studio studio, CheckBox atStart)
    {
        var updater = studio.Updates;
        var state = new TextBlock { FontSize = TextSize.Text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        var button = new Button { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        var bar = new ProgressBar { Minimum = 0, Maximum = 1, Height = 6 };
        var detail = new TextBlock { FontSize = TextSize.Text, TextWrapping = TextWrapping.Wrap };
        var notes = new TextBlock { FontSize = TextSize.Text, TextWrapping = TextWrapping.Wrap, Foreground = Look.MutedBrush };
        var release = new Button { Content = "Release page", HorizontalAlignment = HorizontalAlignment.Left };

        void Show()
        {
            var u = updater.Update;
            state.Text = updater.State switch
            {
                Updater.Step.Checking => "Checking…",
                Updater.Step.UpToDate => "Up to date",
                Updater.Step.Available => $"{u!.Version} is available · {ComponentsPage.Size(u.Size)}",
                Updater.Step.Downloading => $"Downloading {u!.Version}",
                Updater.Step.Ready => $"{u!.Version} is ready to install",
                Updater.Step.Starting => "Starting the installer…",
                _ => $"Version {Updater.Current}",
            };
            button.Content = updater.State switch
            {
                Updater.Step.Available => "Download",
                Updater.Step.Downloading => "Cancel",
                Updater.Step.Ready or Updater.Step.Starting => "Install and restart",
                _ => "Check now",
            };
            button.IsEnabled = updater.State is not (Updater.Step.Checking or Updater.Step.Starting);
            button.Classes.Set("primary", updater.State is Updater.Step.Available or Updater.Step.Ready or Updater.Step.Starting);
            bar.IsVisible = updater.State == Updater.Step.Downloading;
            bar.Value = updater.Progress is { PackSize: > 0 } p ? (double)p.TotalBytes / p.PackSize : 0;
            detail.Text = updater.Error ?? (updater.State == Updater.Step.Downloading && updater.Progress is { } now ? ComponentsPage.Describe(now)
                : updater.State == Updater.Step.Ready ? "AHS closes, updates and opens again. Projects, settings and components stay." : null);
            detail.Foreground = updater.Error is null ? Look.MutedBrush : Look.ErrorBrush;
            detail.IsVisible = detail.Text is not null;
            notes.Text = u?.Notes;
            notes.IsVisible = !string.IsNullOrEmpty(u?.Notes);
        }

        button.Click += (_, _) => _ = updater.State switch
        {
            Updater.Step.Available => updater.DownloadAsync(),
            Updater.Step.Downloading => Stop(),
            Updater.Step.Ready => updater.InstallAsync(),
            _ => updater.CheckAsync(),
        };
        Task Stop() { updater.CancelDownload(); return Task.CompletedTask; }
        release.Click += (_, _) =>
        {
            // Only ever a page of the project on GitHub, whatever the release list said.
            string page = updater.Update?.Page is { } own && own.StartsWith(UpdateFeed.ReleasesPage, StringComparison.Ordinal) ? own : UpdateFeed.ReleasesPage;
            try { Process.Start(new ProcessStartInfo(page) { UseShellExecute = true })?.Dispose(); }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { studio.Say(e.Message); }
        };

        var head = new DockPanel { MinHeight = 28 };
        DockPanel.SetDock(button, Dock.Right);
        head.Children.Add(button);
        head.Children.Add(state);
        var page = new StackPanel { Spacing = 12, Margin = new Thickness(20, 16, 20, 16) };
        page.Children.Add(new TextBlock { Text = "Updates", FontSize = TextSize.Title, FontWeight = FontWeight.SemiBold });
        page.Children.Add(ComponentsPage.Frame(head, bar, detail));
        page.Children.Add(atStart);
        page.Children.Add(release);
        page.Children.Add(notes);
        // Settings is built anew each time it opens: listen only while the page is shown.
        page.AttachedToVisualTree += (_, _) => { updater.Changed += Show; Show(); };
        page.DetachedFromVisualTree += (_, _) => updater.Changed -= Show;
        Show();
        return new ScrollViewer { Content = page };
    }
}
