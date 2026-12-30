using HSAssist.Plugins;
using HSAssist.Server;

namespace HSAssist.Desktop.Tests;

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
}
