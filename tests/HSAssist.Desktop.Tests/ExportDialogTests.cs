using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using HSAssist.Core.Audio;
using HSAssist.Osu;
using HSAssist.Server;
using HSAssist.Tests;

namespace HSAssist.Desktop.Tests;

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
    private static string Mapset(Desk d, int songBytes = 2 * 1024 * 1024)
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
            256,192,1000,1,0,0:0:0:0:
            256,192,2500,1,0,0:0:0:0:
            256,192,60000,1,0,0:0:0:0:

            """.ReplaceLineEndings("\r\n"));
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
        if (Environment.GetEnvironmentVariable("HSASSIST_PICTURES") is { Length: > 0 } pictures) h.Picture(Path.Combine(pictures, name + ".png"));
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
        Assert.Contains(h.Seen<TextBlock>(), t => t.Text == "Out of date: something changed since this dry run");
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
        Assert.Equal("Mono centres files that are panned or wide: a dry run shows how many.", Said(h));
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
}
