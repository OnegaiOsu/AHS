using AHS.Core.Audio;
using AHS.Core.Beats;
using AHS.Core.Drums;
using AHS.Core.Pipeline;
using AHS.Core.Refinement;
using AHS.Core.Separation;
using AHS.Server;

namespace AHS.Tests.Server;

/// <summary>A clip is found by its id, so no two clips of a track have the same one: not after a clip is cut, and not in a project saved with doubles.</summary>
public sealed class MidiClipIdTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"ahs-clip-ids-{Guid.NewGuid():N}");
    public MidiClipIdTests() => Directory.CreateDirectory(_folder);
    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>32 seconds at 120 BPM: a bar is 2 seconds.</summary>
    private ProjectSession Open()
    {
        const int rate = 8000;
        var silence = new AudioBuffer(rate, [new float[rate * 32], new float[rate * 32]]);
        var grid = new BeatGrid([.. Enumerable.Range(0, 65).Select(i => i * 0.5)], 4, [new TempoSegment(0, 64, 0.5, true, 0)], 32);
        var result = new DrumPipelineResult
        {
            Mix = silence, Beats = null!, MemberDrumStems = new Dictionary<string, AudioBuffer>(), DrumStem = silence,
            Kit = new StemSet([new("kick", silence)]), Alignment = new GridAlignment(grid, 0, 0, "test"),
            TranscribedHits = [], Timings = [],
        };
        var refine = new RefineFile { InstrumentLanes = [new() { Id = "kick", Type = "kick" }], PlacedOnly = true, FormatVersion = ProjectFormat.Current, AudioHash = "test" };
        return ProjectSession.FromResult(Path.Combine(_folder, "song.wav"), _folder, result, refine, new StemCache(Path.Combine(_folder, "stems")));
    }

    /// <summary>A clip with a note every half second, each of its own pitch.</summary>
    private static MidiClip Clip(string id, double start, double length, int pitch = 40) =>
        new(id, start, length, [.. Enumerable.Range(0, (int)(length * 2)).Select(i => new MidiNote(i * 0.5, 0.25, pitch + i, 0.8))]);

    /// <summary>A bar long, with one note.</summary>
    private string OneBar() => MidiFiles.Write(Path.Combine(_folder, "bar.mid"), 1, ("Bar", [(1, null, [100])]));

    private static List<MidiClip> Clips(IEnumerable<MidiTrack> tracks) => Assert.Single(tracks).Clips!;
    private static void AllDifferent(List<MidiClip> clips) => Assert.Equal(clips.Count, clips.Select(c => c.Id).Distinct().Count());
    private static List<MidiNote> Outside(List<MidiNote> played, params double[] bars) => [.. played.Where(n => !bars.Any(b => n.Time >= b - 1e-6 && n.Time < b + 2 - 1e-6))];

    /// <summary>Brings a bar in at each time in turn, by either way in.</summary>
    private List<MidiTrack> BringIn(ProjectSession p, bool dialog, MidiTrack track, params double[] times)
    {
        string file = OneBar();
        MidiTracks.SaveAll(p, [track]);
        foreach (double at in times)
        {
            if (!dialog) { MidiTracks.Import(p, track.Id, file, at); continue; }
            MidiTracks.SaveAll(p, MidiImport.Import(p, MidiTracks.Load(p).Tracks, track.Id, file, at, new MidiImportOptions()).Tracks);
        }
        return MidiTracks.Load(p).Tracks;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_clip_cut_twice_leaves_parts_with_ids_of_their_own(bool dialog)
    {
        var p = Open();
        var track = new MidiTrack("m1", "x", [Clip("c1", 0, 16)]);
        var after = BringIn(p, dialog, track, 8, 2);
        var clips = Clips(after);
        Assert.Equal([0, 2, 4, 8, 10], clips.Select(c => Math.Round(c.Start, 6)));
        AllDifferent(clips);
        Assert.Equal(Outside(MidiTracks.Played(track), 2, 8), Outside(MidiTracks.Played(after[0]), 2, 8));
    }

    /// <summary>The selection and the clip view go by the id: a clip nobody touched has to keep it, and so does what is left of one that was cut.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Clips_keep_their_ids_when_another_is_cut(bool dialog)
    {
        var clips = Clips(BringIn(Open(), dialog, new MidiTrack("m1", "x", [Clip("c1", 0, 8), Clip("c1b", 8, 4), Clip("c3", 12, 4)]), 2, 12));
        AllDifferent(clips);
        Assert.Equal(0, clips.Single(c => c.Id == "c1").Start);
        Assert.Equal(8, clips.Single(c => c.Id == "c1b").Start);
        Assert.Equal(14, clips.Single(c => c.Id == "c3").Start, 6);         // its first bar is gone, the rest is still that clip
    }

    /// <summary>The first of several cuts another in two while the second is still to come: the new part must not take the second one's id.</summary>
    [Fact]
    public void Several_clips_placed_together_keep_their_ids_and_the_parts_they_leave_get_others()
    {
        MidiClip[] placed = [Clip("c1", 2, 1), Clip("c2", 5, 1)];
        var clips = MidiTracks.Place([Clip("c3", 0, 8, 60), Clip("c4", 8, 2, 90)], placed);
        AllDifferent(clips);
        Assert.Equal([0, 2, 3, 5, 6, 8], clips.Select(c => c.Start).Order());
        Assert.Equal([2, 5, 0, 8], new[] { "c1", "c2", "c3", "c4" }.Select(id => clips.Single(c => c.Id == id).Start));
        Assert.Equal(2, MidiTracks.WithNewIds(placed, clips).Select(c => c.Id).Except(clips.Select(c => c.Id)).Count());
    }

    [Fact]
    public void A_project_saved_with_doubles_opens_with_ids_of_their_own_and_every_note()
    {
        var p = Open();
        MidiClip[] saved = [Clip("c1", 0, 2, 10), Clip("c1b", 2, 2, 20), Clip("c1b", 4, 2, 30) with { Loop = 1, Name = "Lead" }, Clip("c2", 6, 2, 50), Clip("c1b", 8, 2, 60)];
        var other = new MidiTrack("m2", "y", [Clip("c1", 0, 2)]);
        MidiTracks.SaveAll(p, [new MidiTrack("m1", "x", [.. saved]), other]);

        var tracks = MidiTracks.Load(p).Tracks;
        var clips = tracks[0].Clips!;
        AllDifferent(clips);
        Assert.Equal("c1b", clips[1].Id);                                   // the first of them keeps it, and so does every other clip
        Assert.Equal(("c1", "c2"), (clips[0].Id, clips[3].Id));
        Assert.Equal("c1", Assert.Single(tracks[1].Clips!).Id);             // another track's clips are its own
        // Nothing else about them changed.
        Assert.Equal(saved.Length, clips.Count);
        foreach (var (was, now) in saved.Zip(clips))
        {
            Assert.Equal((was.Start, was.Length, was.Loop, was.Name), (now.Start, now.Length, now.Loop, now.Name));
            Assert.Equal(was.Notes, now.Notes);
        }
        // Whoever reads the file sees the same ids, each time, and they stay once it is saved.
        Assert.Equal(clips.Select(c => c.Id), MidiTracks.Read(p).Tracks[0].Clips!.Select(c => c.Id));
        Assert.Equal(clips.Select(c => c.Id), MidiTracks.Load(p).Tracks[0].Clips!.Select(c => c.Id));
        MidiTracks.SaveAll(p, tracks);
        Assert.Equal(clips.Select(c => c.Id), MidiTracks.Load(p).Tracks[0].Clips!.Select(c => c.Id));
    }

    /// <summary>A clip without an id would be left out by the next save, with its notes.</summary>
    [Fact]
    public void A_clip_saved_without_an_id_gets_one()
    {
        var p = Open();
        File.WriteAllText(MidiTracks.PathOf(p), """
            { "tracks": [ { "id": "m1", "name": "x", "clips": [
                { "start": 0, "length": 2, "notes": [ { "time": 0, "length": 0.5, "pitch": 60, "velocity": 0.8 } ] },
                { "id": "", "start": 2, "length": 2, "notes": [ { "time": 0, "length": 0.5, "pitch": 62, "velocity": 0.8 } ] },
                { "id": "c1", "start": 4, "length": 2, "notes": [ { "time": 0, "length": 0.5, "pitch": 64, "velocity": 0.8 } ] } ] } ] }
            """);
        var tracks = MidiTracks.Load(p).Tracks;
        AllDifferent(Clips(tracks));
        Assert.Equal("c1", Clips(tracks)[2].Id);
        MidiTracks.SaveAll(p, tracks);
        Assert.Equal([60, 62, 64], MidiTracks.Played(Assert.Single(MidiTracks.Load(p).Tracks)).Select(n => n.Pitch));
    }
}
