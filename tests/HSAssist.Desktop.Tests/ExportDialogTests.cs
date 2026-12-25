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

    /// <summary>A track's row in the table: its name's place, and its two lists.</summary>
    private static (TextBlock Name, ComboBox Set, ComboBox Sound) Row(Hand h, string name)
    {
        var text = h.Seen<TextBlock>().Single(t => t.Text == name);
        var row = text.GetVisualAncestors().OfType<Grid>().First();
        var lists = row.Children.OfType<ComboBox>().ToList();
        return (text, lists[0], lists[1]);
    }

    private static void Pick(Hand h, ComboBox list, string item)
    {
        h.Click(list, 30, list.Bounds.Height / 2);
        Ui.Pump(100);
        Assert.True(list.IsDropDownOpen);
        var entry = h.Seen<ComboBoxItem>().Single(i => i.Content as string == item);
        h.Click(entry, 20, entry.Bounds.Height / 2);
        Ui.Pump(100);
    }

    /// <summary>The size is worked out from what the last dry run left, without holding up the window.</summary>
    [Fact]
    public void The_size_estimate_comes_from_the_last_dry_runs_files() => Ui.Run(() =>
    {
        using var d = new Desk();
        string staged = Path.Combine(OsuEndpoints.WorkFolder(d.Project), "staging", "hitsounds");
        string Estimate(Hand h) => h.Seen<TextBlock>().Select(t => t.Text ?? "").Single(t => t.StartsWith("Estimated size", StringComparison.Ordinal) || t.StartsWith("About", StringComparison.Ordinal));
        void Mono(Hand h) { var box = h.Seen<CheckBox>().Single(b => b.Content as string == "Mono"); h.Click(box, 8, box.Bounds.Height / 2); }
        var h = Open(d);
        Assert.Equal("Estimated size: after a dry run", Estimate(h));
        h.Window.Close();

        // 300 files of a quarter second, 44.1 kHz, 16 bit: 44 bytes and 4 for each of 11025 moments, half of that in mono.
        string wav = SoundFiles.Write(Path.Combine(staged, "a0.wav"), SoundFiles.Wav), ogg = SoundFiles.Write(Path.Combine(staged, "b0.ogg"), SoundFiles.Ogg);
        for (int i = 1; i < 150; i++) { File.Copy(wav, Path.Combine(staged, $"a{i}.wav")); File.Copy(ogg, Path.Combine(staged, $"b{i}.ogg")); }
        double now = 150 * (new FileInfo(wav).Length + new FileInfo(ogg).Length) / 1048576.0;
        h = Open(d);
        Ui.Until(() => Estimate(h).StartsWith("About", StringComparison.Ordinal), "the estimate");
        Assert.Equal($"About {300 * (44 + 4 * 11025) / 1048576.0:0.0} MB in 300 files (last dry run: {now:0.0} MB)", Estimate(h));
        Mono(h);
        Ui.Until(() => Estimate(h).Contains("Mono centres", StringComparison.Ordinal), "what mono does");
        Assert.StartsWith($"About {300 * (44 + 2 * 11025) / 1048576.0:0.0} MB in 300 files", Estimate(h));
        Assert.Contains("Mono centres 300 of 300 files", Estimate(h));
        // Known now, so it is there at once; and closing while it is being read does no harm.
        Mono(h);
        Assert.StartsWith("About", Estimate(h));
        File.Copy(wav, Path.Combine(staged, "c.wav"));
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
