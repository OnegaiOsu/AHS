using Avalonia.Controls;
using Avalonia.VisualTree;
using AHS.Desktop.Timeline;
using AHS.Plugins;
using AHS.Server;

namespace AHS.Desktop.Tests;

/// <summary>A MIDI track is frozen in the project the freeze started in, whatever is open once it is done.</summary>
public sealed class FreezeTests
{
    private const string Lane = "midi:m1";

    /// <summary>A project with a synth on its MIDI track, whose render waits until <see cref="Finish"/>.</summary>
    private static (Desk Desk, string Held) Open()
    {
        var desk = new Desk(midiTracks: 1);
        desk.Studio.Midi.SetClips("m1", [new MidiClip("c1", 0, 2, [new MidiNote(0, 0.5, 60, 0.8)])]);
        var synth = desk.Plugin("instrument", "Serum 2");
        desk.PutChain(Lane, new LaneChain([]) { Instrument = synth });
        File.WriteAllText(synth.Path + ".held", "");
        return (desk, synth.Path + ".held");
    }

    private static bool Finish(Task<bool> freeze, string held)
    {
        Assert.False(freeze.IsCompleted);
        File.Delete(held);
        Desk.Done(freeze, "the freeze");
        return freeze.Result;
    }

    private static MidiTrack Saved(ProjectSession p) => Assert.Single(MidiTracks.Load(p).Tracks);

    [Fact]
    public void In_the_open_project_the_track_is_frozen() => Ui.Run(() =>
    {
        var (desk, held) = Open();
        using var _ = desk;
        Assert.True(Finish(desk.Studio.FreezeMidi("m1"), held));
        Assert.True(desk.Studio.Midi.Track("m1")!.Frozen);
        Assert.True(Saved(desk.Project).Frozen);
        Assert.True(File.Exists(MidiTracks.FrozenPath(desk.Project, "m1")));
    });

    [Fact]
    public void Another_project_opened_meanwhile_stays_as_it_is() => Ui.Run(() =>
    {
        var (desk, held) = Open();
        using var _ = desk;
        using var other = new Desk(midiTracks: 1);
        var (first, next) = (desk.Project, other.Project);
        string before = File.ReadAllText(MidiTracks.PathOf(next));
        var freeze = desk.Studio.FreezeMidi("m1");
        desk.Studio.State.Session = next;
        desk.Studio.Show(new OpenJob(next.AudioPath) { Finished = true });
        Assert.True(Finish(freeze, held));
        Assert.Equal(before, File.ReadAllText(MidiTracks.PathOf(next)));
        Assert.False(desk.Studio.Midi.Track("m1")!.Frozen);
        Assert.True(Saved(first).Frozen);
        Assert.Single(Saved(first).Clips!);
        Assert.True(File.Exists(MidiTracks.FrozenPath(first, "m1")));
        Assert.False(File.Exists(MidiTracks.FrozenPath(next, "m1")));
    });

    /// <summary>The next project is open a moment before its tracks are read: until then the ones here are the last project's.</summary>
    [Fact]
    public void Nor_do_the_tracks_of_one_project_go_into_the_next_while_that_opens() => Ui.Run(() =>
    {
        var (desk, held) = Open();
        using var _ = desk;
        using var other = new Desk(midiTracks: 1);
        var (first, next) = (desk.Project, other.Project);
        string before = File.ReadAllText(MidiTracks.PathOf(next));
        var freeze = desk.Studio.FreezeMidi("m1");
        desk.Studio.State.Session = next;
        Assert.True(Finish(freeze, held));
        desk.Studio.Midi.Rename("m1", "Lead");
        Assert.Equal(before, File.ReadAllText(MidiTracks.PathOf(next)));
        Assert.Equal((true, "Lead"), (Saved(first).Frozen, Saved(first).Name));
        desk.Studio.Show(new OpenJob(next.AudioPath) { Finished = true });
        Assert.False(desk.Studio.Midi.Track("m1")!.Frozen);
        Assert.Empty(desk.Studio.Midi.Track("m1")!.Clips!);
    });

    [Fact]
    public void The_same_project_opened_again_meanwhile_has_it_frozen() => Ui.Run(() =>
    {
        var (desk, held) = Open();
        using var _ = desk;
        var freeze = desk.Studio.FreezeMidi("m1");
        desk.Reopen();
        Assert.True(Finish(freeze, held));
        Assert.True(desk.Studio.Midi.Track("m1")!.Frozen);
        Assert.True(Saved(desk.Project).Frozen);
    });

    private static void OpenNext(Desk desk, ProjectSession next)
    {
        desk.Studio.State.Session = next;
        desk.Studio.Show(new OpenJob(next.AudioPath) { Finished = true });
    }

    /// <summary>Longer than a view waits before it is saved.</summary>
    private static void Settle() => Ui.Pump(1000);

    /// <summary>Frozen with the head's own button: the view it was pressed in is closed once the track is frozen.</summary>
    [Fact]
    public void A_view_closed_meanwhile_leaves_the_loop_the_stems_and_the_saved_view_of_the_next_project_alone() => Ui.Run(() =>
    {
        var (desk, held) = Open();
        using var _ = desk;
        using var other = new Desk(midiTracks: 1);
        var (first, next) = (desk.Project, other.Project);
        desk.Editing.SetLoop(new Span(4, 8), on: true);
        desk.Editing.Toggle(desk.Editing.Muted, "snare");
        Settle();
        var freeze = desk.Row(Lane).Head.GetVisualDescendants().OfType<Control>().First(c => ToolTip.GetTip(c) is string tip && tip.StartsWith("Freeze", StringComparison.Ordinal));
        desk.Click(freeze, freeze.Bounds.Width / 2, freeze.Bounds.Height / 2);
        Ui.Until(() => desk.Studio.Job is not null, "the freeze to start");
        OpenNext(desk, next);
        Settle();
        // Heard another way than the project was saved, and its view not saved yet when the freeze ends.
        desk.Studio.Stems["drums"] = 0.5;
        desk.Studio.SongMuted = true;
        desk.Editing.SetLoop(new Span(10, 12), on: true);
        desk.Editing.Toggle(desk.Editing.Muted, "kick");
        File.Delete(held);
        Ui.Until(() => Saved(first).Frozen, "the freeze", 30);
        Settle();
        Assert.Equal(new double[] { 10, 12 }, desk.Studio.Loop);
        Assert.Equal(0.5, desk.Studio.Stems.GetValueOrDefault("drums"));
        Assert.True(desk.Studio.SongMuted);
        Assert.Contains("kick", desk.Studio.Silenced);
        Assert.DoesNotContain("snare", desk.Studio.Silenced);
        var saved = new RowHeights(next.OutDir);
        Assert.Equal(["kick"], saved.Muted);
        Assert.Equal(["drums"], saved.StemsOn);
        Assert.True(saved.SongMuted);
        Assert.Equal(["snare"], new RowHeights(first.OutDir).Muted);
    });

    /// <summary>The view is saved a moment after a change; another project may be open by then.</summary>
    [Fact]
    public void A_change_just_before_another_project_opens_is_saved_with_its_own_projects_stems() => Ui.Run(() =>
    {
        using var desk = new Desk();
        using var other = new Desk();
        var (first, next) = (desk.Project, other.Project);
        other.Studio.Stems["drums"] = 1;
        other.Editing.Toggle(other.Editing.Muted, "hat");
        Settle();
        Assert.Equal(["drums"], new RowHeights(next.OutDir).StemsOn);
        desk.Studio.Stems["kit_kick"] = 1;
        desk.Editing.Toggle(desk.Editing.Muted, "kick");
        OpenNext(desk, next);
        Settle();
        var saved = new RowHeights(first.OutDir);
        Assert.Equal(["kick"], saved.Muted);
        Assert.Equal(["kit_kick"], saved.StemsOn);
        Assert.Equal("drums", Assert.Single(desk.Studio.Stems.Keys));
    });
}
