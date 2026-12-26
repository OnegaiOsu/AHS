using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using HSAssist.Core.Inference;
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
        page.Children.Add(new TextBlock { Text = "Components", FontSize = TextSize.Title, FontWeight = FontWeight.SemiBold });
        page.Children.Add(new TextBlock
        {
            Text = "Included: HTDemucs, DrumSep and Beat This!",
            FontSize = TextSize.Text, Foreground = Look.MutedBrush, TextWrapping = TextWrapping.Wrap,
        });
        ToolTip.SetTip(page.Children[^1], $"Packs are saved in {studio.State.Paths.DataDir}");
        page.Children.Add(Compute(studio));
        foreach (var pack in studio.State.Packs.Packs) page.Children.Add(Card(studio, pack));
        if (studio.State.Packs.Packs.Count == 0)
            page.Children.Add(new TextBlock { Text = "No pack list (packs.json is missing)", Foreground = Look.MutedBrush });
        return new ScrollViewer { Content = page };
    }

    private static Control Compute(Studio studio)
    {
        var text = new TextBlock { FontSize = TextSize.Text, TextWrapping = TextWrapping.Wrap };
        var s = studio.State.Sessions;
        text.Text = s.Device == HSAssist.Core.Inference.InferenceDevice.Cuda && s.FallbackReason is null
            ? "NVIDIA GPU (CUDA)"
            : s.FallbackReason is { } why
                ? $"CPU, several times slower. The GPU could not be used: {Short(why)}"
                : "CPU, several times slower";
        return Frame(new TextBlock { Text = "Stem separation runs on", FontWeight = FontWeight.SemiBold }, text);
    }

    private static string Short(string s) => s.Length > 140 ? s[..140] + "…" : s;

    private static Control Card(Studio studio, PackInfo pack)
    {
        var state = new TextBlock { FontSize = TextSize.Text, VerticalAlignment = VerticalAlignment.Center };
        var button = new Button { Content = "Download", VerticalAlignment = VerticalAlignment.Center };
        var bar = new ProgressBar { Minimum = 0, Maximum = 1, IsVisible = false, Height = 6 };
        var detail = new TextBlock { FontSize = TextSize.Text, Foreground = Look.MutedBrush, TextWrapping = TextWrapping.Wrap };
        var tick = Icons.Get("check", 13, Look.PositiveBrush);
        var head = new DockPanel { MinHeight = 28 };
        var downloads = studio.Downloads;
        PackStatus? status = null;
        bool asked = false;
        Gpu.Fit card = Gpu.Fit.Fits;

        void Show()
        {
            // What is on disk is looked at once, and again when a download has ended.
            bool now = downloads.Asked(pack), runs = downloads.Current == pack;
            if (status is null || asked && !now) status = PackStore.Status(pack, PackStore.RootsOf(pack, studio.State.Paths));
            asked = now;
            state.Text = runs ? "Downloading" : now ? "Waits for the other one" : status.State switch
            {
                PackState.Installed => $"Installed · {Size(pack.TotalBytes)}",
                PackState.Partial => $"Partly installed · {Size(status.BytesMissing)} left",
                PackState.Unavailable => "Not available",
                _ => $"{Size(pack.TotalDownloadBytes)} to download",
            };
            tick.IsVisible = !now && status.State == PackState.Installed;
            state.Foreground = tick.IsVisible ? Look.PositiveBrush : Look.MutedBrush;
            button.Content = now ? "Cancel" : "Download";
            button.IsVisible = now || status.State is PackState.Missing or PackState.Partial;
            bar.IsVisible = runs;
            bar.Value = runs && downloads.Progress is { PackSize: > 0 } p ? (double)p.TotalBytes / p.PackSize : 0;
            string? error = now ? null : downloads.ErrorOf(pack);
            detail.Text = error ?? (runs ? downloads.Lost ?? (downloads.Progress is { } got ? Describe(got) : null)
                : status.State == PackState.Unavailable ? pack.Disabled
                : status.State == PackState.Installed ? null
                : card switch
                {
                    Gpu.Fit.NoCard => "Needs an NVIDIA graphics card, which this PC does not have.",
                    Gpu.Fit.OldCard => "Needs a GTX 16 or RTX card. This PC's is older.",
                    Gpu.Fit.OldDriver => $"Needs NVIDIA driver {Gpu.Driver} or newer, so update yours too.",
                    _ => null,
                });
            detail.Foreground = error is null ? Look.MutedBrush : Look.ErrorBrush;
            detail.IsVisible = detail.Text is not null;
        }
        Show();
        // Settings is built anew each time it opens: listen only while the page is shown.
        head.AttachedToVisualTree += (_, _) =>
        {
            downloads.Changed += Show;
            Show();
            _ = Task.Run(() => { var fit = studio.GraphicsCard(); Dispatcher.UIThread.Post(() => { card = fit; Show(); }); });
        };
        head.DetachedFromVisualTree += (_, _) => downloads.Changed -= Show;
        button.Click += (_, _) => { if (downloads.Asked(pack)) downloads.Stop(pack); else downloads.Start(pack); };

        // The pack's name on the left; its state and the download button on the right of the same line.
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { tick, state, button } };
        DockPanel.SetDock(right, Dock.Right);
        head.Children.Add(right);
        head.Children.Add(new TextBlock { Text = pack.Title, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        return Frame(head, new TextBlock { Text = pack.Description, FontSize = TextSize.Text, Foreground = Look.MutedBrush, TextWrapping = TextWrapping.Wrap }, bar, detail);
    }

    /// <summary>The line under the bar: what is being fetched, from where, how fast, how long is left; or what is happening instead.</summary>
    internal static string Describe(PackProgress p)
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

    internal static string Size(double bytes) => bytes >= 1L << 30 ? $"{bytes / (1L << 30):0.0} GB" : bytes >= 1L << 20 ? $"{bytes / (1L << 20):0} MB" : $"{bytes / 1024:0} KB";

    internal static Border Frame(params Control[] children)
    {
        var stack = new StackPanel { Spacing = 5 };
        foreach (var c in children) stack.Children.Add(c);
        return new Border { Background = Look.BgBrush, BorderBrush = Look.LineBrush, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(12, 10), Child = stack };
    }
}
