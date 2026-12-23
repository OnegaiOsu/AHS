using HSAssist.Core.Audio;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Refinement;
using HSAssist.Core.Separation;
using HSAssist.Server;

namespace HSAssist.Tests.Server;

/// <summary>
/// A project as the editor drives it, without the models: opening (and upgrading a project from before
/// placed-only hits), placing, pasting, moving, deleting, and the files put back by undo.
/// </summary>
public sealed class ProjectSessionTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "hsassist-project-" + Guid.NewGuid().ToString("N"));

    public ProjectSessionTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>A 16 s silent song at 120 BPM (beats every 0.5 s), with the given kit onsets as its "transcription".</summary>
    private ProjectSession Open(RefineFile refine, IReadOnlyList<DrumHit>? onsets = null)
    {
        const int rate = 8000;
        var silence = new AudioBuffer(rate, [new float[rate * 16], new float[rate * 16]]);
        var times = Enumerable.Range(0, 33).Select(i => i * 0.5).ToList();
        var grid = new BeatGrid(times, 4, [new TempoSegment(0, 32, 0.5, true, 0)], 16);
        var result = new DrumPipelineResult
        {
            Mix = silence, Beats = null!, MemberDrumStems = new Dictionary<string, AudioBuffer>(), DrumStem = silence,
            Kit = new StemSet([new("kick", silence)]), Alignment = new GridAlignment(grid, 0, 0, "test"),
            SuggestedSections = new(() => new SongSections([new Section(1, 8, "Song")])), TranscribedHits = onsets ?? [], Timings = [],
        };
        refine.AudioHash ??= "test";
        return ProjectSession.FromResult(Path.Combine(_folder, "song.wav"), _folder, result, refine, new StemCache(Path.Combine(_folder, "stems")));
    }

    private static RefineFile Empty() => new() { InstrumentLanes = [new() { Id = "kick", Type = "kick" }, new() { Id = "snare", Type = "snare" }], PlacedOnly = true };

    private static List<(string Lane, double Time)> Hits(ProjectSession p) =>
        p.Hits.Select(h => (h.Instrument!, Math.Round(h.OutputTime, 3))).ToList();

    [Fact]
    public void The_files_of_removed_features_go_when_a_project_opens_and_nothing_else_does()
    {
        File.WriteAllText(Path.Combine(_folder, "ghosts.json"), "{\"bars\":[{\"lane\":\"kick\",\"bar\":3}]}");
        File.WriteAllText(Path.Combine(_folder, "history.json"), "{\"Undo\":[],\"Redo\":[]}");
        File.WriteAllText(Path.Combine(_folder, "view.json"), "{\"showGhosts\":false}");
        var p = Open(Empty());
        Assert.False(File.Exists(Path.Combine(_folder, "ghosts.json")));
        Assert.False(File.Exists(Path.Combine(_folder, "history.json")));
        Assert.True(File.Exists(Path.Combine(_folder, "view.json")));       // the view file keeps loading: an unknown field is ignored
        Assert.Empty(p.Hits);
    }

    [Fact]
    public void Each_lane_is_drawn_over_its_own_stem_else_the_drums_else_the_song()
    {
        var p = Open(Empty());                      // the kit has a kick stem only
        Assert.Equal("kit_kick", StemMap.OverlayOfLane(p, "kick"));
        Assert.Equal("drums", StemMap.OverlayOfLane(p, "snare"));      // no snare stem: the drum stem
        Assert.Equal("drums", StemMap.OverlayOfLane(p, "perc"));
        Assert.Equal("nodrums", StemMap.OverlayOfMidiTrack(p));
    }

    [Fact]
    public void A_project_from_before_keeps_every_hit_it_showed_as_placed_hits()
    {
        // Old model: the kick lane used detected hits (one rejected, one added by hand, one confirmed),
        // the snare lane did not; detected snares must not appear.
        var old = new RefineFile
        {
            InstrumentLanes = [new() { Id = "kick", Type = "kick" }, new() { Id = "snare", Type = "snare" }],
            Detect = new(StringComparer.OrdinalIgnoreCase) { ["kick"] = true, ["snare"] = false },
            Corrections = new() { ["kick"] = new LaneCorrections { Add = [3.0], Reject = [2.0], Confirm = [1.0] } },
        };
        DrumHit Detected(DrumLane lane, double t, double v) => new(lane, t, v, 0.9);
        var p = Open(old, [Detected(DrumLane.Kick, 1.0, 0.6), Detected(DrumLane.Kick, 2.0, 0.7), Detected(DrumLane.Snare, 1.5, 0.5)]);

        Assert.Equal([("kick", 1.0), ("kick", 3.0)], Hits(p));
        Assert.Equal(0.6, p.Hits[0].Velocity, 3);           // a detected hit keeps its velocity
        Assert.True(p.Refine.PlacedOnly);
        Assert.Empty(p.Refine.Detect);
        Assert.Equal(2, p.Refine.Corrections["kick"].Hits.Count);
        // Saved: reopening reads placed hits only, the same.
        var again = Open(RefineFile.Load(Path.Combine(_folder, RefineFile.DefaultName)));
        Assert.Equal(Hits(p), Hits(again));
    }

    [Fact]
    public void Paste_replaces_the_range_in_one_step_and_the_file_from_before_brings_it_back()
    {
        var p = Open(Empty());
        p.AddHits("kick", [0.0, 0.5, 1.0]);
        p.AddHit("snare", 4.25);
        var before = Hits(p);
        string file = Path.Combine(_folder, RefineFile.DefaultName), saved = File.ReadAllText(file);
        int steps = 0;
        p.BeforeEdit += () => steps++;
        // Ctrl+C on kick 0-2 s, Ctrl+V at 4 s into the snare lane: replaces the snare hit at 4.25.
        p.PasteHits(new Dictionary<string, List<double>> { ["snare"] = [4.0, 4.5, 5.0] }, 4, 6);
        Assert.Equal([4.0, 4.5, 5.0], Hits(p).Where(h => h.Lane == "snare").Select(h => h.Time));
        Assert.Equal(1, steps);
        // What the app's undo does: the file as it was, then read again.
        File.WriteAllText(file, saved);
        p.ReloadFromDisk();
        Assert.Equal(before, Hits(p));
    }

    [Fact]
    public void Dragging_a_selection_moves_its_hits_and_keeps_their_velocity()
    {
        var p = Open(Empty());
        p.AddHits("kick", [0.0, 0.5]);
        p.PasteHits(new Dictionary<string, List<double>> { ["kick"] = [2.0, 2.5] }, 2, 3, fromStart: 0, fromEnd: 1);
        Assert.Equal([2.0, 2.5], Hits(p).Select(h => h.Time));
        p.MoveHit("kick", 2.0, 3.0);
        Assert.Equal([2.5, 3.0], Hits(p).Select(h => h.Time));
        Assert.All(p.Hits, h => Assert.Equal(0.8, h.Velocity, 3));
    }

    [Fact]
    public void Delete_clears_a_range_on_the_lanes_given_only()
    {
        var p = Open(Empty());
        p.AddHits("kick", [1.0, 2.0, 3.0]);
        p.AddHits("snare", [2.0]);
        Assert.Equal(1, p.DeleteHits(["kick"], 1.5, 3.0));
        Assert.Equal([("kick", 1.0), ("kick", 3.0), ("snare", 2.0)], Hits(p).OrderBy(h => h.Lane).ThenBy(h => h.Time));
    }

    [Fact]
    public void Saved_hit_velocities_survive_edits_and_a_midi_file_has_every_drum_hit_full()
    {
        var file = Empty();
        file.Corrections["kick"] = new LaneCorrections { Hits = [new(1.0, 0.2), new(2.0, 0.6)] };
        var p = Open(file);
        p.MoveHit("kick", 2.0, 3.0);
        Assert.Equal([0.2, 0.6], p.Refine.Corrections["kick"].Hits.OrderBy(h => h.Time).Select(h => h.Velocity));
        byte[] midi = File.ReadAllBytes(p.ExportMidi());
        var struck = Enumerable.Range(0, midi.Length - 2).Where(i => midi[i] == 0x99 && midi[i + 1] == 36 && midi[i + 2] > 0).Select(i => midi[i + 2]).ToList();
        Assert.Equal([127, 127], struck.Select(v => (int)v));
    }

    [Fact]
    public void Of_two_hits_close_together_the_one_meant_is_removed_or_moved()
    {
        // 30 ms apart, as an imported roll can be (hits placed by hand replace one within 35 ms).
        ProjectSession Roll()
        {
            var file = Empty();
            file.Corrections["kick"] = new LaneCorrections { Hits = [new(1.0, 0.5), new(1.03, 0.9)] };
            return Open(file);
        }
        var p = Roll();
        p.RejectHit("kick", 1.03);
        Assert.Equal(1.0, p.Hits.Single().Time, 3);
        p = Roll();
        p.MoveHit("kick", 1.03, 3.0);
        Assert.Equal([(1.0, 0.5), (3.0, 0.9)], p.Hits.Select(h => (h.Time, h.Velocity)));
    }

    [Fact]
    public void Hits_snap_to_the_grid_and_quantise_moves_them_onto_it()
    {
        var p = Open(Empty());
        p.AddHit("kick", 1.02);                                 // within the snap window of 1.0
        Assert.Equal(1.0, p.Hits.Single().OutputTime, 3);
        p.AddHit("kick", 3.3);                                  // between 16ths (3.25, 3.375)
        Assert.Equal(1, p.QuantiseHits("kick", 3, 4, 2));       // onto eighths: 3.25
        Assert.Contains(p.Hits, h => Math.Abs(h.OutputTime - 3.25) < 0.001);
    }
}
