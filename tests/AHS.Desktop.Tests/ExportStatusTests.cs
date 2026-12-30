using System.Globalization;
using Avalonia.Controls;
using Avalonia.VisualTree;
using AHS.Osu;
using AHS.Plugins;
using AHS.Server;

namespace AHS.Desktop.Tests;

/// <summary>The line under the export window's bar: the stage, the track, how much is left, the time left and the memory in use.</summary>
public sealed class ExportStatusTests
{
    /// <summary>The project's MIDI track plays this many notes, each other than the next, on a plug-in that takes so long for each, in a mapset of its own.</summary>
    private static void Synth(Desk d, int notes, int ms)
    {
        string track = d.Studio.Midi.Tracks[0].Id;
        d.Studio.Midi.SetClips(track, [new MidiClip("c1", 0, 60, [.. Enumerable.Range(0, notes).Select(i => new MidiNote(1 + i, 0.1, 30 + i, 0.8))])]);
        d.PutChain("midi:" + track, new LaneChain([]) { Instrument = d.Plugin("instrument", "Synth"), WarmupMs = ms });
        string mapset = Path.Combine(d.Project.OutDir, "made up mapset");
        Directory.CreateDirectory(mapset);
        File.WriteAllText(Path.Combine(mapset, "a.osu"), ("osu file format v14\n\n[General]\nAudioFilename: a.mp3\nMode: 0\n\n[Metadata]\nVersion:hs\n\n[Difficulty]\nOverallDifficulty:5\nSliderMultiplier:1.4\nSliderTickRate:1\n\n"
            + "[TimingPoints]\n0,500,4,3,1,100,1,0\n\n[HitObjects]\n" + string.Concat(Enumerable.Range(0, 60).Select(i => $"256,192,{i * 1000},1,0,0:0:0:0:\n"))).ReplaceLineEndings("\r\n"));
        OsuEndpoints.SetSettings(d.Project, OsuEndpoints.SettingsOf(d.Project) with { MapsetFolder = mapset, Difficulties = ["a.osu"] });
    }

    private static Hand Open(Desk d)
    {
        var dialog = new ExportDialog(d.Studio);
        dialog.Show();
        (dialog.Width, dialog.Height) = (dialog.MinWidth, dialog.MinHeight);
        Ui.Pump(100);
        return new Hand(dialog);
    }

    private static void Click(Hand h, string begins) =>
        h.Click(h.Seen<Button>().Single(b => b is not CheckBox && (b.Content as string)?.StartsWith(begins, StringComparison.Ordinal) == true), 10, 10);

    /// <summary>The line's texts now, and where each begins.</summary>
    private static (string?[] Text, double[] X) Line(Hand h)
    {
        var texts = h.Seen<ExportStatus>().Single().Children.OfType<TextBlock>().ToList();
        return ([.. texts.Select(t => t.Text)], [.. texts.Select(t => t.Bounds.X)]);
    }

    private static int? Number(string? text) => text is null || !char.IsAsciiDigit(text[0]) ? null : int.Parse(text.Split(' ')[0], NumberStyles.AllowThousands, CultureInfo.InvariantCulture);

    [Fact]
    public void A_dry_run_says_what_it_is_at_and_how_much_is_left_and_nothing_moves() => Ui.Run(() =>
    {
        using var d = new Desk(midiTracks: 1);
        Synth(d, 16, 250);
        d.Studio.Plugins.Limits.Most = 2;
        d.Studio.Plugins.Limits.FreeMemory = () => 64L << 30;
        var h = Open(d);
        var seen = new List<(string?[] Text, double[] X)>();
        int jobs = 0;
        void Look()
        {
            if (d.Studio.Job is null) return;
            jobs++;
            h.Window.UpdateLayout();
            seen.Add(Line(h));
        }
        Click(h, "Dry run");
        d.Studio.JobChanged += Look;             // after the window's own
        Ui.Until(() => seen.Any(s => s.Text[0] == "Rendering sounds" && Number(s.Text[2]) <= 8), "half of them", 30);
        if (Environment.GetEnvironmentVariable("AHS_PICTURES") is { Length: > 0 } pictures) h.Picture(Path.Combine(pictures, "export-progress.png"));
        Ui.Until(() => h.Seen<TextBlock>().Any(t => t.Text == "Dry run done"), "the dry run's result", 30);
        d.Studio.JobChanged -= Look;

        var rendering = seen.Where(s => s.Text[0] == "Rendering sounds").Select(s => s.Text).ToList();
        Assert.True(rendering.Count >= 5);
        Assert.All(rendering, t => Assert.Equal(d.Studio.Midi.Tracks[0].Name, t[1]));
        Assert.Equal("16 sounds left", rendering[0][2]);
        Assert.All(rendering, t => Assert.EndsWith(" in use", t[4]));
        Assert.All(seen.GroupBy(s => s.Text[0]), stage =>
        {
            var left = stage.Select(s => Number(s.Text[2])).OfType<int>().ToList();
            Assert.Equal(left.OrderDescending(), left);
        });
        Assert.Single(seen.Select(s => string.Join(' ', s.X)).Distinct());
        // A few looks a second, however much is done in one.
        Assert.True(jobs < 60, $"{jobs} changes");
        h.Window.Close();
    });

    [Fact]
    public void A_cancelled_dry_run_says_so_and_no_time() => Ui.Run(() =>
    {
        using var d = new Desk(midiTracks: 1);
        // Far more than it gets to: the time is there after three seconds at the earliest, and only while there is enough left to go by.
        Synth(d, 40, 300);
        d.Studio.Plugins.Limits.Most = 1;
        var h = Open(d);
        var cancelling = new List<string?[]>();
        Click(h, "Dry run");
        d.Studio.JobChanged += () => { if (d.Studio.Job is { Cancelling: true }) cancelling.Add(Line(h).Text); };
        Ui.Until(() => h.Seen<ExportStatus>().Any() && Line(h).Text[3] is not null, "the time left", 30);
        Click(h, "Cancel");
        Ui.Until(() => h.Seen<TextBlock>().Any(t => t.Text == "Dry run cancelled."), "the end of it");
        Assert.NotEmpty(cancelling);
        Assert.All(cancelling, t => Assert.Equal(("Cancelling", null, null), (t[0], t[1], t[3])));
        h.Window.Close();
    });

    /// <summary>The longest each can say, in the window at its smallest.</summary>
    [Fact]
    public void Each_text_has_the_room_it_needs() => Ui.Run(() =>
    {
        var status = new ExportStatus();
        var window = new Window { Width = 740, Height = 480, Content = new Border { Padding = new(24, 24), Child = status } };
        window.Show();
        foreach (var stage in Enum.GetValues<ExportStage>())
            foreach (double seconds in new[] { 3, 8, 55, 60, 19 * 60.0, 55 * 60, 5400, 12 * 3600 - 700 })
            {
                status.Show(new(stage, "A track with a long name", 88888, seconds, 0.5), 188L << 30);
                window.UpdateLayout();
                foreach (var text in status.Children.OfType<TextBlock>())
                {
                    if (ToolTip.GetTip(text) is not null) continue;
                    var whole = new TextBlock { Text = text.Text, FontSize = text.FontSize, FontFamily = text.FontFamily };
                    whole.Measure(Avalonia.Size.Infinity);
                    Assert.True(whole.DesiredSize.Width <= text.Bounds.Width + 0.5, $"\"{text.Text}\" needs {whole.DesiredSize.Width:0} of {text.Bounds.Width:0}");
                }
            }
        window.Close();
    });

    [Theory]
    [InlineData(0.0, "a few seconds left")]
    [InlineData(6.9, "a few seconds left")]
    [InlineData(7.0, "about 10 s left")]
    [InlineData(54.0, "about 50 s left")]
    [InlineData(56.0, "about 1 min left")]
    [InlineData(230.0, "about 4 min left")]
    [InlineData(876.0, "about 15 min left")]
    [InlineData(1500.0, "about 25 min left")]
    [InlineData(3590.0, "about 1 h left")]
    [InlineData(5300.0, "about 1 h 30 min left")]
    [InlineData(7250.0, "about 2 h left")]
    public void The_time_left_is_said_as_roughly_as_it_is_known(double seconds, string said) => Assert.Equal(said, new ExportStatus.TimeLeft().Say(seconds));

    [Fact]
    public void Between_two_numbers_the_time_left_stays_with_the_one_it_said()
    {
        var words = new ExportStatus.TimeLeft();
        Assert.Equal("about 4 min left", words.Say(212));
        Assert.All(new double[] { 208, 213, 207, 211 }, s => Assert.Equal("about 4 min left", words.Say(s)));
        Assert.Equal("about 3 min left", words.Say(190));
        Assert.Null(words.Say(null));
        // Down to the end it is never said that nothing is left.
        Assert.All(Enumerable.Range(0, 400), i => Assert.DoesNotContain(" 0 ", words.Say(40 - i / 10.0)));
    }
}
