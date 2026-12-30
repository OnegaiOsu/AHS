using HSAssist.Server;
using NAudio.Midi;

namespace HSAssist.Tests.Server;

public sealed class MidiTracksTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "hsassist-midi-" + Guid.NewGuid().ToString("N"));

    public MidiTracksTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void A_track_written_as_mid_reads_back_the_same_notes()
    {
        var track = new MidiTrack("m1", "Lead", [new("c1", 0, 4, [new(0.5, 0.25, 60, 0.8), new(1.0, 1.5, 67, 0.5), new(1.0, 0.125, 72, 1)])]);
        string file = Path.Combine(_folder, "lead.mid");
        MidiTracks.Write(file, track);
        var back = MidiTracks.Read(file).OrderBy(n => n.Time).ThenBy(n => n.Pitch).ToList();
        Assert.Equal(3, back.Count);
        foreach (var (a, b) in MidiTracks.Played(track).Zip(back))
        {
            Assert.Equal(a.Pitch, b.Pitch);
            Assert.Equal(a.Time, b.Time, 3);
            Assert.Equal(a.Length, b.Length, 3);
            Assert.Equal(a.Velocity, b.Velocity, 2);
        }
    }

    [Fact]
    public void Reading_follows_the_files_tempo_changes()
    {
        // 96 ticks per beat: 120 BPM for the first beat, then 60 BPM; a note on beat 2 (tick 192) is at 0.5 + 1.0 s.
        var events = new MidiEventCollection(1, 96);
        events.AddTrack();
        events[0].Add(new TempoEvent(500_000, 0));
        events[0].Add(new TempoEvent(1_000_000, 96));
        events[0].Add(new NoteOnEvent(192, 1, 64, 100, 96));
        events[0].Add(new NoteEvent(288, 1, MidiCommandCode.NoteOff, 64, 0));
        events[0].Add(new MetaEvent(MetaEventType.EndTrack, 0, 288));
        events.PrepareForExport();
        string file = Path.Combine(_folder, "tempo.mid");
        MidiFile.Export(file, events);
        var note = Assert.Single(MidiTracks.Read(file));
        Assert.Equal(1.5, note.Time, 3);
        Assert.Equal(1.0, note.Length, 3);
        Assert.Equal(64, note.Pitch);
    }

    [Fact]
    public void Clean_keeps_notes_in_range()
    {
        // A time before 0 stays: a clip whose start was trimmed hides it, and brings it back when lengthened.
        var clean = MidiTracks.Clean(new List<MidiNote> { new(2, 0.5, 200, 3), new(-1, 0, -5, 0), new(double.NaN, 1, 60, 0.5) });
        Assert.Equal(2, clean.Count);
        Assert.Equal(new MidiNote(2, 0.5, 127, 1), clean[0]);
        Assert.Equal(new MidiNote(-1, 0.01, 0, 0.01), clean[1]);
    }
}
