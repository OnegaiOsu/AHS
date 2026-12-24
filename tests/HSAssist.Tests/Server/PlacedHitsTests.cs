using HSAssist.Core.Audio;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Refinement;
using HSAssist.Core.Separation;
using HSAssist.Server;
using HSAssist.Server.Playback;

namespace HSAssist.Tests.Server;

/// <summary>A hit stays where it was put; a project from before keeps every hit where it played.</summary>
[Collection("The folder of playback's files")]
public sealed class PlacedHitsTests : IDisposable
{
    /// <summary>180 BPM: a 1/12 step off a sixteenth is 28 ms, which was once pulled onto it.</summary>
    private const double Beat = 1 / 3.0;
    private const int Rate = 8000;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"hs-placed-{Guid.NewGuid():N}");
    private readonly BeatGrid _grid = new(Enumerable.Range(0, 97).Select(i => i * Beat).ToList(), 4, [new TempoSegment(0, 96, Beat, true, 0)], 32);

    public PlacedHitsTests()
    {
        Directory.CreateDirectory(_folder);
        LiveAudioCache.Folder = Path.Combine(_folder, "live-cache");
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private ProjectSession Open(RefineFile? refine = null)
    {
        var silence = new AudioBuffer(Rate, [new float[Rate * 32], new float[Rate * 32]]);
        var result = new DrumPipelineResult
        {
            Mix = silence, Beats = null!, MemberDrumStems = new Dictionary<string, AudioBuffer>(), DrumStem = silence,
            Kit = new StemSet([new("kick", silence)]), Alignment = new GridAlignment(_grid, 0, 0, "test"),
            SuggestedSections = new(() => new SongSections([new Section(1, 24, "Song")])), TranscribedHits = [], Timings = [],
        };
        return ProjectSession.FromResult(Path.Combine(_folder, "song.wav"), _folder, result, refine ?? RefineFile.Load(Path.Combine(_folder, RefineFile.DefaultName)), new StemCache(Path.Combine(_folder, "stems")));
    }

    private RefineFile Project(int version = ProjectFormat.Current)
    {
        string sample = Path.Combine(_folder, "hit.wav");
        AudioFile.WriteWav(sample, new AudioBuffer(Rate, [[.. Enumerable.Range(0, 800).Select(i => (float)Math.Exp(-i / 100.0))]]));
        var refine = new RefineFile
        {
            InstrumentLanes = [new() { Id = "kick", Type = "kick" }, new() { Id = "hat", Type = "hat" }], PlacedOnly = true, FormatVersion = version, AudioHash = "test",
        };
        foreach (string lane in new[] { "kick", "hat" }) refine.LaneSamples[lane] = [sample];
        return refine;
    }

    private static List<double> Of(ProjectSession p, string lane) => [.. p.Hits.Where(h => h.Instrument == lane).Select(h => h.OutputTime)];

    /// <summary>What plays, what is exported and what a MIDI file holds are the times the lanes show.</summary>
    private static void SameEverywhere(ProjectSession p)
    {
        var shown = p.Hits.Select(h => h.OutputTime).Order().ToList();
        Assert.Equal(p.Hits.Select(h => h.Time).Order(), shown);
        var live = new ArrangementBuilder(p, new MixState("pattern", null, false, 1, 0, 1, [], [], [], null), Rate, ChainEndpoints.Read(p), AutomationEndpoints.Read(p)).Build();
        Assert.Equal(shown, live.Hits.Select(h => h.Time).Order());
        var exported = p.Instruments.SelectMany(l => OsuEndpoints.DrumSounds(p, new SoundNamer(p, null, []), l, p.Hits.Where(h => h.Instrument == l), render: false, null, [])).Select(s => s.Time).Order();
        Assert.Equal(shown, exported);
        MidiTracks.SaveAll(p, [new("t", "Back")]);
        MidiTracks.Import(p, "t", p.ExportMidi(), 0);
        var midi = MidiTracks.Read(p).Tracks[0].Clips!.SelectMany(c => c.Notes.Select(n => c.Start + n.Time)).Order().ToList();
        var notes = p.Hits.Select(h => (h.Instrument, h.OutputTime)).Distinct().Select(h => h.OutputTime).Order().ToList();      // two at one time are one note
        Assert.Equal(notes.Count, midi.Count);
        double shift = midi[0] - notes[0];
        for (int i = 0; i < notes.Count; i++) Assert.Equal(notes[i], midi[i] - shift, 0.0015);
        MidiTracks.SaveAll(p, []);
    }

    [Theory]
    [InlineData(1), InlineData(2), InlineData(3), InlineData(4), InlineData(6), InlineData(8), InlineData(12), InlineData(16), InlineData(24)]
    public void A_bar_drawn_on_any_grid_stays_on_it(int steps)
    {
        var p = Open(Project());
        var times = Enumerable.Range(0, 4 * steps).Select(i => _grid.TimeAt(8 + (double)i / steps)).ToList();
        p.AddHits("hat", times);                                            // a drag in Draw mode
        p.AddHit("kick", _grid.TimeAt(8.25));
        p.AddHit("kick", _grid.TimeAt(9.75));                               // sixteenths beside it, in the same bar
        Assert.Equal(times, Of(p, "hat"));
        Assert.Equal([_grid.TimeAt(8.25), _grid.TimeAt(9.75)], Of(p, "kick"));
        SameEverywhere(p);
        Assert.Equal(0, p.QuantiseHits("hat", 0, 32, steps));               // on their lines already
        Assert.Equal(times, Of(Open(), "hat"));                             // and saved there
    }

    [Fact]
    public void A_take_without_quantise_stays_as_tapped_until_it_is_quantised()
    {
        var p = Open(Project());
        List<double> taps = [_grid.TimeAt(4) + 0.013, _grid.TimeAt(4.5) - 0.021, _grid.TimeAt(5) + 0.034];
        p.AddTake(new Dictionary<string, List<double>> { ["kick"] = taps });
        Assert.Equal(taps, Of(p, "kick"));
        SameEverywhere(p);
        p.AddTake(new Dictionary<string, List<double>> { ["kick"] = [taps[0] + 0.02] });      // the loop came round: the same hit again
        Assert.Equal(3, p.Hits.Count);
        Assert.Equal(3, p.QuantiseHits("kick", 0, 32, 4));
        Assert.Equal([_grid.TimeAt(4), _grid.TimeAt(4.5), _grid.TimeAt(5)], Of(p, "kick"));
    }

    [Fact]
    public void Drawn_dragged_pasted_and_imported_hits_stay_put_and_an_edit_elsewhere_moves_nothing()
    {
        var p = Open(Project());
        p.AddHit("kick", 1.011);                                            // Snap off
        p.AddHit("kick", 2);
        p.MoveHit("kick", 2, 2.017);
        p.PasteHits(new Dictionary<string, List<double>> { ["hat"] = [3.009, 3.024] }, 3, 3.1);
        p.AddTake(new Dictionary<string, List<double>> { ["hat"] = [5, 5.02, 5.04] }, "Import 3 drum hits");      // a roll in a MIDI file
        Assert.Equal([1.011, 2.017], Of(p, "kick"));
        Assert.Equal([3.009, 3.024, 5, 5.02, 5.04], Of(p, "hat"));
        var before = p.Hits.Select(h => (h.Instrument, h.OutputTime)).ToList();
        // Triplets into the bar of the kick at 1.011, which once changed the grid of the whole bar; and hits far away.
        var triplets = Enumerable.Range(0, 12).Select(i => _grid.TimeAt(i / 3.0)).ToList();
        p.AddHits("hat", triplets);
        p.AddHit("kick", 20.005);
        p.DeleteHits([("kick", 20.005)]);
        p.DeleteHits(["hat"], -0.001, _grid.TimeAt(4) - 0.001);
        Assert.Equal(before, p.Hits.Select(h => (h.Instrument, h.OutputTime)));
        SameEverywhere(p);
    }

    /// <summary>Every kind of bar as an older project kept it.</summary>
    private RefineFile Old()
    {
        var refine = Project(version: 1);
        double At(double beat) => _grid.TimeAt(beat);
        refine.Corrections["hat"] = new()
        {
            Hits = [.. Enumerable.Range(0, 16).Select(i => new PlacedHit(At(i / 4.0), 0.4)),                // sixteenths
                    .. Enumerable.Range(0, 12).Select(i => new PlacedHit(At(4 + i / 3.0))),                 // triplets
                    new(At(8) + 0.012), new(At(9.25) - 0.02),                                               // tapped
                    new(At(12 + 1 / 6.0)), new(At(13 + 5 / 12.0)), new(At(14 + 1 / 16.0)),                  // drawn finer, pulled away
                    new(At(16) - 0.018), new(At(16) + 0.018)],                                              // two that played as one
        };
        refine.Corrections["kick"] = new() { Hits = [new(At(12), 0.9), new(At(12.25)), new(At(15.5))] };
        return refine;
    }

    [Fact]
    public void A_project_from_before_plays_where_it_played()
    {
        var old = Old();
        // What the version before played: every lane's hits, pulled together.
        var played = GridQuantizer.Snap([.. old.Corrections.SelectMany(l => l.Value.Hits.Select(h => new DrumHit(default, h.Time, h.Velocity, 1) { Instrument = l.Key })).OrderBy(h => h.Time)], _grid)
            .Select(h => (h.Instrument, h.OutputTime, h.Velocity)).Order().ToList();
        var p = Open(old);
        Assert.Equal(played, p.Hits.Select(h => (h.Instrument, h.OutputTime, h.Velocity)).Order());
        SameEverywhere(p);
        Assert.Equal((7, 3, 1), (p.Carried!.Pulled, p.Carried.Fine, p.Carried.Joined));
        Assert.Equal(28, p.Carried.LargestFineMs, 0.3);
        Assert.Contains("3 hits were drawn on a finer grid line", p.Carried.Note);

        // Once only: opened again nothing is carried, and an edit moves nothing else.
        var again = Open();
        Assert.Equal(ProjectFormat.Current, again.Refine.FormatVersion);
        Assert.Null(again.Carried);
        again.AddHit("kick", 25.01);
        again.RejectHit("kick", 25.01);
        Assert.Equal(played, again.Hits.Select(h => (h.Instrument, h.OutputTime, h.Velocity)).Order());
    }

    [Fact]
    public void An_older_backup_put_back_plays_as_it_did_too()
    {
        var old = Old();
        string file = Path.Combine(_folder, RefineFile.DefaultName), saved = old.ToJson();
        var p = Open(old);
        var played = p.Hits.Select(h => (h.Instrument, h.OutputTime)).ToList();
        p.DeleteHits(["hat"], 0, 32);
        File.WriteAllText(file, saved);
        p.ReloadFromDisk();
        Assert.Equal(played, p.Hits.Select(h => (h.Instrument, h.OutputTime)));
        Assert.Equal(ProjectFormat.Current, RefineFile.Load(file).FormatVersion);
    }

    [Fact]
    public void A_project_with_nothing_pulled_says_nothing()
    {
        var refine = Project(version: 1);
        refine.Corrections["kick"] = new() { Hits = [new(_grid.TimeAt(4)), new(_grid.TimeAt(4.5) + 0.01)] };
        var p = Open(refine);
        Assert.Equal((2, 1, 0), (p.Carried!.Hits, p.Carried.Pulled, p.Carried.Fine));
        Assert.Null(p.Carried.Note);
    }
}
