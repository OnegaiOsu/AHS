using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using AHS.Core.Audio;
using AHS.Osu;
using AHS.Plugins;
using AHS.Server;
using AHS.Tests;

namespace AHS.Desktop.Tests;

public sealed class ExportDialogTests
{
    private static Hand Open(Desk d)
    {
        var dialog = new ExportDialog(d.Studio);
        dialog.Show();
        Ui.Pump(100);
        return new Hand(dialog);
    }

    /// <summary>A track's row in the table: its name's place, and its lists.</summary>
    private static (TextBlock Name, ComboBox Set, ComboBox Sound, ComboBox Length) Row(Hand h, string name)
    {
        var text = h.Seen<TextBlock>().Single(t => t.Text == name);
        var row = text.GetVisualAncestors().OfType<Grid>().First();
        var lists = row.Children.OfType<ComboBox>().ToList();
        return (text, lists[0], lists[1], lists[2]);
    }

    private static void Pick(Hand h, ComboBox list, string item)
    {
        h.Click(list, 30, list.Bounds.Height / 2);
        Ui.Pump(100);
        Assert.True(list.IsDropDownOpen);
        var entry = h.Seen<ComboBoxItem>().Single(i => i.Content is string text && (text == item || text.StartsWith(item + " (", StringComparison.Ordinal)));
        h.Click(entry, 20, entry.Bounds.Height / 2);
        Ui.Pump(100);
    }

    /// <summary>A mapset with one difficulty, picked and ticked. Its last object ends at 60 s: osu! allows it 14.5 MB.</summary>
    private static string Mapset(Desk d, int songBytes = 2 * 1024 * 1024, params int[] circles)
    {
        string mapset = Path.Combine(d.Project.OutDir, "made up mapset"), map = Path.Combine(mapset, "a - b (c) [hs].osu");
        Directory.CreateDirectory(mapset);
        File.WriteAllText(map, """
            osu file format v14

            [General]
            AudioFilename: audio.mp3
            Mode: 0

            [Metadata]
            Title:b
            Artist:a
            Creator:c
            Version:hs

            [Difficulty]
            SliderMultiplier:1.4
            SliderTickRate:1

            [Events]
            0,0,"bg.jpg",0,0

            [TimingPoints]
            0,500,4,3,1,100,1,0

            [HitObjects]

            """.ReplaceLineEndings("\r\n") + string.Concat((circles.Length > 0 ? circles : [1000, 2500, 60000]).Select(ms => $"256,192,{ms},1,0,0:0:0:0:\r\n")));
        foreach (var (name, bytes) in new[] { ("audio.mp3", songBytes), ("bg.jpg", 300 * 1024) })
        {
            var data = new byte[bytes];
            new Random(bytes).NextBytes(data);
            File.WriteAllBytes(Path.Combine(mapset, name), data);
        }
        OsuEndpoints.SetSettings(d.Project, OsuEndpoints.SettingsOf(d.Project) with { MapsetFolder = mapset, Difficulties = [Path.GetFileName(map)] });
        return mapset;
    }

    private static void Picture(Hand h, string name)
    {
        if (Environment.GetEnvironmentVariable("AHS_PICTURES") is { Length: > 0 } pictures) h.Picture(Path.Combine(pictures, name + ".png"));
    }

    private static Button Button(Hand h, string begins) => h.Seen<Button>().Single(b => b is not CheckBox && (b.Content as string)?.StartsWith(begins, StringComparison.Ordinal) == true);

    private static string Figure(Hand h) => h.Seen<SizeGauge>().Single().GetVisualDescendants().OfType<TextBlock>().First().Text ?? "";

    private static void DryRun(Hand h)
    {
        h.Click(Button(h, "Dry run"), 10, 10);
        Ui.Until(() => h.Seen<TextBlock>().Any(t => t.Text == "Dry run done"), "the dry run's result", 30);
    }

    [Fact]
    public void The_bar_says_what_the_mapset_takes_and_the_length_lists_what_they_would_save() => Ui.Run(() =>
    {
        // The hat's sound lasts 3 s and does not pack: 0.5 MB.
        string pad = Path.Combine(Ui.Root, "long hat.wav");
        var random = new Random(3);
        float[] noise = [.. Enumerable.Range(0, 3 * 44100).Select(_ => (float)(random.NextDouble() - 0.5))];
        SoundFiles.Write(pad, SoundFiles.Wav, new AudioBuffer(44100, [noise, noise[1..].Append(0).ToArray()]));
        using var d = new Desk(project: r => r.LaneSamples["hat"] = [pad]);
        string mapset = Mapset(d);
        var h = Open(d);
        Ui.Until(() => Figure(h) == "2.3 of 14.5 MB now", "the mapset's size");
        Assert.Equal("Whole", Row(h, "Closed hat").Length.SelectedItem);
        Picture(h, "export 1 now");

        DryRun(h);
        Ui.Until(() => Figure(h).EndsWith(" of 14.5 MB after writing", StringComparison.Ordinal), "the size after the dry run");
        static double Megabytes(string figure) => double.Parse(figure.Split(' ').First(word => char.IsDigit(word[0])), System.Globalization.CultureInfo.InvariantCulture);
        double whole = Megabytes(Figure(h));
        Assert.InRange(whole, 3, 5);
        Assert.Equal(("Whole (3.0 s)", "Whole (0.05 s)"), (Row(h, "Closed hat").Length.SelectedItem, Row(h, "Kick").Length.SelectedItem));
        Picture(h, "export 2 dry run");

        // The kick has nothing to save, the hat two thirds.
        var list = Row(h, "Closed hat").Length;
        h.Click(list, 30, list.Bounds.Height / 2);
        Ui.Pump(100);
        string[] offered = [.. h.Seen<ComboBoxItem>().Select(i => (string)i.Content!)];
        Assert.Equal(["Whole (3.0 s)", "Up to 5 s", "Up to 3 s"], offered[..3]);
        Assert.Matches(@"^Up to 1 s \(−[0-9]+ KB\)$", offered[5]);
        Picture(h, "export 3 lengths");
        h.Press(Key.Escape);
        Pick(h, Row(h, "Closed hat").Length, "Up to 1 s");
        Assert.Equal(1, OsuEndpoints.SettingsOf(d.Project).Limits["hat"]);
        Ui.Until(() => Figure(h).StartsWith("About ", StringComparison.Ordinal), "the size with the limit");
        double about = Megabytes(Figure(h));
        Assert.Contains(h.Seen<TextBlock>(), t => t.Text == "Out of date. Run it again");
        Assert.StartsWith("Up to 1 s (−", Row(h, "Closed hat").Length.SelectedItem as string);
        Picture(h, "export 4 limit");

        DryRun(h);
        Ui.Until(() => !Figure(h).StartsWith("About ", StringComparison.Ordinal), "the size after the second dry run");
        string measured = Figure(h);
        double cut = Megabytes(measured);
        Assert.InRange(cut, 2.3, whole - 0.5);
        Assert.InRange(about, cut - 0.25, cut + 0.25);
        h.Click(Button(h, "Write "), 10, 10);
        Ui.Until(() => Figure(h) == measured.Replace("after writing", "now"), "the size of the written mapset");
        Assert.Contains(Directory.GetFiles(mapset, "*.wav"), f => Math.Abs(AudioFile.Read(f).DurationSeconds - 1) < 0.001);
        // The backup back: what the dry run made is not in the mapset any more, and would be again.
        h.Click(Button(h, "Restore the mapset"), 10, 10);
        Ui.Until(() => Figure(h) == "About " + measured, "the size after the backup is back");
        Assert.Empty(Directory.GetFiles(mapset, "*.wav"));

        // Whole again. A mapset that is not there has no size.
        Pick(h, Row(h, "Closed hat").Length, "Whole");
        Assert.Empty(OsuEndpoints.SettingsOf(d.Project).Limits);
        h.Window.Close();
        Directory.Move(mapset, mapset + " away");
        h = Open(d);
        Ui.Pump(200);
        Assert.Equal("", Figure(h));
        h.Window.Close();
    });

    private static string[] Times(Hand h) => [.. h.Seen<Button>().Select(b => b.Content as string ?? "").Where(t => t.Length == 9 && t[2] == ':' && t[5] == ':')];

    /// <summary>
    /// The clicks no hit lands on, each a button that shows it in the timeline. The list is there again when the window opens
    /// again, less what got a hit; the dry run can still be written as long as nothing changed.
    /// </summary>
    [Fact]
    public void A_click_without_a_sound_is_a_button_that_goes_there() => Ui.Run(() =>
    {
        using var d = new Desk();
        // Hits are on every quarter of a second, the last at 59.75.
        string mapset = Mapset(d, circles: [1000, 1060, 2500, 42610, 60000]);
        var h = Open(d);
        Assert.Empty(Times(h));
        DryRun(h);
        Assert.Equal(["00:01:060", "00:42:610", "01:00:000"], Times(h));
        Assert.Contains(h.Seen<TextBlock>(), t => t.Text == "3 of 5");
        Picture(h, "export 7 clicks");
        h.Window.Close();

        // From the main window, as the user does it: the timeline shows the place, and hits land there.
        d.Timeline.View.ZoomBy(30, 0);
        d.Press(Key.R, RawInputModifiers.Control | RawInputModifiers.Shift);
        Hand Opened() { Ui.Until(() => d.Window.OwnedWindows.Count == 1, "the export window"); return new Hand(d.Window.OwnedWindows[0]); }
        h = Opened();
        Assert.Contains(h.Seen<TextBlock>(), t => t.Text == "Dry run done");
        var go = Button(h, "00:42:610");
        h.Click(go, go.Bounds.Width / 2, go.Bounds.Height / 2);
        Ui.Until(() => d.Window.OwnedWindows.Count == 0, "the window to close");
        Ui.Pump(50);
        Assert.Equal(42.61, d.Timeline.StartPoint(), 6);
        Assert.InRange(d.Timeline.View.X(42.61), 0, d.Timeline.View.Width);

        // Nothing changed: it can be written, and the click is marked.
        d.Press(Key.R, RawInputModifiers.Control | RawInputModifiers.Shift);
        h = Opened();
        Assert.NotNull(Button(h, "Write "));
        Assert.Equal((Look.AccentSoftBrush, true), (Button(h, "00:42:610").Background, Button(h, "00:01:060").Background != Look.AccentSoftBrush));
        h.Press(Key.Escape);

        // It got a hit.
        d.Project.AddHits("kick", [42.612]);
        d.Studio.Changed();
        d.Press(Key.R, RawInputModifiers.Control | RawInputModifiers.Shift);
        h = Opened();
        Ui.Until(() => Times(h).Length == 2, "the list without it");
        Assert.Equal(["00:01:060", "01:00:000"], Times(h));
        Assert.Contains(h.Seen<TextBlock>(), t => t.Text == "2 of 5");
        Assert.DoesNotContain(h.Seen<TextBlock>(), t => t.Text == "Dry run done");
        Assert.DoesNotContain(h.Seen<Button>(), b => b is not CheckBox && (b.Content as string)?.StartsWith("Write ", StringComparison.Ordinal) == true);
        h.Press(Key.Escape);

        // The map got two more circles in osu!, one of them on a hit.
        File.AppendAllText(Directory.EnumerateFiles(mapset, "*.osu").Single(), "256,192,61000,1,0,0:0:0:0:\r\n256,192,3000,1,0,0:0:0:0:\r\n");
        d.Press(Key.R, RawInputModifiers.Control | RawInputModifiers.Shift);
        h = Opened();
        Ui.Until(() => Times(h).Length == 3, "the map as it is now");
        Assert.Equal(["00:01:060", "01:00:000", "01:01:000"], Times(h));
        Assert.Contains(h.Seen<TextBlock>(), t => t.Text == "3 of 7");
        // Only of difficulties that are ticked.
        var tick = h.Seen<CheckBox>().Single(b => (b.Content as string)?.StartsWith("hs ", StringComparison.Ordinal) == true);
        h.Click(tick, 8, tick.Bounds.Height / 2);
        Assert.Empty(Times(h));
        h.Press(Key.Escape);
    });

    /// <summary>Writing runs beside the window, which says how far it is and stays open until it is done; so does putting the backup back.</summary>
    [Fact]
    public void Writing_shows_its_bar_and_keeps_the_window_open_until_it_is_done() => Ui.Run(() =>
    {
        using var d = new Desk();
        string mapset = Mapset(d);
        var h = Open(d);
        DryRun(h);
        int undo = d.Studio.History.Steps;
        void Works(string button, string says)
        {
            // As the job says how far it is: it is done soon.
            var during = new List<(string? What, bool Said, bool Bar, bool Open, bool DryRun)>();
            void Look()
            {
                if (d.Studio.Job is not { } job) return;
                h.Window.Close();
                during.Add((job.What, h.Seen<TextBlock>().Any(t => t.Text == says + "…"), h.Seen<ProgressBar>().Any(), h.Window.IsVisible, h.Seen<Button>().Any(b => b is { IsEnabled: true, Content: "Dry run" })));
            }
            d.Studio.JobChanged += Look;
            h.Click(Button(h, button), 10, 10);
            Ui.Until(() => d.Studio.Job is null, says);
            Ui.Pump(50);
            d.Studio.JobChanged -= Look;
            Assert.NotEmpty(during);
            Assert.All(during, x => Assert.Equal((says, true, true, true, false), x));
        }
        Works("Write ", "Writing into the mapset");
        Assert.Contains(h.Seen<TextBlock>(), t => t.Text == "Written");
        Assert.NotEmpty(Directory.GetFiles(mapset, "*.wav"));
        Assert.Equal(undo, d.Studio.History.Steps);
        Works("Restore the mapset", "Putting the mapset back");
        Assert.Empty(Directory.GetFiles(mapset, "*.wav"));
        Assert.Contains("Mapset restored from the backup.", d.Said);
        // One that cannot be put back says so in the strip.
        DryRun(h);
        h.Click(Button(h, "Write "), 10, 10);
        Ui.Until(() => d.Studio.Job is null && Directory.GetFiles(mapset, "*.wav").Length > 0, "the second write");
        Ui.Pump(50);
        string newest = MapsetApply.Backups(OsuEndpoints.WorkFolder(d.Project))[0].Folder;
        foreach (string file in Directory.GetFiles(Path.Combine(newest, "files"))) File.Delete(file);
        h.Click(Button(h, "Restore the mapset"), 10, 10);
        Ui.Until(() => h.Seen<TextBlock>().Any(t => t.Text?.StartsWith("Not restored: The backup lacks ", StringComparison.Ordinal) == true), "why not");
        h.Window.Close();
        Assert.False(h.Window.IsVisible);
    });

    /// <summary>What a write leaves behind goes beside the window: by then the window, and the project too, may be closed, and a file may be in use.</summary>
    [Theory]
    [InlineData("the window")]
    [InlineData("the project")]
    [InlineData("the project, deleted")]
    [InlineData("the window, and the settings are in use")]
    public void Closed_right_after_a_write_nothing_goes_wrong(string closed) => Ui.Run(() =>
    {
        using var d = new Desk();
        string mapset = Mapset(d);
        var p = d.Project;
        string rendered = Path.Combine(OsuEndpoints.WorkFolder(p), SampleBouncer.Folder), old = Path.Combine(rendered, "old.wav");
        Directory.CreateDirectory(rendered);
        File.WriteAllText(old, "nothing uses it");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-1));
        var h = Open(d);
        DryRun(h);
        FileStream? inUse = null;
        OsuEndpoints.Rendered.Enter();              // the clean-up waits for this
        try
        {
            h.Click(Button(h, "Write "), 10, 10);
            Ui.Until(() => h.Seen<TextBlock>().Any(t => t.Text == "Written"), "the write");
            Ui.Pump(100);
            h.Window.Close();
            if (closed.StartsWith("the project", StringComparison.Ordinal)) d.Studio.State.Close();
            if (closed == "the project, deleted") Directory.Delete(Path.Combine(p.OutDir, "osu"), recursive: true);
            if (closed.EndsWith("in use", StringComparison.Ordinal)) inUse = File.Open(Path.Combine(OsuEndpoints.WorkFolder(p), "settings.json"), FileMode.Open, FileAccess.Read, FileShare.None);
            Assert.False(h.Window.IsVisible);
        }
        finally { OsuEndpoints.Rendered.Exit(); }
        Ui.Pump(1500);                              // an error in it would come up here
        inUse?.Dispose();
        Assert.Equal(inUse is not null, File.Exists(old));
        Assert.DoesNotContain(d.Said, s => s.StartsWith("Something went wrong", StringComparison.Ordinal));
        Assert.NotEmpty(Directory.GetFiles(mapset, "*.wav"));
    });

    /// <summary>A dry run goes on when its window is closed: when it is done, that window has nothing to show any more.</summary>
    [Fact]
    public void A_dry_run_whose_window_and_project_were_closed_ends_quietly() => Ui.Run(() =>
    {
        using var d = new Desk();
        Mapset(d);
        var h = Open(d);
        OsuEndpoints.Rendered.Enter();              // the dry run waits for this
        try
        {
            h.Click(Button(h, "Dry run"), 10, 10);
            Ui.Pump(200);
            Assert.NotNull(d.Studio.Job);
            h.Window.Close();
            d.Studio.State.Close();
        }
        finally { OsuEndpoints.Rendered.Exit(); }
        Ui.Until(() => d.Studio.Job is null, "the end of the dry run", 30);
        Ui.Pump(200);
        Assert.DoesNotContain(d.Said, s => s.StartsWith("Something went wrong", StringComparison.Ordinal));
    });

    /// <summary>Regression: every click in the window read the list of every backup again, thousands of names each.</summary>
    [Fact]
    public void A_click_reads_no_backups_list_again() => Ui.Run(() =>
    {
        using var d = new Desk();
        Mapset(d);
        for (int i = 0; i < 2; i++)
        {
            OsuEndpoints.DryRun(d.Project, d.Studio.Plugins);
            OsuEndpoints.Write(d.Project);
            d.Project.AddHits("kick", [20.1 + i]);
        }
        var read = new System.Collections.Concurrent.ConcurrentQueue<string>();
        void Read(string folder) => read.Enqueue(folder);
        MapsetApply.ListRead += Read;
        try
        {
            var h = Open(d);
            int once = read.Count;
            Assert.InRange(once, 0, 2);
            foreach (string option in new[] { "Trim late peaks (over 5 ms)", "Mute slider slides", "Mute slider slides" })
            {
                var box = h.Seen<CheckBox>().Single(b => b.Content as string == option);
                box.BringIntoView();
                Ui.Pump(50);
                h.Click(box, 8, box.Bounds.Height / 2);
                Ui.Pump(50);
            }
            Assert.False(OsuEndpoints.SettingsOf(d.Project).TrimLatePeaks);
            Assert.Equal(once, read.Count);
            // A write makes a new backup, and a restore changes its list: those are read, the other ones are not.
            DryRun(h);
            h.Click(Button(h, "Write "), 10, 10);
            Ui.Until(() => h.Seen<TextBlock>().Any(t => t.Text == "Written"), "the write");
            Ui.Pump(100);
            string newest = MapsetApply.Backups(OsuEndpoints.WorkFolder(d.Project))[0].Folder;
            Assert.All(read.Skip(once), folder => Assert.Equal(newest, folder));
            Assert.Equal(3, h.Seen<Button>().Count(b => b is { Content: "Restore" }));
            h.Click(Button(h, "Restore the mapset"), 10, 10);
            Ui.Until(() => h.Seen<Button>().Any(b => b is { Content: "Restored", IsEnabled: false }), "the restored backup");
            Assert.All(read.Skip(once), folder => Assert.Equal(newest, folder));
            h.Window.Close();
        }
        finally { MapsetApply.ListRead -= Read; }
    });

    [Fact]
    public void Numbers_over_a_thousand_have_their_comma() => Ui.Run(() =>
    {
        using var d = new Desk();
        Mapset(d);
        d.Project.AddHits("kick", [.. Enumerable.Range(0, 1500).Select(i => 0.01 + i * 0.04)]);
        var (plan, _) = OsuEndpoints.DryRun(d.Project, d.Studio.Plugins, null, CancellationToken.None, d.Studio.Mutes);
        var summary = ExportSummary.Of(plan) with { Files = 1234, Warnings = [.. Enumerable.Range(1, 1500).Select(i => new ApplyWarning("H2", $"warning {i}"))] };
        d.Studio.DryRuns[d.Project.OutDir] = new KeptDryRun(plan, summary, KeptDryRun.StateOf(d.Studio, d.Project));
        var h = Open(d);
        Assert.NotNull(Button(h, "Write 1,234 files into the mapset"));
        Assert.NotNull(Button(h, "Show all 1,500"));
        var texts = h.Seen<TextBlock>().Select(t => t.Text ?? "").ToList();
        Assert.Contains("1,500 warnings", texts);
        Assert.Contains(texts, t => t.StartsWith("1,", StringComparison.Ordinal) && t.Length == 5);      // the kick's hits
        Assert.DoesNotContain(texts, t => System.Text.RegularExpressions.Regex.IsMatch(t, @"^(Up to )?\d{4,} "));
        h.Window.Close();
    });

    [Fact]
    public void Of_many_clicks_without_a_sound_the_first_show_until_all_are_asked_for() => Ui.Run(() =>
    {
        using var d = new Desk();
        Mapset(d, circles: [.. Enumerable.Range(0, 40).Select(i => 1060 + 1000 * i)]);
        var h = Open(d);
        DryRun(h);
        Assert.Equal(12, Times(h).Length);
        h.Click(Button(h, "Show all 40"), 5, 5);
        Assert.Equal(40, Times(h).Length);
        Picture(h, "export 8 all clicks");
        h.Click(Button(h, "Show fewer"), 5, 5);
        Assert.Equal(12, Times(h).Length);
        h.Window.Close();
        Assert.Equal(["00:00:000", "00:59:999", "01:00:000", "12:34:567", "-00:00:250"], new double[] { -0.3, 59999.4, 59999.5, 754567, -250 }.Select(ExportDialog.OsuTime));
    });

    /// <summary>Another program has the export settings' file: the reason is said, and the window goes on.</summary>
    [Fact]
    public void A_search_and_a_picked_hitnormal_that_fail_say_why() => Ui.Run(() =>
    {
        using var d = new Desk();
        Mapset(d);
        string sample = Path.Combine(d.Project.OutDir, "tick.wav");
        AudioFile.WriteWav(sample, new AudioBuffer(44100, [[.. Enumerable.Range(0, 4410).Select(i => (float)(0.5 * Math.Cos(i * 0.05)))]]));
        var h = Open(d);
        var search = h.Seen<TextBox>().Single(t => t.PlaceholderText?.StartsWith("Search mapsets", StringComparison.Ordinal) == true);
        var pick = h.Seen<Button>().Single(b => b.Content is TextBlock { Text: "Pick a sample…" });
        pick.BringIntoView();
        Ui.Pump(300);
        d.Said.Clear();
        using (new FileStream(Path.Combine(d.Project.OutDir, "osu", "settings.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            void Says(Action does)
            {
                does();
                Ui.Until(() => d.Said.Count > 0, "the reason");
                Assert.Contains("used by another process", Assert.Single(d.Said));
                d.Said.Clear();
            }
            Says(() => search.Text = "made up");
            Files.Answer(h.Window, sample);
            Says(() => h.Click(pick, 14, pick.Bounds.Height / 2));
        }
        Assert.Null(OsuEndpoints.SettingsOf(d.Project).Hitnormal.Sample);
        h.Click(pick, 14, pick.Bounds.Height / 2);
        Ui.Pump(100);
        Assert.NotNull(OsuEndpoints.SettingsOf(d.Project).Hitnormal.Sample);
        Assert.Empty(d.Said);
        h.Window.Close();
    });

    [Fact]
    public void A_default_hitnormal_is_picked_turned_down_and_taken_off_again() => Ui.Run(() =>
    {
        using var d = new Desk(midiTracks: 1);
        Mapset(d);
        OsuEndpoints.OwnHitnormal Now() => OsuEndpoints.SettingsOf(d.Project).Hitnormal;
        string sample = Path.Combine(d.Project.OutDir, "own", "soft tick.wav"), other = Path.Combine(Path.GetTempPath(), $"ahs-own-{Guid.NewGuid():N}.wav");
        Directory.CreateDirectory(Path.GetDirectoryName(sample)!);
        var sound = new AHS.Core.Audio.AudioBuffer(44100, [[.. Enumerable.Range(0, 4410).Select(i => (float)(0.5 * Math.Cos(i * 0.05) * Math.Exp(-i / 500.0)))]]);
        AHS.Core.Audio.AudioFile.WriteWav(sample, sound);
        AHS.Core.Audio.AudioFile.WriteWav(other, sound);
        var h = Open(d);
        CheckBox Under() => h.Seen<CheckBox>().Single(c => (c.Content as string)?.StartsWith("Also under", StringComparison.Ordinal) == true);
        Button Named(string name) => h.Seen<Button>().Single(b => b.Content is TextBlock t && t.Text == name);
        void Press(Control on) { on.BringIntoView(); Ui.Pump(50); h.Click(on, 14, on.Bounds.Height / 2); Ui.Pump(50); }
        Assert.False(Under().IsEnabled);
        Files.Answer(h.Window, null);
        Press(Named("Pick a sample…"));
        Assert.Equal(new(), Now());                                         // cancelled
        var asked = Files.Answer(h.Window, sample);
        Press(Named("Pick a sample…"));
        Assert.Equal("Default hitnormal", Assert.Single(asked).Title);
        Assert.Equal(new(Path.Combine(KeptSamples.Folder, "soft tick.wav")), Now());     // the project's copy, from its folder
        Press(Under());
        var level = h.Seen<NumberField>().Single();
        Assert.Equal("100 %", level.Text);
        level.Focus();
        h.Press(Avalonia.Input.Key.F2);
        Ui.Pump(50);
        h.Type("30");
        h.Press(Avalonia.Input.Key.Enter);
        Ui.Pump(50);
        Assert.Equal(new(Path.Combine(KeptSamples.Folder, "soft tick.wav"), 0.3, true), Now());
        h.Press(Avalonia.Input.Key.Up);                                     // still in hand
        Assert.Equal(new(Path.Combine(KeptSamples.Folder, "soft tick.wav"), 0.35, true), Now());
        Assert.Equal("35 %", h.Seen<NumberField>().Single().Text);
        Assert.True(h.Window.IsVisible);                                    // Enter was the number's, not the window's
        Picture(h, "export 9 default hitnormal");
        // Another one: it can go, and only without the copy too the skin's plays.
        Files.Answer(h.Window, other);
        Press(Named("soft tick.wav"));
        string copy = Path.Combine(KeptSamples.Folder, Path.GetFileName(other));
        Assert.Equal(new(copy, 0.35, true), Now());
        File.Delete(other);
        Press(Under());
        Assert.DoesNotContain(h.Seen<TextBlock>(), t => t.Text == "Missing: the skin's plays");
        File.Delete(Path.Combine(d.Project.OutDir, copy));
        Press(Under());
        Assert.Single(h.Seen<TextBlock>().Where(t => t.Text == "Missing: the skin's plays"));
        Picture(h, "export 10 default hitnormal gone");
        Press(h.Seen<Button>().Single(b => b.Content as string == "Remove"));
        Assert.Equal(new(null, 0.35, true), Now());
        Assert.False(Under().IsEnabled);
    });

    [Fact]
    public void Over_the_limit_the_bar_says_by_how_much() => Ui.Run(() =>
    {
        using var d = new Desk();
        Mapset(d, songBytes: 17 * 1024 * 1024);
        var h = Open(d);
        Ui.Until(() => Figure(h).Length > 0, "the mapset's size");
        Assert.Equal("17.3 of 14.5 MB now: 2.8 MB over osu!'s limit", Figure(h));
        Picture(h, "export 5 over");
        // At its narrowest the figure is still there whole.
        (h.Window.Width, h.Window.Height) = (h.Window.MinWidth, h.Window.MinHeight);
        Ui.Pump(60);
        var figure = h.Seen<SizeGauge>().Single().GetVisualDescendants().OfType<TextBlock>().First();
        Assert.DoesNotContain(figure.TextLayout.TextLines, l => l.HasCollapsed);
        Picture(h, "export 6 small");
        h.Window.Close();
    });

    [Fact]
    public void A_length_chosen_in_one_of_several_picked_rows_is_set_for_all_of_them() => Ui.Run(() =>
    {
        using var d = new Desk();
        var h = Open(d);
        h.Click(Row(h, "Kick").Name, 5, 5);
        h.Click(Row(h, "Closed hat").Name, 5, 5, keys: RawInputModifiers.Control);
        Pick(h, Row(h, "Kick").Length, "Up to 0.5 s");
        Assert.Equal([("hat", 0.5), ("kick", 0.5)], OsuEndpoints.SettingsOf(d.Project).Limits.Select(l => (l.Key, l.Value)).Order());
        Pick(h, Row(h, "Closed hat").Length, "Whole");
        Assert.Empty(OsuEndpoints.SettingsOf(d.Project).Limits);
        // One the list does not have, from a file edited by hand, is shown and stays.
        OsuEndpoints.SetSettings(d.Project, OsuEndpoints.SettingsOf(d.Project) with { Limits = new() { ["snare"] = 0.7 } });
        h.Window.Close();
        h = Open(d);
        Assert.Equal("Up to 0.7 s", Row(h, "Snare").Length.SelectedItem);
        h.Window.Close();
    });

    [Fact]
    public void Mono_says_how_many_of_the_last_dry_runs_files_it_would_centre() => Ui.Run(() =>
    {
        using var d = new Desk();
        string staged = Path.Combine(OsuEndpoints.WorkFolder(d.Project), "staging", "hitsounds");
        static string Said(Hand h) => h.Seen<TextBlock>().Select(t => t.Text ?? "").SingleOrDefault(t => t.StartsWith("Mono ", StringComparison.Ordinal)) ?? "";
        static void Mono(Hand h) { var box = h.Seen<CheckBox>().Single(b => b.Content as string == "Mono"); h.Click(box, 8, box.Bounds.Height / 2); }
        var h = Open(d);
        Assert.Equal("", Said(h));
        Mono(h);
        Assert.Equal("Mono centres panned and wide files. A dry run counts them.", Said(h));
        Mono(h);
        Assert.Equal("", Said(h));
        h.Window.Close();

        string wav = SoundFiles.Write(Path.Combine(staged, "a0.wav"), SoundFiles.Wav), ogg = SoundFiles.Write(Path.Combine(staged, "b0.ogg"), SoundFiles.Ogg);
        for (int i = 1; i < 150; i++) { File.Copy(wav, Path.Combine(staged, $"a{i}.wav")); File.Copy(ogg, Path.Combine(staged, $"b{i}.ogg")); }
        h = Open(d);
        Mono(h);
        Ui.Until(() => Said(h).StartsWith("Mono centres 300 of 300 files", StringComparison.Ordinal), "what mono does");
        // Known now, so it is there at once; and closing while it is being read does no harm.
        Mono(h);
        Mono(h);
        Assert.StartsWith("Mono centres 300 of 300 files", Said(h));
        File.Copy(wav, Path.Combine(staged, "c.wav"));
        Mono(h);
        Mono(h);
        h.Window.Close();
        Ui.Pump(300);
    });

    [Fact]
    public void A_difficulty_renamed_in_osu_has_to_be_ticked_again_and_a_dry_run_says_so_at_once() => Ui.Run(() =>
    {
        using var d = new Desk();
        string mapset = Path.Combine(d.Project.OutDir, "made up mapset");
        Directory.CreateDirectory(mapset);
        string Map(string name) => Path.Combine(mapset, $"a - b (c) [{name}].osu");
        File.WriteAllText(Map("hs"), "osu file format v14\r\n\r\n[General]\r\nAudioFilename: audio.mp3\r\nMode: 0\r\n\r\n[Metadata]\r\nTitle:b\r\nArtist:a\r\nCreator:c\r\nVersion:hs\r\n\r\n[Difficulty]\r\nSliderMultiplier:1.4\r\nSliderTickRate:1\r\n\r\n[TimingPoints]\r\n0,500,4,3,1,100,1,0\r\n\r\n[HitObjects]\r\n256,192,1000,1,0,0:0:0:0:\r\n");
        OsuEndpoints.SetSettings(d.Project, OsuEndpoints.SettingsOf(d.Project) with { MapsetFolder = mapset, Difficulties = [Path.GetFileName(Map("hs"))] });
        d.Project.AddHits("kick", [1]);
        static Button Run(Hand h) => h.Seen<Button>().Single(b => b.Content as string == "Dry run");
        static bool? Ticked(Hand h) => h.Seen<CheckBox>().Single(b => (b.Content as string)?.StartsWith("hs", StringComparison.Ordinal) == true).IsChecked;
        static bool Says(Hand h, string text) => h.Seen<TextBlock>().Any(t => t.Text == text);

        var h = Open(d);
        Assert.Equal((true, true), (Run(h).IsEffectivelyEnabled, Ticked(h)));
        // Renamed while the window is open: the tick is gone with the first look at it.
        File.Move(Map("hs"), Map("hs 2"));
        h.Click(Run(h), 10, 10);
        Ui.Until(() => Says(h, "The dry run failed: Tick a difficulty first."), "what the dry run says");
        Assert.Equal((false, false), (Run(h).IsEffectivelyEnabled, Ticked(h)));
        Assert.True(Says(h, "Tick a difficulty"));
        h.Window.Close();

        h = Open(d);
        Assert.Equal((false, false), (Run(h).IsEffectivelyEnabled, Ticked(h)));
        var box = h.Seen<CheckBox>().Single(b => (b.Content as string)?.StartsWith("hs", StringComparison.Ordinal) == true);
        h.Click(box, 8, box.Bounds.Height / 2);
        Assert.Equal((true, true), (Run(h).IsEffectivelyEnabled, Ticked(h)));
        Assert.Equal([Path.GetFileName(Map("hs 2"))], OsuEndpoints.SettingsOf(d.Project).Difficulties);
        h.Window.Close();
    });

    /// <summary>One project in two mapsets: a click goes from one to the other, each with its ticks, and the preview alone is enough for a dry run.</summary>
    [Fact]
    public void A_click_goes_to_another_mapset_of_the_project_with_its_ticks() => Ui.Run(() =>
    {
        using var d = new Desk();
        string first = Mapset(d), second = Path.Combine(d.Project.OutDir, "310934 Some artist with a long name - A song with a much longer name than its artist");
        Directory.CreateDirectory(second);
        foreach (string file in Directory.GetFiles(first)) File.Copy(file, Path.Combine(second, Path.GetFileName(file)));
        var h = Open(d);
        CheckBox Box(string begins) => h.Seen<CheckBox>().Single(b => (b.Content as string)?.StartsWith(begins, StringComparison.Ordinal) == true);
        void Go(string folder)
        {
            var button = h.Seen<Button>().Single(b => b.Content is TextBlock t && t.Text == Path.GetFileName(folder));
            h.Click(button, 10, 8);
            Assert.Equal(folder, OsuEndpoints.SettingsOf(d.Project).MapsetFolder);
        }
        // Only one so far: there is nothing to go to.
        Assert.DoesNotContain(h.Seen<TextBlock>(), t => t.Text == "Used before");
        OsuEndpoints.SetSettings(d.Project, MapsetChoices.Pick(d.Project, OsuEndpoints.SettingsOf(d.Project), second));
        h.Window.Close();
        h = Open(d);
        Assert.Contains(h.Seen<TextBlock>(), t => t.Text == "Tick a difficulty");
        Assert.False(Button(h, "Dry run").IsEffectivelyEnabled);
        h.Click(Box("Preview difficulty"), 8, Box("Preview difficulty").Bounds.Height / 2);
        Assert.Equal((false, true), (Box("hs").IsChecked, Box("Preview difficulty").IsChecked));
        DryRun(h);
        Assert.Contains(h.Seen<TextBlock>(), t => t.Text?.Contains("  ·  hs-preview: ", StringComparison.Ordinal) == true);
        (h.Window.Width, h.Window.Height) = (h.Window.MinWidth, h.Window.MinHeight + 220);
        Picture(h, "export 11 preview alone");
        h.Click(Button(h, "Write "), 10, 10);
        Ui.Until(() => File.Exists(Path.Combine(second, "a - b (c) [hs-preview].osu")) && d.Studio.Job is null, "the write");
        Ui.Pump(100);
        // Its preview has its tick box, and is no difficulty to tick.
        Assert.Single(h.Seen<CheckBox>(), b => (b.Content as string)?.Contains("hs-preview", StringComparison.Ordinal) == true);

        Go(first);
        Assert.Equal((true, false), (Box("hs").IsChecked, Box("Preview difficulty").IsChecked));
        DryRun(h);
        Assert.Contains(h.Seen<TextBlock>(), t => t.Text?.Contains(" hits on objects", StringComparison.Ordinal) == true);
        Picture(h, "export 12 two mapsets");
        Go(second);
        Assert.Equal((false, true), (Box("hs").IsChecked, Box("Preview difficulty").IsChecked));
        Assert.False(File.Exists(Path.Combine(first, "a - b (c) [hs-preview].osu")));
        h.Window.Close();
    });

    [Fact]
    public void Limited_sounds_are_listed_by_track_and_a_click_selects_it() => Ui.Run(() =>
    {
        // A kick and a bass drum that peak at 1.8 together, a hat that is alone.
        static AudioBuffer Hit(double hz) => new(44100, [[.. Enumerable.Range(0, 8820).Select(i => (float)(0.9 * Math.Cos(2 * Math.PI * hz * i / 44100) * Math.Exp(-i / 2000.0)))]]);
        string[] files = [.. new[] { 60.0, 61, 3000 }.Select((hz, i) => { string file = Path.Combine(Ui.Root, $"loud {i}.wav"); SoundFiles.Write(file, SoundFiles.Wav, Hit(hz)); return file; })];
        using var d = new Desk(project: r => { r.LaneSamples["kick"] = [files[0]]; r.LaneSamples["snare"] = [files[1]]; r.LaneSamples["hat"] = [files[2]]; });
        Mapset(d);
        var settings = OsuEndpoints.SettingsOf(d.Project);
        foreach (string lane in new[] { "kick", "snare" }) settings.Slots[lane] = OsuEndpoints.SlotFor(d.Project, settings, lane) with { Set = OsuSampleSet.Drum, Sound = OsuHitsound.Normal };
        OsuEndpoints.SetSettings(d.Project, settings);
        d.Project.AddHits("kick", [1, 2.5]);
        d.Project.AddHits("snare", [1]);
        d.Project.AddHits("hat", [2.5]);
        var h = Open(d);
        DryRun(h);
        Picture(h, "export limited");
        Assert.Contains(h.Seen<TextBlock>(), t => t.Text?.StartsWith("1 file limited, by 5.4 dB.", StringComparison.Ordinal) == true);
        Assert.Contains(h.Seen<Button>(), b => b.Content as string == "Kick  ·  5.4 dB");
        Assert.DoesNotContain(h.Seen<Button>(), b => (b.Content as string)?.StartsWith("Closed hat  ·", StringComparison.Ordinal) == true);
        h.Click(Button(h, "Snare  ·"), 10, 5);
        Assert.False(h.Window.IsVisible);
        Assert.Equal("snare", ((ExportDialog)h.Window).SelectTrack);
        // In a folded group it has no row: the group is opened for it.
        TrackGroups.Save(d.Project, [new TrackGroup("g1", "Drums", ["kick", "snare"], Folded: true)]);
        d.Studio.Changed();
        d.Timeline.Rebuild();
        Assert.Null(d.Timeline.RowOf("snare"));
        d.Timeline.SelectTrack("snare");
        Ui.Pump(100);
        Assert.Equal("snare", d.Editing.SelectedLane);
        Assert.NotNull(d.Timeline.RowOf("snare"));
    });

    [Fact]
    public void A_sample_set_clicked_in_one_of_several_picked_rows_is_set_for_all_of_them() => Ui.Run(() =>
    {
        using var d = new Desk();
        var h = Open(d);
        h.Click(Row(h, "Kick").Name, 5, 5);
        h.Click(Row(h, "Closed hat").Name, 5, 5, keys: RawInputModifiers.Control);
        var before = OsuEndpoints.SlotFor(d.Project, OsuEndpoints.SettingsOf(d.Project), "snare");
        Pick(h, Row(h, "Kick").Set, "Normal");
        OsuEndpoints.SlotEntry Slot(string lane) => OsuEndpoints.SlotFor(d.Project, OsuEndpoints.SettingsOf(d.Project), lane);
        Assert.Equal(OsuSampleSet.Normal, Slot("kick").Set);
        Assert.Equal(OsuSampleSet.Normal, Slot("hat").Set);
        Assert.Equal(before, Slot("snare"));
        // And again: the rows are still picked.
        Pick(h, Row(h, "Closed hat").Sound, "Clap");
        Assert.Equal(OsuHitsound.Clap, Slot("kick").Sound);
        Assert.Equal(OsuHitsound.Clap, Slot("hat").Sound);
        Assert.Equal(before, Slot("snare"));
        h.Window.Close();
    });

    // ---- A plug-in that hangs ------------------------------------------------------------------------

    /// <summary>A dry run that waits for a plug-in, which playback has loaded and an export never gets; its window says so.</summary>
    private static Hand Waiting(Desk d)
    {
        d.PutChain("kick", new LaneChain([]) { Instrument = d.Plugin("instrument", "Never") });
        d.AddEffect("snare", "Saturn 2");
        d.Studio.Plugins.Limits.StopLimit = TimeSpan.FromSeconds(0.5);
        Desk.Done(Task.Run(() => d.Studio.Engine.Prepare(d.Project)), "playback's plug-ins");
        Mapset(d);
        var h = Open(d);
        h.Click(Button(h, "Dry run"), 10, 10);
        Ui.Until(() => h.Seen<TextBlock>().Any(t => t.Text == "Never has been loading for 30 s."), "which plug-in it waits for");
        Picture(h, "export-waits");
        Assert.Contains(d.Seen<TextBlock>(), t => t.Text == "Never has been loading for 30 s.");          // the main window says it as before
        return h;
    }

    private static bool Waits(Hand h) => h.Seen<Button>().Any(b => b.Content is "Stop it");

    private static void PlaybackWorks(Desk d)
    {
        Ui.Until(() => d.HostLog().Count(l => l.StartsWith("load kick/instrument= snare/d1=|", StringComparison.Ordinal)) == 2, "playback's plug-ins again");
        d.Studio.Play(0);
        Ui.Until(() => d.Studio.Status?.Playing == true, "playback");
        Assert.Equal(2, d.Studio.Plugins.Host.Generation);
    }

    /// <summary>Regression: Cancel said "cancelling", and that was all until AHS was closed.</summary>
    [Fact]
    public void Cancel_ends_a_dry_run_that_waits_for_a_plugin_and_playbacks_come_back() => Ui.Run(() =>
    {
        using var d = new Desk();
        var h = Waiting(d);
        h.Click(Button(h, "Cancel"), 10, 10);
        Ui.Until(() => h.Seen<TextBlock>().Any(t => t.Text == "Dry run cancelled."), "the end of it", 15);
        Assert.False(Waits(h));
        Assert.Null(d.Studio.Job);
        PlaybackWorks(d);
        // Which plug-in it was is said, but the user meant the export: playback keeps it.
        Ui.Until(() => d.Said.Any(s => s.StartsWith("Never was stopped after ", StringComparison.Ordinal)), "what is said about it", 30);
        Assert.Equal(0, d.Studio.Engine.LeftOut.Count);
        h.Window.Close();
    });

    [Fact]
    public void Stop_it_in_the_export_window_ends_the_dry_run_and_says_which_plugin_it_was() => Ui.Run(() =>
    {
        using var d = new Desk();
        var h = Waiting(d);
        Assert.Equal("Ends the export", ToolTip.GetTip(h.Seen<Button>().Single(b => b.Content is "Stop it")));
        h.Click(Button(h, "Stop it"), 10, 10);
        Ui.Until(() => h.Seen<TextBlock>().Any(t => t.Text == "The dry run failed: Never was stopped after 30 s of loading. Turn it off or try again."), "the end of it", 8);
        Assert.False(Waits(h));
        PlaybackWorks(d);
        h.Window.Close();
    });

    /// <summary>Playback's own plug-in hangs while the window is open: it can be stopped from there, as from the status bar behind it.</summary>
    [Fact]
    public void A_plugin_of_playbacks_that_takes_long_can_be_stopped_from_the_export_window() => Ui.Run(() =>
    {
        using var d = new Desk();
        d.AddEffect("snare", "Endless");
        Mapset(d);
        var h = Open(d);
        d.Studio.Play(0);
        Ui.Until(() => Waits(h), "the plug-in");
        Assert.Equal("Stop waiting and play without it", ToolTip.GetTip(h.Seen<Button>().Single(b => b.Content is "Stop it")));
        h.Click(Button(h, "Stop it"), 10, 10);
        Ui.Until(() => d.Studio.Status?.Playing == true && !Waits(h), "playback without it", 30);
        Assert.Equal("was stopped after 30 s of loading", d.Studio.Engine.LeftOut.Why("snare", Chains.Load(d.Project).Of("snare").Devices[0]));
        h.Window.Close();
    });
}
