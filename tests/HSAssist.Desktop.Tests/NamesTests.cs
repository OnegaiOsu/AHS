using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using HSAssist.Desktop.Midi;
using HSAssist.Server;

namespace HSAssist.Desktop.Tests;

/// <summary>Names that are cut to fit, and what the app calls its lanes.</summary>
public sealed class NamesTests
{
    [Fact]
    public void Pointing_at_a_name_that_is_cut_shows_it_whole() => Ui.Run(() =>
    {
        const string song = "Layer 14 of a very long name that no head has the room for", lane = "Closed hat with the long tail from the second pack", group = "Everything that plays in the second half of the song";
        using var d = new Desk(midiTracks: 1);
        string midi = MidiStore.LaneOf(d.Studio.Midi.Tracks[0].Id);
        d.Studio.Midi.Rename(d.Studio.Midi.Tracks[0].Id, song);
        d.Project.SetInstrument("hat", lane, null);
        TrackGroups.Save(d.Project, [new TrackGroup("g1", group, ["kick", "snare"])]);
        d.Studio.Changed();
        d.Timeline.Rebuild();
        Ui.Pump(100);
        string? Tip(string begins) => d.Seen<TextBlock>().Where(t => t.Text?.StartsWith(begins, StringComparison.Ordinal) == true).Select(t => ToolTip.GetTip(t) as string).FirstOrDefault(t => t is not null);
        Assert.Equal((song, lane, $"{group} (2)"), (Tip("Layer 14"), Tip("Closed hat with"), Tip("Everything that")));

        // The clip panel's title.
        d.Editing.SelectedLane = midi;
        d.Window.ProjectView!.Detail.Show(device: false);
        Ui.Pump(100);
        Assert.Contains(d.Seen<DetailPanel>().Single().GetVisualDescendants().OfType<TextBlock>(), t => t.Text == song && ToolTip.GetTip(t) as string == song);
    });

    [Fact]
    public void A_lane_for_samples_is_called_a_Sample_lane() => Ui.Run(() =>
    {
        using var d = new Desk(midiTracks: 1);
        d.Editing.SelectedLane = MidiStore.LaneOf(d.Studio.Midi.Tracks[0].Id);
        d.Timeline.Focus();
        d.Press(Key.C);
        Ui.Pump(100);
        Assert.Equal("Only Sample lanes can be armed.", d.Said[^1]);
        Assert.Contains(d.Seen<TextBlock>(), t => t.Text == "Click: hear it. Samples go on Sample lanes.");
    });
}
