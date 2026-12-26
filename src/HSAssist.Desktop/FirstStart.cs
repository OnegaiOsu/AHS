using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HSAssist.Core.Inference;
using HSAssist.Core.Packs;
using HSAssist.Osu;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>
/// The first start: where osu! and the samples are, and the downloads an NVIDIA card can use, none of them ticked. Whichever way
/// it is closed it does not come again: all of it is in Settings too.
/// </summary>
public sealed class FirstStart : Window
{
    /// <summary>Shows it over the main window and waits until it is closed.</summary>
    public static async Task Show(Studio studio, Window owner)
    {
        var (card, songs) = await Task.Run(() => (studio.GraphicsCard(), OsuInstall.SongsFolder()));
        await new FirstStart(studio, card, songs).Scaled(owner).ShowDialog(owner);
    }

    /// <param name="card">Whether the graphics card can use the downloads.</param>
    /// <param name="songs">The osu! Songs folder that was found.</param>
    internal FirstStart(Studio studio, Gpu.Fit card, string? songs)
    {
        Title = "AHS";
        Width = 620;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        Background = Look.SurfaceBrush;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var songsText = new TextBox { Text = songs ?? "" };
        var samplesText = new TextBox { AcceptsReturn = true, Height = 72, PlaceholderText = "One per line" };
        var songsField = new SettingsDialog.FolderField(songsText, "The osu! Songs folder");
        var samplesField = new SettingsDialog.FolderField(samplesText, "A sample folder");
        var page = new StackPanel { Spacing = 14, Margin = new Thickness(20, 16, 20, 16) };
        page.Children.Add(SettingsDialog.Heading("Set up AHS"));
        page.Children.Add(SettingsDialog.Row("osu! Songs", songsField, songs is null ? "osu! was not found. Pick its Songs folder, or leave this empty." : "Found on this PC."));
        page.Children.Add(SettingsDialog.Row("Sample folders", samplesField, "Your one-shots, for the browser and the closest sounds."));

        // Only what this PC can use and does not have.
        var packs = card is Gpu.Fit.Fits or Gpu.Fit.OldDriver
            ? studio.State.Packs.Packs.Where(p => PackStore.Status(p, PackStore.RootsOf(p, studio.State.Paths)).State is PackState.Missing or PackState.Partial).OrderBy(p => p.Kind != PackInfo.Gpu).ToList() : [];
        var boxes = packs.Select(p => (Pack: p, Box: new CheckBox { Content = $"{p.Title} · {ComponentsPage.Size(p.TotalDownloadBytes)}" })).ToList();
        if (boxes.Count > 0)
        {
            var list = new StackPanel { Spacing = 2 };
            foreach (var (pack, box) in boxes)
            {
                list.Children.Add(box);
                list.Children.Add(new TextBlock { Text = pack.Description, FontSize = TextSize.Text, Foreground = Look.MutedBrush, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(28, 0, 0, 6) });
            }
            // The models run on the GPU pack.
            if (boxes.Find(b => b.Pack.Kind == PackInfo.Gpu).Box is { } gpu)
                foreach (var (_, box) in boxes.Where(b => b.Box != gpu))
                {
                    box.IsCheckedChanged += (_, _) => { if (box.IsChecked == true) gpu.IsChecked = true; };
                    gpu.IsCheckedChanged += (_, _) => { if (gpu.IsChecked != true) box.IsChecked = false; };
                }
            string driver = card == Gpu.Fit.OldDriver ? $" The GPU pack needs NVIDIA driver {Gpu.Driver} or newer, so update yours too." : "";
            page.Children.Add(SettingsDialog.Row("Downloads", list, $"They run in the background and go on after a restart.{driver}"));
        }

        var done = new Button { Content = "Done", Classes = { "primary" } };
        var skip = new Button { Content = "Skip" };
        skip.Click += (_, _) => Close();
        done.Click += (_, _) =>
        {
            if (!songsField.Check() | !samplesField.Check()) return;
            (AppSettings.Load() with { OsuSongsFolder = songsField.Lines().FirstOrDefault(), SampleFolders = samplesField.Lines() }).Save();
            studio.UseSampleFolders(samplesField.Lines());
            studio.Downloads.Start([.. boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Pack)]);
            Close();
        };
        // The settings are there from now on, so this was the first start.
        Closed += (_, _) => { if (!File.Exists(AppSettings.FilePath)) AppSettings.Load().Save(); };
        DialogKeys.Attach(this, enter: done);
        var foot = new DockPanel();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { skip, done } };
        DockPanel.SetDock(buttons, Dock.Right);
        foot.Children.Add(buttons);
        foot.Children.Add(new TextBlock { Text = "All of this is in Settings too.", FontSize = TextSize.Text, Foreground = Look.MutedBrush, VerticalAlignment = VerticalAlignment.Center });
        page.Children.Add(foot);
        Content = page;
    }
}
