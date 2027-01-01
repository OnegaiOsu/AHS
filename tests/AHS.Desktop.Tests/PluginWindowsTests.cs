using AHS.Core.Audio;
using AHS.Plugins;
using AHS.Server;

namespace AHS.Desktop.Tests;

/// <summary>
/// The windows of plug-ins that are deleted, and those on tracks that do not play. The stand-in host closes no window by itself, so a
/// window that closes here was closed by the app.
/// </summary>
public sealed class PluginWindowsTests
{
    private const string Midi = "midi:m1";
    private const string S0 = "UzA=";

    private static void Closes(Desk desk, string lane, Action change)
    {
        desk.OpenWindow(lane);
        Ui.Pump(400);
        Assert.True(Open(desk, lane));
        change();
        Ui.Until(() => !Open(desk, lane), "the window closes");
        Ui.Until(() => desk.HostLog().Contains($"closed {lane}/d1"), "the plug-in host to hear of it");
    }

    private static bool Open(Desk desk, string lane) => desk.Studio.Plugins.IsOpen(PluginService.EditorKey(desk.Folder, lane, "d1"));

    private static void Freeze(Desk desk)
    {
        string file = MidiTracks.FrozenPath(desk.Project, "m1");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        AudioFile.WriteWav(file, new AudioBuffer(8000, [new float[8000], new float[8000]]));
        desk.Studio.Midi.SetFrozen("m1", true);
    }

    [Fact]
    public void The_window_of_a_deleted_plug_in_closes() => Ui.Run(() =>
    {
        using var desk = new Desk();
        desk.AddEffect("kick", "Pro-Q 3", S0);
        desk.AddEffect("snare", "Pro-Q 3", S0);
        desk.OpenWindow("snare");
        Closes(desk, "kick", () => Chains.RemoveDevice(desk.Project, "kick", "d1"));
        Assert.True(Open(desk, "snare"));
    });

    [Fact]
    public void So_does_that_of_one_whose_adding_is_undone() => Ui.Run(() =>
    {
        using var desk = new Desk();
        desk.Studio.History.Reset();
        desk.AddEffect("kick", "Pro-Q 3", S0);
        desk.Studio.History.Commit();
        Closes(desk, "kick", () => Assert.True(desk.Studio.Undo()));
    });

    [Fact]
    public void And_when_another_plug_in_is_in_its_place() => Ui.Run(() =>
    {
        using var desk = new Desk();
        desk.AddEffect("kick", "Pro-Q 3", S0);
        Closes(desk, "kick", () => desk.AddEffect("kick", "Saturn 2", S0));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void And_when_its_track_is_deleted(bool frozen) => Ui.Run(() =>
    {
        using var desk = new Desk(midiTracks: 1);
        desk.AddEffect(Midi, "Pro-Q 3", S0);
        if (frozen) Freeze(desk);
        Closes(desk, Midi, () => desk.Studio.Midi.Remove("m1"));
        // Its devices stay saved: undo brings the track back whole.
        Assert.Single(Chains.Read(desk.Project).Of(Midi).Devices);
    });

    [Fact]
    public void A_frozen_tracks_window_stays_while_the_plug_in_is_there() => Ui.Run(() =>
    {
        using var desk = new Desk(midiTracks: 1);
        desk.AddEffect(Midi, "Pro-Q 3", S0);
        Freeze(desk);
        desk.OpenWindow(Midi);
        desk.AddEffect("kick", "Saturn 2", S0);
        Ui.Pump(700);
        Assert.True(Open(desk, Midi));
        // Nothing of the track is loaded for playback but its audio.
        Assert.DoesNotContain(Midi, desk.HostLog().Last(l => l.StartsWith("load", StringComparison.Ordinal)));
    });

    [Fact]
    public void Undo_and_redo_reach_the_window_of_a_frozen_track() => Ui.Run(() =>
    {
        using var desk = new Desk(midiTracks: 1);
        desk.AddEffect(Midi, "Pro-Q 3", S0);
        Freeze(desk);
        desk.Studio.History.Reset();
        desk.OpenWindow(Midi);
        desk.Turn(Midi, "UzE=");
        Ui.Until(() => desk.Saved(Midi) == "UzE=", "the first turn");
        desk.Turn(Midi, "UzI=");
        Ui.Until(() => desk.Saved(Midi) == "UzI=", "the second turn");
        List<string> Given() => [.. desk.HostLog().Where(l => l.StartsWith("given ", StringComparison.Ordinal))];
        Assert.True(desk.Studio.Undo());
        Ui.Until(() => Given().Count == 1, "the settings from before");
        Assert.True(desk.Studio.Undo());
        Ui.Until(() => Given().Count == 2, "the ones it had at first");
        Assert.True(desk.Studio.Redo());
        Ui.Until(() => Given().Count == 3, "those after it");
        Assert.Equal([$"given {Midi}/d1=UzE=", $"given {Midi}/d1={S0}", $"given {Midi}/d1=UzE="], Given());
        Assert.Equal("UzE=", desk.Saved(Midi));
    });

    /// <summary>The files are whole by then: what shows them waits, and the plug-ins' windows get their settings all the same.</summary>
    [Fact]
    public void An_undo_is_done_also_when_a_file_is_taken_as_the_window_reads_it() => Ui.Run(() =>
    {
        using var desk = new Desk(midiTracks: 1);
        desk.AddEffect(Midi, "Pro-Q 3", S0);
        Freeze(desk);
        desk.Studio.History.Reset();
        desk.OpenWindow(Midi);
        desk.Turn(Midi, "UzE=");
        Ui.Until(() => desk.Saved(Midi) == "UzE=", "the turn");
        bool free = false;
        int shown = 0;
        desk.Studio.ProjectChanged += () => { if (!free) throw new IOException("It is being used by another process."); shown++; };
        desk.Said.Clear();
        Assert.True(desk.Studio.Undo());
        Assert.Equal(S0, desk.Saved(Midi));
        Ui.Until(() => desk.HostLog().Contains($"given {Midi}/d1={S0}"), "the settings from before");
        Ui.Pump(700);
        Assert.Equal(0, shown);
        free = true;
        Ui.Until(() => shown > 0, "the window to follow");
        Assert.DoesNotContain(desk.Said, s => s.Contains("failed", StringComparison.Ordinal) || s.Contains("wrong", StringComparison.Ordinal));
        Assert.True(desk.Studio.Redo());
        Assert.Equal("UzE=", desk.Saved(Midi));
    });

    [Fact]
    public void The_plug_ins_of_a_track_without_an_instrument_and_of_a_group_with_nothing_else_are_playbacks() => Ui.Run(() =>
    {
        using var desk = new Desk(midiTracks: 2);
        desk.AddEffect(Midi, "Pro-Q 3", S0);
        TrackGroups.Save(desk.Project, [new TrackGroup("g1", "Synths", ["midi:m2"])]);
        desk.PutChain("group:g1", new LaneChain([desk.Plugin("d2", "Saturn 2", S0)]));
        desk.OpenWindow(Midi);
        Assert.Contains($"load group:g1/d2={S0} {Midi}/d1={S0}|", string.Join('\n', desk.HostLog()));
    });
}
