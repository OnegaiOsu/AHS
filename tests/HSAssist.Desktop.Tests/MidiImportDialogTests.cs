using Avalonia.Controls;
using Avalonia.VisualTree;
using HSAssist.Desktop.Midi;
using HSAssist.Server;
using HSAssist.Tests;

namespace HSAssist.Desktop.Tests;

public sealed class MidiImportDialogTests
{
    private static (Hand Hand, Func<MidiImportOptions?> Answer) Open(string file)
    {
        MidiImportOptions? answer = null;
        var dialog = MidiImportDialog.Ask(Path.GetFileName(file), MidiImport.Read(file), new HashSet<string> { "kick", "snare", "hat" }, o => answer = o);
        dialog.Show();
        Ui.Pump(100);
        return (new Hand(dialog), () => answer);
    }

    private static string Text(ContentControl c) => c.Content as string ?? (c.Content as TextBlock)?.Text ?? "";
    private static CheckBox Track(Hand h, string name) => h.Seen<CheckBox>().Single(b => Text(b) == name);
    private static CheckBox Drums(Hand h, string track) => Track(h, track).GetVisualAncestors().OfType<Grid>().First().Children.OfType<CheckBox>().Last();
    private static void Click(Hand h, Control c) { c.BringIntoView(); Ui.Pump(60); h.Click(c, 8, c.Bounds.Height / 2); }
    private static bool Says(Hand h, string begins) => h.Seen<TextBlock>().Any(t => t.Text?.StartsWith(begins, StringComparison.Ordinal) == true);
    private static string Split(Hand h) => Text(h.Seen<RadioButton>().First());

    [Fact]
    public void A_file_with_55_tracks_lists_them_all_and_brings_in_those_that_are_ticked() => Ui.Run(() =>
    {
        using var d = new Desk();
        string file = MidiFiles.Tracks55(Path.Combine(Ui.Root, "55 tracks.mid"));
        var (h, answer) = Open(file);
        if (Environment.GetEnvironmentVariable("HSASSIST_PICTURES") is { Length: > 0 } pictures) h.Picture(Path.Combine(pictures, "midi 55.png"));
        Assert.InRange(h.Window.Bounds.Height, 300, 760);
        var list = h.Seen<ScrollViewer>().Single(s => s.MaxHeight < 1000);
        Assert.True(list.Extent.Height > 2 * list.Viewport.Height);
        Assert.Equal(("All 55 tracks", "A MIDI track each (55)"), (Text(Track(h, "All 55 tracks")), Split(h)));

        // None, then three of them, the last one being drums after all.
        Click(h, Track(h, "All 55 tracks"));
        Assert.False(h.Seen<Button>().Single(b => b.Content as string == "Import").IsEffectivelyEnabled);
        foreach (string name in new[] { "Layer 2", "Layer 30", "Layer 55" }) Click(h, Track(h, name));
        Click(h, Drums(h, "Layer 55"));
        Assert.Equal("A MIDI track each (2)", Split(h));
        Assert.True(Says(h, "Drums become hits on your Sample lanes."));
        Assert.True(list.Offset.Y > 0);
        Click(h, h.Seen<Button>().Single(b => b.Content as string == "Import"));
        var options = answer()!;
        Assert.Equal([1, 29, 54], options.Parts!.Order());
        Assert.Equal([54], options.Drums!);

        int before = d.Studio.Midi.Tracks.Count;
        MidiImportDialog.Put(d.Studio, null, file, 0, options, d.Timeline);
        Ui.Pump();
        Assert.Equal(["Layer 2", "Layer 30"], d.Studio.Midi.Tracks.Skip(before).Select(t => t.Name));
        Assert.Equal(MidiStore.LaneOf(d.Studio.Midi.Tracks[before].Id), d.Editing.SelectedLane);
        Assert.StartsWith("Imported 55 tracks.mid: 4 notes on 2 tracks", d.Said[^1]);
    });

    [Fact]
    public void Drums_go_on_the_lanes_unless_they_are_said_to_be_none() => Ui.Run(() =>
    {
        using var d = new Desk();
        string file = MidiFiles.Write(Path.Combine(Ui.Root, "general midi.mid"), 1, ("Lead", [(1, 80, [60])]), ("Kit", [(10, null, [36, 38, 42, 81])]));
        var (h, answer) = Open(file);
        if (Environment.GetEnvironmentVariable("HSASSIST_PICTURES") is { Length: > 0 } pictures) h.Picture(Path.Combine(pictures, "midi gm.png"));
        Assert.Equal((false, true), (Drums(h, "Lead").IsChecked, Drums(h, "Kit").IsChecked));
        Assert.True(Says(h, "Drums become hits on your Sample lanes. 3 of 3 kinds of drums have a lane."));
        Click(h, Track(h, "Lead"));
        Click(h, h.Seen<Button>().Single(b => b.Content as string == "Import"));

        // Drums only: hits, and no empty MIDI track.
        int tracks = d.Studio.Midi.Tracks.Count;
        MidiImportDialog.Put(d.Studio, null, file, 30.1, answer()!, d.Timeline);
        Ui.Pump();
        Assert.Equal(tracks, d.Studio.Midi.Tracks.Count);
        Assert.EndsWith(": 3 drum hits on your Sample lanes (no lane for drum notes 81 (no drum)).", d.Said[^1]);

        int hits = d.Project.Hits.Count;
        (h, answer) = Open(file);
        Click(h, Drums(h, "Kit"));
        Assert.Equal("A MIDI track each (2)", Split(h));
        Assert.False(Says(h, "Drums become"));
        Click(h, h.Seen<Button>().Single(b => b.Content as string == "Import"));
        MidiImportDialog.Put(d.Studio, null, file, 30, answer()!, d.Timeline);
        Assert.Equal(["Lead", "Kit"], d.Studio.Midi.Tracks.Skip(tracks).Select(t => t.Name));
        Assert.Equal(hits, d.Project.Hits.Count);
    });
}
