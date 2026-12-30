using HSAssist.Core.Beats;
using HSAssist.Server;
using NAudio.Midi;

namespace HSAssist.Tests.Server;

public sealed class MidiImportTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "hsassist-midi-" + Guid.NewGuid().ToString("N"));

    public MidiImportTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>A 120 BPM file (480 ticks a beat): a bass on channel 2 (named by its track), a piano on 3 (by its program), drums on 10.</summary>
    private string File3()
    {
        var events = new MidiEventCollection(1, 480);
        events.AddTrack();
        events[0].Add(new TempoEvent(500_000, 0));
        events[0].Add(new MetaEvent(MetaEventType.EndTrack, 0, 0));
        void Note(int track, int channel, long tick, int pitch)
        {
            var on = new NoteOnEvent(tick, channel, pitch, 100, 240);
            events[track].Add(on);
            events[track].Add(on.OffEvent);
        }
        events.AddTrack();
        events[1].Add(new TextEvent("Bass", MetaEventType.SequenceTrackName, 0));
        Note(1, 2, 0, 40); Note(1, 2, 960, 43);
        events[1].Add(new MetaEvent(MetaEventType.EndTrack, 0, 2000));
        events.AddTrack();
        events[2].Add(new PatchChangeEvent(0, 3, 0));
        Note(2, 3, 480, 60);
        Note(2, 10, 0, 36); Note(2, 10, 480, 38); Note(2, 10, 960, 42); Note(2, 10, 960, 81);
        events[2].Add(new MetaEvent(MetaEventType.EndTrack, 0, 2000));
        events.PrepareForExport();
        string path = Path.Combine(_folder, "song.mid");
        MidiFile.Export(path, events);
        return path;
    }

    [Fact]
    public void Channels_come_apart_with_names_and_drums_map_to_lane_types()
    {
        var file = MidiImport.Read(File3());
        Assert.Equal([2, 3, 10], file.Parts.Select(p => p.Channel));
        Assert.Equal("Bass", file.Parts[0].Name);
        Assert.Equal(PatchChangeEvent.GetPatchName(0), file.Parts[1].Name);           // no track name: the GM instrument
        Assert.True(file.Parts[2].Drums);
        Assert.Equal(["kick", "snare", "hat", null], file.Parts[2].Notes.Select(n => MidiImport.DrumType(n.Pitch)));
    }

    [Fact]
    public void Notes_follow_the_song_grid_by_beats_or_keep_the_file_tempo()
    {
        var file = MidiImport.Read(File3());
        // The song at 100 BPM (0.6 s a beat), from 0.25 s.
        var times = Enumerable.Range(0, 64).Select(i => 0.25 + i * 0.6).ToList();
        var grid = new BeatGrid(times, 4, [new TempoSegment(0, 63, 0.6, true, 0.25)], 40);
        double at = grid.TimeAt(4);                                   // bar 2
        var bass = file.Parts[0].Notes;
        var byBeats = MidiImport.Place(file, bass, grid, at, byBeats: true, firstTick: 0);
        Assert.Equal(0, byBeats[0].Time, 6);
        Assert.Equal(1.2, byBeats[1].Time, 6);                        // beat 2 of the file is 2 of the song's beats
        Assert.Equal(0.3, byBeats[0].Length, 6);                      // half a beat
        var bySeconds = MidiImport.Place(file, bass, grid, at, byBeats: false, firstTick: 0);
        Assert.Equal(1.0, bySeconds[1].Time, 6);                      // the file's 120 BPM: 1 s
        // The first note at the start point: the piano's (tick 480) lands at 0.
        var piano = MidiImport.Place(file, file.Parts[1].Notes, grid, at, byBeats: true, firstTick: 480);
        Assert.Equal(0, piano[0].Time, 6);
    }

    [Fact]
    public void A_file_with_55_tracks_keeps_them_apart()
    {
        var file = MidiImport.Read(MidiFiles.Tracks55(Path.Combine(_folder, "55.mid")));
        Assert.Equal(Enumerable.Range(1, 55).Select(i => $"Layer {i}"), file.Parts.Select(x => x.Name));
        Assert.All(file.Parts, x => Assert.Equal(2, x.Notes.Count));
        // The channels only count here, so the 10th, 26th, 42nd are no drums.
        Assert.Equal([10, 26, 42], file.Parts.Where(x => x.Channel == 10).Select(x => x.Track));
        Assert.DoesNotContain(file.Parts, x => x.Drums);
    }

    [Fact]
    public void An_old_file_with_a_single_track_comes_apart_by_channel()
    {
        var file = MidiImport.Read(MidiFiles.Write(Path.Combine(_folder, "old.mid"), 0, ("The song's name", [(1, 0, [60, 64]), (2, 33, [40]), (5, null, [70]), (10, null, [36, 38])])));
        Assert.Equal([(1, "Acoustic Grand", false), (2, "Electric Bass(finger)", false), (5, "Channel 5", false), (10, "Drums", true)],
            file.Parts.Select(x => (x.Channel, x.Name, x.Drums)), Alike);
        Assert.All(file.Parts, x => Assert.Equal(1, x.Track));
    }

    [Fact]
    public void A_general_midi_file_has_its_drums_on_channel_10_also_on_several_tracks()
    {
        var file = MidiImport.Read(MidiFiles.Write(Path.Combine(_folder, "gm.mid"), 1, (null, []), ("Lead", [(1, 80, [60])]), ("Kick", [(10, null, [36, 36])]), ("Hat", [(10, null, [42])]), (null, [(3, 48, [50])])));
        Assert.Equal([(2, "Lead", false), (3, "Kick", true), (4, "Hat", true), (5, "String Ensemble 1", false)], file.Parts.Select(x => (x.Track, x.Name, x.Drums)), Alike);
    }

    /// <summary>Instrument names as the library spells them, but for case.</summary>
    private static bool Alike((int Number, string Name, bool Drums) a, (int Number, string Name, bool Drums) b) =>
        (a.Number, a.Drums) == (b.Number, b.Drums) && string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
}
