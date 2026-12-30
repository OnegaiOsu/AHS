using HSAssist.Core.Audio;
using HSAssist.Core.Automation;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Refinement;
using HSAssist.Core.Separation;
using HSAssist.Plugins;
using HSAssist.Server;

namespace HSAssist.Tests.Server;

/// <summary>A new track never starts with what a deleted one left saved, and what it left stays for undo.</summary>
public sealed class TrackLeftoversTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "hsassist-leftovers-" + Guid.NewGuid().ToString("N"));

    public TrackLeftoversTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private ProjectSession Open(Dictionary<string, double>? levels = null)
    {
        const int rate = 8000;
        var silence = new AudioBuffer(rate, [new float[rate * 16], new float[rate * 16]]);
        var grid = new BeatGrid(Enumerable.Range(0, 33).Select(i => i * 0.5).ToList(), 4, [new TempoSegment(0, 32, 0.5, true, 0)], 16);
        var result = new DrumPipelineResult
        {
            Mix = silence, Beats = null!, MemberDrumStems = new Dictionary<string, AudioBuffer>(), DrumStem = silence,
            Kit = new StemSet([new("kick", silence)]), Alignment = new GridAlignment(grid, 0, 0, "test"),
            TranscribedHits = [], Timings = [],
        };
        var refine = new RefineFile { InstrumentLanes = [new() { Id = "kick", Type = "kick" }], PlacedOnly = true, AudioHash = "test", Levels = levels };
        return ProjectSession.FromResult(Path.Combine(_folder, "song.wav"), _folder, result, refine, new StemCache(Path.Combine(_folder, "stems")));
    }

    private static void Instrument(ProjectSession p, string key)
    {
        var chains = ChainEndpoints.Load(p);
        chains.Lanes[key] = new LaneChain([]) { Instrument = new ChainDevice("d1", "synth.vst3", "", "Synth", "Someone", "") };
        chains.Save(ChainEndpoints.PathOf(p));
    }

    [Fact]
    public void The_first_track_is_m1_and_the_next_m2()
    {
        var p = Open();
        var (tracks, first) = MidiTracks.AddTo(p, []);
        var (_, second) = MidiTracks.AddTo(p, tracks);
        Assert.Equal(("m1", "MIDI 1"), (first.Id, first.Name));
        Assert.Equal(("m2", "MIDI 2"), (second.Id, second.Name));
    }

    [Fact]
    public void A_deleted_tracks_instrument_does_not_come_with_a_new_track_and_stays_saved()
    {
        var p = Open();
        Instrument(p, "midi:m1");
        var (_, added) = MidiTracks.AddTo(p, []);
        Assert.Equal(("m2", "MIDI 1"), (added.Id, added.Name));
        Assert.Null(ChainEndpoints.Read(p).Of(added.Lane).Instrument);
        Assert.NotNull(ChainEndpoints.Read(p).Of("midi:m1").Instrument);
    }

    /// <summary>An undo puts the whole file back; the next one may come before the clock of the files has moved on.</summary>
    [Fact]
    public void Settings_an_undo_puts_back_are_seen_even_at_the_same_size_and_time()
    {
        var p = Open();
        string file = ChainEndpoints.PathOf(p);
        string State() => ChainEndpoints.Read(p).Of("kick").Devices[0].State;
        void Save(string state)
        {
            var chains = ChainEndpoints.Load(p);
            chains.Lanes["kick"] = new LaneChain([new ChainDevice("d1", "eq.vst3", "", "EQ", "Someone", state)]);
            chains.Save(file);
        }
        Save("UzA=");
        string before = File.ReadAllText(file);
        Save("UzE=");
        Assert.Equal("UzE=", State());
        var at = File.GetLastWriteTimeUtc(file);
        HSAssist.Core.IO.AtomicFile.WriteAllText(file, before);
        File.SetLastWriteTimeUtc(file, at);
        Assert.Equal("UzA=", State());
    }

    [Fact]
    public void Nor_its_level_automation_pan_or_frozen_audio()
    {
        var p = Open(new() { ["midi:m1"] = 0.5 });
        AutomationEndpoints.Change(p, a =>
        {
            a.Set("midi:m2", AutomationParameter.Volume, new AutomationCurve([new(0, -6)], 0));
            a.SetPan("midi:m3", 0.5);
            a.Overridden.Add(AutomationFile.KeyOf("midi:m4", AutomationParameter.Pan));
            return true;
        });
        Directory.CreateDirectory(Path.Combine(_folder, "frozen"));
        File.WriteAllBytes(MidiTracks.FrozenPath(p, "m5"), []);
        Assert.Equal("m6", MidiTracks.AddTo(p, []).Added.Id);
    }

    [Fact]
    public void A_lane_added_again_starts_empty_under_the_same_name()
    {
        var p = Open(new() { ["kick"] = 0.25 });
        Instrument(p, "kick");
        p.Refine.Corrections["kick"] = new LaneCorrections();
        p.RemoveInstrument("kick");
        string again = p.AddInstrument("kick");
        var lane = Assert.Single(p.Lanes);
        Assert.Equal(("kick-2", "kick", "Kick"), (again, lane.Type, lane.Name));
        Assert.Null(ChainEndpoints.Read(p).Of(again).Instrument);
        Assert.False(p.Refine.Levels!.ContainsKey(again));
        Assert.NotNull(ChainEndpoints.Read(p).Of("kick").Instrument);      // kept for undo
        // A second one is told apart from it, and a lane named by the user keeps that name.
        Assert.Equal("kick-3", p.AddInstrument("kick"));
        Assert.Equal("Kick 2", p.Lanes[1].Name);
        p.AddInstrument("perc", "Shaker");
        Assert.Equal("Shaker", p.Lanes[2].Name);
    }

    [Fact]
    public void Lanes_nothing_was_left_by_are_numbered_as_before()
    {
        var p = Open();
        Assert.Equal(["snare", "snare-2", "kick-2"], new[] { p.AddInstrument("snare"), p.AddInstrument("snare"), p.AddInstrument("kick") });
        Assert.All(p.Lanes, l => Assert.Null(l.Name));
    }

    [Fact]
    public void A_duplicated_lane_does_not_get_what_a_deleted_one_left()
    {
        var p = Open(new() { ["kick-2"] = 0.25 });
        Instrument(p, "kick-3");
        string copy = p.DuplicateInstrument("kick");
        Assert.Equal("kick-4", copy);
        Assert.Equal(["kick", "kick-4"], p.Instruments);
        Assert.Equal("Kick 2", p.Lanes[1].Name);
    }
}
