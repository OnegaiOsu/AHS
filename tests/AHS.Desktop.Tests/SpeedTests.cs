using Avalonia.Controls;
using Avalonia.Input;
using HSAssist.Desktop;

namespace HSAssist.Desktop.Tests;

/// <summary>Playback slowed down, from the window: the button beside the tempo, its key, the playhead, and hits tapped in while it is slow.</summary>
public sealed class SpeedTests
{
    private static Button Box(Desk desk) => desk.Seen<Button>().First(b => b.Content is string text && text.EndsWith(" %", StringComparison.Ordinal) && ToolTip.GetTip(b) is string tip && tip.StartsWith("Playback speed", StringComparison.Ordinal));

    /// <summary>For a look at it, where a folder for that is given.</summary>
    private static void Picture(Hand h, string name)
    {
        if (Environment.GetEnvironmentVariable("HSASSIST_PICTURES") is { Length: > 0 } pictures) h.Picture(Path.Combine(pictures, name + ".png"));
    }

    [Fact]
    public void The_speed_is_picked_beside_the_tempo_and_T_goes_there_and_back() => Ui.Run(() =>
    {
        using var desk = new Desk();
        Assert.Equal("100 %", Box(desk).Content);
        Assert.Equal(1, desk.Studio.Mix().Speed);
        desk.Click(Box(desk), 10, 10);
        Assert.Equal(["100 %", "90 %", "75 %", "60 %", "50 %"], desk.Seen<MenuItem>().Select(i => i.Header).OfType<string>().Where(h => h.EndsWith(" %", StringComparison.Ordinal)));
        Picture(desk, "speed 1 menu");
        desk.Click(desk.Item("50 %"), 10, 10);
        Assert.Equal((0.5, "50 %"), (desk.Studio.Mix().Speed, Box(desk).Content));
        Picture(desk, "speed 2 at 50");
        desk.Press(Key.T);
        Assert.Equal((1.0, "100 %"), (desk.Studio.Mix().Speed, Box(desk).Content));
        desk.Press(Key.T);
        Assert.Equal((0.5, "50 %"), (desk.Studio.Mix().Speed, Box(desk).Content));

        // In a narrow window it stays as long as the song is slowed down.
        desk.Window.Width = 1;
        Ui.Pump(300);
        Assert.True(Box(desk).IsVisible);
        double needed = desk.Window.Width;
        desk.Press(Key.T);
        Ui.Pump(300);
        desk.Window.Width = 1;
        Ui.Pump(300);
        Assert.DoesNotContain(desk.Seen<Button>(), b => b.Content is "100 %");
        Assert.True(desk.Window.Width < needed, $"{desk.Window.Width} is not less than {needed}");
    });

    [Fact]
    public void The_playhead_goes_at_the_songs_speed_and_a_tap_lands_where_the_song_was() => Ui.Run(() =>
    {
        using var desk = new Desk();
        desk.AddEffect("kick", "Echo");              // the stand-in writes beside it
        desk.Studio.SetSpeed(0.5);
        desk.Editing.Armed.Add("kick");
        desk.Studio.Recording = desk.Studio.RecordOn = true;
        int before = desk.Project.Refine.Corrections["kick"].Hits.Count;
        desk.StartAt(10);
        desk.Press(Key.Space);
        Ui.Until(() => desk.Studio.Status?.Playing == true && desk.Timeline.PlayheadTime() > 10.2, "the song");
        double at = desk.Timeline.PlayheadTime();
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        Ui.Pump(1000);
        double gone = desk.Timeline.PlayheadTime() - at, passed = System.Diagnostics.Stopwatch.GetElapsedTime(now).TotalSeconds;
        Assert.InRange(gone / passed, 0.45, 0.55);

        // Half a second late, by the tap offset: a quarter of a second of the song.
        var settings = HSAssist.Server.AppSettings.Load();
        (settings with { RecordOffsetMs = 500 }).Save();
        double tapped = desk.Timeline.PlayheadTime();
        desk.Press(Key.D1);
        double after = desk.Timeline.PlayheadTime();
        desk.Press(Key.Space);
        Ui.Until(() => desk.Project.Refine.Corrections["kick"].Hits.Count == before + 1, "the take");
        Assert.InRange(desk.Project.Refine.Corrections["kick"].Hits.Max(h => h.Time % 1 == 0 ? 0 : h.Time), tapped - 0.25 - 0.02, after - 0.25 + 0.02);
        Assert.Contains("speed 0.5", desk.HostLog());
    });
}
