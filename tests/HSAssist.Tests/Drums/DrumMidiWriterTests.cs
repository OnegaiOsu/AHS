using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Midi;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;

namespace HSAssist.Tests.Drums;

public class DrumMidiWriterTests
{
    [Fact]
    public void Notes_land_on_their_beats_through_a_tempo_change()
    {
        // Four beats at 120 BPM, then four at 100 BPM; beat 0 is at -0.25 s (the audio starts mid-beat).
        var times = new List<double> { -0.25, 0.25, 0.75, 1.25, 1.75, 2.35, 2.95, 3.55 };
        var grid = new BeatGrid(times, 4, [new TempoSegment(0, 7, 0.5, true, 0)], 3.6);
        var hits = new[] { new DrumHit(DrumLane.Kick, 0.25, 1, 1), new DrumHit(DrumLane.Snare, 2.35, 0.5, 1) };
        string path = Path.Combine(Path.GetTempPath(), $"hsassist-test-{Guid.NewGuid():N}.mid");
        try
        {
            DrumMidiWriter.Write(path, hits, grid);
            var file = MidiFile.Read(path);
            var notes = file.GetNotes().OrderBy(n => n.Time).ToList();

            Assert.Equal(960, notes[0].Time);          // beat 1
            Assert.Equal(36, (int)notes[0].NoteNumber);
            Assert.Equal(5 * 960, notes[1].Time);      // beat 5
            Assert.Equal(38, (int)notes[1].NoteNumber);
            Assert.Equal(64, (int)notes[1].Velocity);

            var tempoMap = file.GetTempoMap();
            double seconds = notes[1].TimeAs<MetricTimeSpan>(tempoMap).TotalMicroseconds / 1e6;
            Assert.Equal(2.35 - grid.Origin, seconds, 3);
            Assert.Equal(0.25, DrumMidiWriter.AudioOffsetSeconds(grid));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
