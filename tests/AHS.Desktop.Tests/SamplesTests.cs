using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.VisualTree;
using AHS.Server;
using AHS.Tests;

namespace AHS.Desktop.Tests;

/// <summary>Samples of every kind get to a lane by the browser, the file window and a drop.</summary>
public sealed class SamplesTests
{
    private static readonly (string Name, string Kind)[] All = [("kick.wav", SoundFiles.Wav), ("clap.ogg", SoundFiles.Ogg), ("hat 2.mp3", SoundFiles.Mp3), ("tom.flac", SoundFiles.Flac), ("ride.wav", SoundFiles.LongForm)];

    private static string Sample(Desk d, string folder) => Path.Combine(Path.GetDirectoryName(d.Folder)!, "..", folder);

    /// <summary>A mapset with one sample of each kind, its song, and a file that only looks like a sample.</summary>
    private static string Mapset(Desk d)
    {
        string folder = Path.GetFullPath(Sample(d, "Songs/1 A - T"));
        foreach (var (name, kind) in All) SoundFiles.Write(Path.Combine(folder, name), kind);
        SoundFiles.Write(Path.Combine(folder, "audio.mp3"), SoundFiles.Mp3);
        File.WriteAllText(Path.Combine(folder, "broken.ogg"), "no sound");
        File.WriteAllText(Path.Combine(folder, "A - T (c) [N].osu"), "osu file format v14\r\n\r\n[General]\r\nAudioFilename: audio.mp3\r\n");
        OsuEndpoints.SetSettings(d.Project, OsuEndpoints.SettingsOf(d.Project) with { MapsetFolder = folder });
        return folder;
    }

    private static string? Plays(Desk d, string lane) => d.Project.LaneSamples(lane).Files.SingleOrDefault();
    /// <summary>The project's copy of a picked sample.</summary>
    private static string Copy(Desk d, string name) => Path.Combine(d.Folder, KeptSamples.Folder, name);
    private static void Select(Desk d, string lane) { d.Editing.SelectedLane = lane; Ui.Pump(50); }

    [Fact]
    public void The_mapsets_samples_of_every_kind_are_listed_heard_and_used() => Ui.Run(() =>
    {
        using var d = new Desk();
        string mapset = Mapset(d);
        var browser = d.Seen<BrowserPanel>().Single();
        Select(d, "snare");
        var tab = d.Seen<ToggleButton>().Single(b => b.Content as string == "Mapset");
        d.Click(tab, 20, 10);
        Ui.Until(() => browser.Rows.Any(r => r.Sample is not null), "the mapset's samples");
        Assert.Equal(["broken.ogg", "clap.ogg", "hat 2.mp3", "kick", "ride", "tom.flac"], browser.Rows.Select(r => r.Sample!.Name));
        ListBoxItem Row(string name) => d.Seen<ListBoxItem>().Single(i => (i.DataContext as BrowserRow)?.Sample?.Name == name);
        string Length(string name) => Row(name).GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("dim")).Text ?? "";
        Ui.Until(() => Length("tom.flac").Length > 0 && Length("kick").Length > 0 && Length("clap.ogg").Length > 0 && Length("ride").Length > 0 && Length("hat 2.mp3").Length > 0, "the lengths");
        foreach (string name in new[] { "kick", "clap.ogg", "ride", "tom.flac" }) Assert.Equal("0.25 s", Length(name));
        Assert.EndsWith(" s", Length("hat 2.mp3"));
        Assert.Equal("", Length("broken.ogg"));

        foreach (var (name, kind) in All)
        {
            Desk.Apart();
            d.Said.Clear();
            var row = Row(AHS.Core.Sounds.SampleFiles.NameOf(name));
            d.Click(row, 30, 8);
            d.Click(row, 30, 8);
            Assert.Equal(Copy(d, name), Plays(d, "snare"));
            Ui.Pump(100);
            Assert.DoesNotContain(d.Said, s => s.Contains("cannot", StringComparison.Ordinal) || s.StartsWith("Preview", StringComparison.Ordinal));
        }
        // One that is no sound says so, when it is heard and when it is used, and the lane keeps what it had.
        Desk.Apart();
        d.Said.Clear();
        d.Click(Row("broken.ogg"), 30, 8);
        Ui.Until(() => d.Said.Contains("Preview: broken.ogg can't be read."), "what is wrong with it");
        Desk.Apart();
        d.Said.Clear();
        d.Press(Key.Enter);
        Assert.Contains("broken.ogg can't be read.", d.Said);
        Assert.Equal(Copy(d, "ride.wav"), Plays(d, "snare"));
    });

    [Fact]
    public void Closest_shows_nothing_of_the_lane_before_while_it_matches() => Ui.Run(() =>
    {
        using var d = new Desk();
        // WAV only: nothing here has to be decoded by Windows.
        string mapset = Path.GetDirectoryName(SoundFiles.Write(Path.GetFullPath(Path.Combine(Sample(d, "Songs/2 A - T"), "kick.wav")), SoundFiles.Wav))!;
        File.WriteAllText(Path.Combine(mapset, "A - T (c) [N].osu"), "osu file format v14\r\n\r\n[General]\r\nAudioFilename: audio.mp3\r\n");
        OsuEndpoints.SetSettings(d.Project, OsuEndpoints.SettingsOf(d.Project) with { MapsetFolder = mapset });
        var browser = d.Seen<BrowserPanel>().Single();
        Select(d, "snare");
        ToggleButton Tab(string name) => d.Seen<ToggleButton>().Single(b => b.Content as string == name);
        d.Click(Tab("Mapset"), 20, 10);
        Ui.Until(() => browser.Rows.Any(r => r.Sample is not null), "the mapset's samples");
        // From the mapset's samples to the closest ones: those are gone at once, and the list says why it is empty.
        Tab("Closest").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal("Matching Snare…", Assert.Single(browser.Rows).Note);
        Ui.Until(() => browser.Rows.All(r => r.Note != "Matching Snare…"), "the matches");
        // Another lane, the same; the same lane once more leaves the list alone.
        d.Editing.SelectedLane = "kick";
        Assert.Equal("Matching Kick…", Assert.Single(browser.Rows).Note);
        Ui.Until(() => browser.Rows.All(r => r.Note != "Matching Kick…"), "the matches");
        browser.Fill([new(0, Note: "as it was")]);
        browser.UpdateHint();
        Assert.Equal("as it was", Assert.Single(browser.Rows).Note);
    });

    [Fact]
    public void A_file_of_any_kind_dropped_on_a_lane_is_its_sample() => Ui.Run(() =>
    {
        using var d = new Desk();
        string mapset = Mapset(d);
        var head = d.Row("hat").Head;
        var place = d.At(head, 60, 10);
        foreach (var (name, _) in All)
        {
            d.Drop(d.At(d.Row("hat").Head, 60, 10), Path.Combine(mapset, name));
            Assert.Equal(Copy(d, name), Plays(d, "hat"));
            // It can be drawn in the lane's own box too.
            Select(d, "hat");
        }
        // Several at once: the first that is a sound.
        d.Drop(place, Path.Combine(mapset, "A - T (c) [N].osu"), Path.Combine(mapset, "broken.ogg"), Path.Combine(mapset, "tom.flac"), Path.Combine(mapset, "kick.wav"));
        Assert.Equal(Copy(d, "tom.flac"), Plays(d, "hat"));
        d.Said.Clear();
        d.Drop(place, Path.Combine(mapset, "broken.ogg"));
        Assert.Contains("broken.ogg can't be read.", d.Said);
        d.Drop(place, Path.Combine(mapset, "A - T (c) [N].osu"));
        Assert.Contains("Samples are WAV, OGG, MP3 or FLAC files.", d.Said);
        Assert.Equal(Copy(d, "tom.flac"), Plays(d, "hat"));
        d.Studio.Undo();
        Assert.Equal(Copy(d, "ride.wav"), Plays(d, "hat"));
    });

    [Fact]
    public void The_file_window_offers_every_kind() => Ui.Run(() =>
    {
        using var d = new Desk();
        string mapset = Mapset(d);
        foreach (var (name, _) in All)
        {
            var asked = Files.Answer(d.Window, Path.Combine(mapset, name));
            d.Click(d.Row("kick").Head, 60, 10, MouseButton.Right);
            Ui.Pump(100);
            var item = d.Item("Sample");
            d.Click(item, 10, item.Bounds.Height / 2);
            Ui.Pump(100);
            Assert.Equal(["*.wav", "*.ogg", "*.mp3", "*.flac"], asked.Single().FileTypeFilter!.Single().Patterns!);
            Assert.Equal(Copy(d, name), Plays(d, "kick"));
        }
        Files.Answer(d.Window, null);
        d.Click(d.Row("kick").Head, 60, 10, MouseButton.Right);
        Ui.Pump(100);
        d.Click(d.Item("Sample"), 10, 8);
        Ui.Pump(100);
        Assert.Equal(Copy(d, "ride.wav"), Plays(d, "kick"));
    });

    /// <summary>A project whose sample was damaged since: it opens, the lane is shown, and its box says what is wrong.</summary>
    [Fact]
    public void A_lane_whose_sample_cannot_be_read_can_still_be_opened() => Ui.Run(() =>
    {
        using var d = new Desk(project: r => { });
        string mapset = Mapset(d);
        d.Project.SetLaneSamples("kick", [Path.Combine(mapset, "broken.ogg")]);
        d.Studio.Changed();
        d.Timeline.Rebuild();
        Select(d, "kick");
        d.Click(d.Row("kick").Head, 60, 10);
        Ui.Pump(200);
        Assert.Equal((0, 0, 0), new SampleBox(Path.Combine(mapset, "broken.ogg"), new AHS.Osu.SampleTrim()).Readout());
    });
}
