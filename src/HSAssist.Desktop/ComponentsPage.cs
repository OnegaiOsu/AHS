using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using HSAssist.Core.Packs;

namespace HSAssist.Desktop;

/// <summary>
/// Settings > Components: the downloadable packs (stem-cleaning model, GPU libraries), whether each is installed,
/// and a download button with progress; and the compute device the models run on.
/// </summary>
public static class ComponentsPage
{
    public static Control Build(Studio studio)
    {
        var page = new StackPanel { Spacing = 12, Margin = new Thickness(20, 16, 20, 16) };
        page.Children.Add(new TextBlock { Text = "Components", FontSize = 15, FontWeight = FontWeight.SemiBold });
        page.Children.Add(new TextBlock
        {
            Text = $"Installed with HSAssist: the drum separator (HTDemucs), the kit-split model (DrumSep) and the beat tracker (Beat This!). Optional packs are downloaded to {studio.State.Paths.DataDir}.",
            FontSize = 11, Foreground = Look.FaintBrush, TextWrapping = TextWrapping.Wrap,
        });
        page.Children.Add(Compute(studio));
        foreach (var pack in studio.State.Packs.Packs) page.Children.Add(Card(studio, pack));
        if (studio.State.Packs.Packs.Count == 0)
            page.Children.Add(new TextBlock { Text = "No pack list found next to the program (packs.json).", Foreground = Look.MutedBrush });
        return new ScrollViewer { Content = page };
    }

    private static Control Compute(Studio studio)
    {
        var text = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var s = studio.State.Sessions;
        text.Text = s.Device == HSAssist.Core.Inference.InferenceDevice.Cuda && s.FallbackReason is null
            ? "Separation runs on the NVIDIA GPU (CUDA) when a song is imported."
            : s.FallbackReason is { } why
                ? $"Separation runs on the CPU: the GPU could not be used ({Short(why)}). It works, but a song takes several times longer."
                : "Separation is set to run on the CPU. It works, but a song takes several times longer.";
        return Frame(new TextBlock { Text = "Compute", FontWeight = FontWeight.SemiBold, FontSize = 12 }, text);
    }

    private static string Short(string s) => s.Length > 140 ? s[..140] + "…" : s;

    private static Control Card(Studio studio, PackInfo pack)
    {
        var state = new TextBlock { FontSize = 12 };
        var button = new Button { Content = "Download", HorizontalAlignment = HorizontalAlignment.Left };
        var bar = new ProgressBar { Minimum = 0, Maximum = 1, IsVisible = false, Height = 6 };
        var detail = new TextBlock { FontSize = 11, Foreground = Look.FaintBrush, TextWrapping = TextWrapping.Wrap };
        CancellationTokenSource? cancel = null;

        void Refresh()
        {
            var status = PackStore.Status(pack, PackStore.RootsOf(pack, studio.State.Paths));
            state.Text = status.State switch
            {
                PackState.Installed => $"Installed ({Size(pack.TotalBytes)})",
                PackState.Partial => $"Partly installed: {Size(status.BytesMissing)} to download",
                PackState.Unavailable => "Not available",
                _ => $"Not installed: {Size(pack.TotalDownloadBytes)} to download",
            };
            state.Foreground = status.State == PackState.Installed ? Look.InkBrush : Look.MutedBrush;
            button.IsVisible = status.State is PackState.Missing or PackState.Partial;
            detail.Text = status.State == PackState.Unavailable ? pack.Disabled : null;
            detail.IsVisible = detail.Text is not null;
        }
        Refresh();

        button.Click += async (_, _) =>
        {
            if (cancel is not null) { cancel.Cancel(); return; }
            cancel = new CancellationTokenSource();
            button.Content = "Cancel";
            bar.IsVisible = true;
            bar.Value = 0;
            detail.IsVisible = true;
            try
            {
                var progress = new Progress<PackProgress>(p =>
                {
                    bar.Value = p.PackSize == 0 ? 0 : (double)p.TotalBytes / p.PackSize;
                    detail.Text = Describe(p);
                });
                await Task.Run(() => new PackDownloader().InstallAsync(pack, PackStore.TargetOf(pack, studio.State.Paths), progress, cancel.Token));
                studio.Say(pack.Kind == PackInfo.Gpu ? $"{pack.Title} installed. Restart HSAssist to use it." : $"{pack.Title} installed.", info: true);
            }
            catch (OperationCanceledException) { studio.Say($"{pack.Title}: download stopped; it continues from where it stopped next time.", info: true); }
            catch (Exception e) when (e is PackDownloadException or PackUnavailableException or IOException or UnauthorizedAccessException)
            {
                studio.Say($"{pack.Title}: {e.Message}");
            }
            finally
            {
                cancel.Dispose();
                cancel = null;
                button.Content = "Download";
                bar.IsVisible = false;
                Refresh();
            }
        };

        return Frame(
            new TextBlock { Text = pack.Title, FontWeight = FontWeight.SemiBold, FontSize = 12 },
            new TextBlock { Text = pack.Description, FontSize = 11, Foreground = Look.MutedBrush, TextWrapping = TextWrapping.Wrap },
            state, button, bar, detail);
    }

    /// <summary>The line under the bar: what is being fetched, from where, how fast, how long is left; or what is happening instead.</summary>
    private static string Describe(PackProgress p)
    {
        string head = $"{Size(p.TotalBytes)} of {Size(p.PackSize)}";
        if (p.Note is { } note) return $"{head}. {p.File}: {note}";
        string line = $"{head}. {p.File} from {p.Source}";
        if (p.BytesPerSecond > 0) line += $" at {Size(p.BytesPerSecond)}/s";
        if (p.Remaining is { } left) line += $", {Left(left)} left";
        return line;
    }

    private static string Left(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : t.TotalMinutes >= 1 ? $"{(int)Math.Ceiling(t.TotalMinutes)} min" : $"{Math.Max(1, (int)t.TotalSeconds)} s";

    private static string Size(double bytes) => bytes >= 1L << 30 ? $"{bytes / (1L << 30):0.0} GB" : bytes >= 1L << 20 ? $"{bytes / (1L << 20):0} MB" : $"{bytes / 1024:0} KB";

    private static Border Frame(params Control[] children)
    {
        var stack = new StackPanel { Spacing = 5 };
        foreach (var c in children) stack.Children.Add(c);
        return new Border { Background = Look.BgBrush, BorderBrush = Look.LineBrush, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(12, 10), Child = stack };
    }
}
