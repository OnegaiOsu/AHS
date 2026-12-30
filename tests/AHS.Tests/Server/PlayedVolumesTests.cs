using HSAssist.Core.Audio;
using HSAssist.Core.Automation;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Refinement;
using HSAssist.Core.Separation;
using HSAssist.Server;
using HSAssist.Server.Playback;

namespace HSAssist.Tests.Server;

/// <summary>A project of 0.2.0 opened now: its volume boxes say what osu! played, so its map keeps its volumes.</summary>
public sealed class PlayedVolumesTests : IDisposable
{
    private const int Rate = 8000;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"hs-volumes-{Guid.NewGuid():N}");

    public PlayedVolumesTests() => Directory.CreateDirectory(_folder);
    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private ProjectSession Open(RefineFile? refine = null)
    {
        var silence = new AudioBuffer(Rate, [new float[Rate * 16], new float[Rate * 16]]);
        var grid = new BeatGrid(Enumerable.Range(0, 33).Select(i => i * 0.5).ToList(), 4, [new TempoSegment(0, 32, 0.5, true, 0)], 16);
        var result = new DrumPipelineResult
        {
            Mix = silence, Beats = null!, MemberDrumStems = new Dictionary<string, AudioBuffer>(), DrumStem = silence,
            Kit = new StemSet([new("kick", silence)]), Alignment = new GridAlignment(grid, 0, 0, "test"),
            TranscribedHits = [], Timings = [],
        };
        return ProjectSession.FromResult(Path.Combine(_folder, "song.wav"), _folder, result, refine ?? RefineFile.Load(Path.Combine(_folder, RefineFile.DefaultName)), new StemCache(Path.Combine(_folder, "stems")));
    }

    /// <summary>Lanes a to f and a MIDI track; b, c and the track in a group.</summary>
    private RefineFile Old(int version, params (string Key, double Db)[] boxes)
    {
        File.WriteAllText(Path.Combine(_folder, TrackGroups.FileName), """[{"id":"g1","name":"Group","members":["b","c","midi:m1"]}]""");
        return new()
        {
            InstrumentLanes = [.. "abcdef".Select(c => new InstrumentEntry { Id = c.ToString(), Type = "perc" })], PlacedOnly = true, AudioHash = "test", FormatVersion = version,
            Levels = boxes.ToDictionary(b => b.Key, b => double.IsNegativeInfinity(b.Db) ? 0 : Math.Pow(10, b.Db / 40)),
        };
    }

    /// <summary>What a box says, in dB (0 without an entry).</summary>
    private static double Box(ProjectSession p, string key) => p.Refine.Levels?.TryGetValue(key, out double level) == true ? 40 * Math.Log10(level) : 0;

    private static readonly (string, double)[] Some =
        [("a", -6), ("b", -6), ("c", 3), ("d", double.NegativeInfinity), ("e", 4), ("group:g1", 3), ("song", -9), ("global", -3), ("stem:kick", -6)];

    [Fact]
    public void Each_box_is_set_to_what_osu_played_through_the_tracks_the_groups_and_Mains()
    {
        var p = Open(Old(2, Some));
        Assert.Equal(-4, Box(p, "a"), 0.01);                    // two thirds of what it was turned down by
        Assert.Equal(-5, Box(p, "b"), 0.01);                    // -6 and the group's +3: -3 in all, heard at -2
        Assert.Equal((3, 0, 4, 3), (Box(p, "c"), Box(p, "f"), Box(p, "e"), Box(p, "group:g1")), new Near());
        Assert.Equal(0, p.Refine.Levels!["d"]);
        Assert.False(p.Refine.Levels.ContainsKey("f"));
        // What osu! never hears stays.
        Assert.Equal((-9, -3, -6), (Box(p, "song"), Box(p, "global"), Box(p, "stem:kick")), new Three());
        Assert.Equal((2, 2.0), (p.CarriedVolumes!.Boxes, Math.Round(p.CarriedVolumes.LargestDb, 2)));
        Assert.Contains("2 boxes were adjusted (up to 2.0 dB), so your map sounds the same.", p.CarriedVolumes.Note);

        // Once only.
        var levels = new Dictionary<string, double>(p.Refine.Levels);
        p.Flush();
        var again = Open();
        Assert.Null(again.CarriedVolumes);
        Assert.Equal(levels.OrderBy(l => l.Key), again.Refine.Levels!.OrderBy(l => l.Key));
    }

    [Fact]
    public void With_Main_turned_down_too_every_track_comes_out_as_it_did()
    {
        // What came out of each through all of its boxes: two thirds of the cut, a boost as it was.
        (string Key, double Db)[] boxes = [.. Some.Where(b => b.Item1 != "d"), (MainTrack.Id, -5)];
        double Set(string key) => boxes.FirstOrDefault(b => b.Key == key).Db;
        var p = Open(Old(2, boxes));
        MidiTracks.SaveAll(p, []);
        foreach (string lane in p.Instruments)
        {
            bool grouped = lane is "b" or "c";
            double then = Set(lane) + (grouped ? 3 : 0) - 5, now = Box(p, lane) + (grouped ? Box(p, "group:g1") : 0) + Box(p, MainTrack.Id);
            Assert.Equal(then < 0 ? then * 2 / 3 : then, now, 0.01);
        }
        Assert.Equal(-5 * 2 / 3.0, Box(p, MainTrack.Id), 0.01);
    }

    private static MidiTrack Track(bool frozen) => new("m1", "Keys", [new("c1", 0, 4, [new(0, 0.5, 60, 0.8)])], Frozen: frozen);

    [Fact]
    public void A_MIDI_track_is_set_too_and_one_frozen_with_a_volume_curve_plays_live_again()
    {
        var first = Open(Old(ProjectFormat.Current, ("midi:m1", -6)));
        MidiTracks.SaveAll(first, [Track(frozen: true)]);
        AutomationEndpoints.Change(first, f => { f.Set("midi:m1", AutomationParameter.Volume, new AutomationCurve([new(0, 60)], 0)); return true; });
        var p = Open(Old(2, ("midi:m1", -6)));
        Assert.Equal(-4, Box(p, "midi:m1"), 0.01);
        Assert.False(Assert.Single(MidiTracks.Load(p).Tracks).Frozen);
        Assert.Contains("No longer frozen: Keys.", p.CarriedVolumes!.Note);
        // Without a curve the audio is as it plays now, and stays.
        AutomationEndpoints.Change(first, f => { f.Set("midi:m1", AutomationParameter.Volume, new AutomationCurve([], 0)); return true; });
        MidiTracks.SaveAll(first, [Track(frozen: true)]);
        Directory.CreateDirectory(Path.GetDirectoryName(MidiTracks.FrozenPath(first, "m1"))!);
        File.WriteAllBytes(MidiTracks.FrozenPath(first, "m1"), [1]);
        p = Open(Old(2, ("midi:m1", 0)));
        Assert.True(Assert.Single(MidiTracks.Load(p).Tracks).Frozen);
        Assert.Null(p.CarriedVolumes!.Note);
    }

    [Fact]
    public void An_older_backup_put_back_is_brought_along_too_and_a_project_at_0_dB_says_nothing()
    {
        var p = Open(Old(2, ("a", -6)));
        string file = Path.Combine(_folder, RefineFile.DefaultName);
        File.WriteAllText(file, Old(2, ("a", -9)).ToJson());
        p.ReloadFromDisk();
        Assert.Equal(-6, Box(p, "a"), 0.01);
        Assert.Equal(ProjectFormat.Current, RefineFile.Load(file).FormatVersion);
        Assert.Null(Open(Old(2)).CarriedVolumes!.Note);
        Assert.Null(Open(Old(2, ("a", 0), ("song", -9))).CarriedVolumes!.Note);
    }

    private sealed class Near : IEqualityComparer<(double, double, double, double)>
    {
        public bool Equals((double, double, double, double) a, (double, double, double, double) b) =>
            Math.Abs(a.Item1 - b.Item1) + Math.Abs(a.Item2 - b.Item2) + Math.Abs(a.Item3 - b.Item3) + Math.Abs(a.Item4 - b.Item4) < 0.01;
        public int GetHashCode((double, double, double, double) x) => 0;
    }

    private sealed class Three : IEqualityComparer<(double, double, double)>
    {
        public bool Equals((double, double, double) a, (double, double, double) b) => Math.Abs(a.Item1 - b.Item1) + Math.Abs(a.Item2 - b.Item2) + Math.Abs(a.Item3 - b.Item3) < 0.01;
        public int GetHashCode((double, double, double) x) => 0;
    }
}
