using Avalonia.Controls;
using Avalonia.VisualTree;
using AHS.Core.Audio;
using AHS.Osu;
using AHS.Server;

namespace AHS.Desktop.Tests;

/// <summary>The clip view of a drum lane: its sample's box, and the numbers under it.</summary>
public sealed class ClipViewTests
{
    /// <summary>A sample of 100 s that peaks near its end: the most digits the readout has to show.</summary>
    private static string Long()
    {
        const int rate = 8000, peak = 99 * rate + 7;
        string file = Path.Combine(Ui.Root, "long.wav");
        AudioFile.WriteWav(file, new AudioBuffer(rate, [[.. Enumerable.Range(0, 100 * rate + 5).Select(i => i == peak ? 0.9f : 0.01f)]]));
        return file;
    }

    /// <summary>It shows in the clip view, and the export leaves its start as it is.</summary>
    private static Desk Late()
    {
        var desk = new Desk(project: r => r.LaneSamples["snare"] = [Long()]);
        OsuEndpoints.SetSettings(desk.Project, OsuEndpoints.SettingsOf(desk.Project) with { TrimLatePeaks = false });
        desk.Timeline.SelectTrack("snare");
        desk.Window.ProjectView!.Detail.Show(device: false);
        Ui.Until(() => desk.Seen<SampleBox>().Any(b => b.Measured), "the sample");
        return desk;
    }

    /// <summary>The numbers under a sample, once it is read.</summary>
    private static (double StartMs, double EndMs, double PeakMs) Readout(string file, SampleTrim trim)
    {
        var box = new SampleBox(file, trim);
        Ui.Until(() => box.Measured, "the sample");
        return box.Readout();
    }

    /// <summary>Regression: the readout was as wide as an icon and showed "0-", so nobody could read that the sound comes late.</summary>
    [Fact]
    public void The_whole_readout_shows_also_in_the_smallest_window() => Ui.Run(() =>
    {
        using var desk = Late();
        (desk.Window.Width, desk.Window.Height) = (desk.Window.MinWidth, desk.Window.MinHeight);
        Ui.Pump(100);
        var readout = desk.Seen<Button>().Single(b => (b.Content as string)?.Contains("peak", StringComparison.Ordinal) == true);
        Assert.Equal("0–100000.6 ms   peak +99000.9 ms", readout.Content);
        Assert.Same(Look.ErrorBrush, readout.Foreground);
        var text = readout.GetVisualDescendants().OfType<TextBlock>().Single();
        Assert.InRange(text.TextLayout.WidthIncludingTrailingWhitespace, 100, text.Bounds.Width + 0.5);
        Assert.InRange(desk.At(text, text.Bounds.Width, 0).X, desk.At(readout, 0, 0).X, desk.At(readout, readout.Bounds.Width, 0).X);
        // And Reset beside it is still in the window.
        var reset = desk.Seen<Button>().Single(b => b.Content as string == "Reset");
        Assert.InRange(desk.At(reset, reset.Bounds.Width, 0).X, 0, desk.Window.Width);
        Assert.True(desk.At(reset, 0, 0).X >= desk.At(readout, readout.Bounds.Width, 0).X);
    });

    /// <summary>Regression: the peak was looked for in the columns of the wave, which are 10 ms each here, and one at the very start read as late.</summary>
    [Fact]
    public void The_peak_of_a_long_sample_is_told_to_the_tenth_of_a_ms() => Ui.Run(() =>
    {
        const int rate = 44100;
        string At(int peak)
        {
            string file = Path.Combine(Ui.Root, $"peak at {peak}.wav");
            AudioFile.WriteWav(file, new AudioBuffer(rate, [[.. Enumerable.Range(0, 12 * rate).Select(i => i == peak ? 0.9f : 0.01f)]]));
            return file;
        }
        Assert.Equal((0, 12000, 0), Readout(At(0), new SampleTrim()));
        Assert.Equal(4.9, Readout(At(216), new SampleTrim()).PeakMs, 1);
        Assert.Equal(1.9, Readout(At(216), new SampleTrim { StartMs = 3 }).PeakMs, 1);
        // Cut off before the peak: what is left is as loud everywhere.
        Assert.Equal(0, Readout(At(216), new SampleTrim { EndMs = 4 }).PeakMs);
    });

    [Fact]
    public void A_click_on_the_readout_says_what_the_peak_means() => Ui.Run(() =>
    {
        using var desk = Late();
        Ui.Pump(100);
        var readout = desk.Seen<Button>().Single(b => (b.Content as string)?.Contains("peak", StringComparison.Ordinal) == true);
        desk.Click(readout, readout.Bounds.Width - 5, 8);        // on the peak itself, at its end
        Ui.Pump(100);
        Assert.Contains(desk.Seen<TextBlock>(), t => t.Text == "Late in the map");
    });
}
