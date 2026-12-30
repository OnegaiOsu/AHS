using HSAssist.Server;

namespace HSAssist.Desktop.Tests;

/// <summary>One undo brings a deleted track back, whatever it was in and whatever was open on it.</summary>
public sealed class DeleteTracksTests
{
    private const string Midi = "midi:m1";
    private const string S0 = "UzA=", S1 = "UzE=";

    private static void Delete(Desk desk, params string[] tracks)
    {
        desk.Timeline.DeleteTracks(tracks);
        Ui.Pump(600);                           // the watch has seen it all
        Assert.DoesNotContain(desk.Studio.TrackOrder(), tracks.Contains);
    }

    private static void Step(Desk desk, bool undo)
    {
        Assert.True(undo ? desk.Studio.Undo() : desk.Studio.Redo());
        desk.Window.ProjectView!.Refresh();     // as the window does after it
        Ui.Pump(600);
    }

    private static void Group(Desk desk, params string[] members)
    {
        TrackGroups.Save(desk.Project, [new TrackGroup("g1", "Synths", [.. members])]);
        desk.PutChain("group:g1", new HSAssist.Plugins.LaneChain([desk.Plugin("d2", "Saturn 2", S0)]));
        desk.Timeline.Rebuild();
        Ui.Pump(600);
    }

    [Fact]
    public void A_midi_track_comes_back_with_its_clips() => Ui.Run(() =>
    {
        using var desk = new Desk(midiTracks: 2);
        desk.Studio.Midi.SetClips("m1", [new("c1", 2, 4, [new(0, 0.5, 60, 0.8), new(1, 0.5, 64, 0.6)])]);
        Ui.Pump(600);
        Delete(desk, Midi);
        Step(desk, undo: true);
        Assert.Equal(["m1", "m2"], desk.Studio.Midi.Tracks.Select(t => t.Id));
        Assert.Equal(2, desk.Studio.Midi.Track("m1")!.Clips![0].Notes.Count);
        Assert.NotNull(desk.Timeline.RowOf(Midi));
    });

    [Theory]
    [InlineData(Midi, "midi:m2")]
    [InlineData(Midi)]                          // the group goes with it, and its devices
    [InlineData("kick", "snare")]
    [InlineData("kick", Midi)]
    public void A_track_of_a_group_comes_back_in_it(params string[] members) => Ui.Run(() =>
    {
        using var desk = new Desk(midiTracks: 2);
        Group(desk, members);
        var before = desk.Studio.TrackOrder();
        Delete(desk, members[0]);
        for (int i = 0; i < 2; i++)
        {
            Step(desk, undo: true);
            Assert.Equal(before, desk.Studio.TrackOrder());
            Assert.Equal(members, TrackGroups.Load(desk.Project).Single().Members);
            Assert.Single(Chains.Read(desk.Project).Of("group:g1").Devices);
            Step(desk, undo: false);
            Assert.DoesNotContain(members[0], desk.Studio.TrackOrder());
            Assert.Equal(members[1..], TrackGroups.Load(desk.Project).SelectMany(g => g.Members));
        }
    });

    [Fact]
    public void A_group_that_names_a_track_that_is_gone_is_put_right_as_the_project_opens() => Ui.Run(() =>
    {
        using var desk = new Desk(midiTracks: 2);
        TrackGroups.Save(desk.Project, [new TrackGroup("g1", "Synths", [Midi, "midi:m9"]), new TrackGroup("g2", "Gone", ["midi:m8"])]);
        desk.PutChain("group:g2", new HSAssist.Plugins.LaneChain([desk.Plugin("d2", "Saturn 2", S0)]));
        desk.Reopen();
        Assert.Equal([Midi], TrackGroups.Load(desk.Project).Single().Members);
        Assert.Empty(Chains.Read(desk.Project).Of("group:g2").Devices);
        Ui.Pump(600);
        Assert.False(desk.Studio.History.CanUndo);
    });

    [Fact]
    public void Drawing_the_timeline_changes_nothing_in_the_project() => Ui.Run(() =>
    {
        using var desk = new Desk(midiTracks: 2);
        TrackGroups.Save(desk.Project, [new TrackGroup("g1", "Synths", [Midi, "midi:m9"]), new TrackGroup("g2", "Gone", ["midi:m8"])]);
        desk.Studio.History.Reset();
        desk.Timeline.Rebuild();                                // these groups are new to it: what is muted is saved with the view
        Ui.Pump(1500);
        Dictionary<string, DateTime> Files() => Directory.EnumerateFiles(desk.Folder, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.GetLastWriteTimeUtc);
        var before = Files();
        int steps = desk.Studio.History.Steps;
        for (int i = 0; i < 3; i++) { desk.Timeline.Rebuild(); Ui.Pump(400); }
        Ui.Pump(1000);
        Assert.Equal(before, Files());
        Assert.Equal(steps, desk.Studio.History.Steps);
        Assert.False(desk.Studio.History.CanUndo);
    });

    [Fact]
    public void A_turn_in_its_plug_ins_window_just_before_is_the_step_before_the_deletion() => Ui.Run(() =>
    {
        using var desk = new Desk(midiTracks: 1);
        desk.AddEffect(Midi, "Pro-Q 3", S0);
        desk.OpenWindow(Midi);
        Ui.Pump(600);
        desk.Turn(Midi, S1, asked: "tell");
        Delete(desk, Midi);
        Ui.Until(() => desk.HostLog().Contains($"closed {Midi}/d1"), "the window closes");
        Ui.Pump(600);
        Step(desk, undo: true);
        Assert.Single(desk.Studio.Midi.Tracks);
        Assert.Equal(S1, desk.Saved(Midi));
        Step(desk, undo: true);
        Assert.Single(desk.Studio.Midi.Tracks);
        Assert.Equal(S0, desk.Saved(Midi));
    });

    [Fact]
    public void Settings_that_come_after_the_deletion_are_no_step() => Ui.Run(() =>
    {
        using var desk = new Desk(midiTracks: 1);
        desk.AddEffect(Midi, "Pro-Q 3", S0);
        Ui.Pump(600);
        Delete(desk, Midi);
        desk.Studio.History.Keep(desk.Folder, [new KeptSettings(Midi, "d1", null, S1)]);
        Assert.Equal(S1, desk.Saved(Midi));
        Step(desk, undo: true);
        Assert.Single(desk.Studio.Midi.Tracks);
        Assert.True(desk.Studio.History.CanRedo);
    });
}
