using AHS.Core.Beats;
using AHS.Core.Drums;
using AHS.Core.Midi;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;

namespace AHS.Tests.Drums;

public class DrumMidiWriterTests
{
    [Fact]
    public void Notes_land_on_their_beats_through_a_tempo_change()
    {
        // Four beats at 120 BPM, then four at 100 BPM; beat 0 is at -0.25 s (the audio starts mid-beat).
        var times = new List<double> { -0.25, 0.25, 0.75, 1.25, 1.75, 2.35, 2.95, 3.55 };
        var grid = new BeatGrid(times, 4, [new TempoSegment(0, 7, 0.5, true, 0)], 3.6);
        var hits = new[] { new DrumHit(DrumLane.Kick, 0.25, 1, 1), new DrumHit(DrumLane.Snare, 2.35, 0.5, 1) };
        string path = Path.Combine(Path.GetTempPath(), $"ahs-test-{Guid.NewGuid():N}.mid");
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

    /// <summary>Writes hits at these times and reads the file: where each note is in the song, the bar lines in it, and its time signatures.</summary>
    private static (List<double> Notes, List<double> Bars, List<string> Signatures, byte[] Bytes) Written(BeatGrid grid, params double[] at)
    {
        string path = Path.Combine(Path.GetTempPath(), $"ahs-test-{Guid.NewGuid():N}.mid");
        try
        {
            DrumMidiWriter.Write(path, [.. at.Select(t => new DrumHit(DrumLane.Kick, t, 1, 1))], grid);
            var file = MidiFile.Read(path);
            var tempo = file.GetTempoMap();
            double audio = DrumMidiWriter.AudioOffsetSeconds(grid);
            double Seconds(long ticks) => TimeConverter.ConvertTo<MetricTimeSpan>(ticks, tempo).TotalMicroseconds / 1e6 - audio;
            var bars = new List<double>();
            for (int bar = 0; bar < 40 && (bar == 0 || bars[^1] < grid.BeatTimes[^1] - 0.01); bar++)
                bars.Add(Seconds(TimeConverter.ConvertFrom(new BarBeatTicksTimeSpan(bar), tempo)));
            return ([.. file.GetNotes().OrderBy(n => n.Time).Select(n => Seconds(n.Time))], bars,
                [.. file.GetTrackChunks().First().Events.OfType<TimeSignatureEvent>().Select(s => $"{s.Numerator}/{s.Denominator}")], File.ReadAllBytes(path));
        }
        finally { File.Delete(path); }
    }

    private static BeatGrid Steady(double secondsPerBeat, int beats, int meter = 4, double from = 0) =>
        new([.. Enumerable.Range(0, beats).Select(i => from + i * secondsPerBeat)], meter, [new TempoSegment(0, beats - 1, secondsPerBeat, true, 0)], from + (beats - 1) * secondsPerBeat);

    private static void AreAt(IEnumerable<double> expected, IEnumerable<double> actual)
    {
        Assert.Equal(expected.Count(), actual.Count());
        Assert.All(expected.Zip(actual), x => Assert.Equal(x.First, x.Second, 0.002));
    }

    [Theory]
    [InlineData(16.777215, "4/4")]         // the slowest quarter note a MIDI file can have: 3.58 BPM
    [InlineData(16.777216, "4/2")]
    [InlineData(20, "4/2")]                // 3 BPM
    [InlineData(33.5, "4/2")]
    [InlineData(40, "4/1")]
    [InlineData(60, "4/1")]                // 1 BPM, the slowest a map can say
    [InlineData(100, "8/1")]
    public void A_slow_song_keeps_its_notes_and_bars(double secondsPerBeat, string signature)
    {
        var grid = Steady(secondsPerBeat, 13);
        double[] at = [0, secondsPerBeat * 0.25, secondsPerBeat * 1.5, secondsPerBeat * 7, secondsPerBeat * 11.75];
        var written = Written(grid, at);
        AreAt(at, written.Notes);
        Assert.Equal([signature], written.Signatures);
        AreAt([0, 4 * secondsPerBeat, 8 * secondsPerBeat, 12 * secondsPerBeat], written.Bars);
    }

    /// <summary>Less than half a microsecond apart: the shortest beat a MIDI file can have is one.</summary>
    [Theory]
    [InlineData(0.0003)]
    [InlineData(0.00001)]
    public void Two_red_lines_almost_on_top_of_each_other_are_written(double apartMs)
    {
        var grid = new TimingMap([new RedLine(0, 500), new RedLine(2000, 500), new RedLine(2000 + apartMs, 400)], 0, TimingSources.Osu).ToBeatGrid(8);
        Assert.Contains(grid.BeatTimes.Zip(grid.BeatTimes.Skip(1)), b => b.Second - b.First < 0.5e-6);
        double[] at = [0.5, 2.4, 6];
        AreAt(at, Written(grid, at).Notes);
    }

    [Fact]
    public void One_slow_beat_in_a_song_leaves_the_other_bars_as_they_are()
    {
        // 120 BPM; the second beat of the second bar takes 30 s.
        var times = new List<double> { 0 };
        for (int beat = 0; beat < 16; beat++) times.Add(times[^1] + (beat == 5 ? 30 : 0.5));
        var grid = new BeatGrid(times, 4, [new TempoSegment(0, 16, 0.5, true, 0)], times[^1]);
        double[] at = [0.5, times[5], times[5] + 15, times[6], times[8], times[13]];
        var written = Written(grid, at);
        AreAt(at, written.Notes);
        Assert.Equal(["4/4", "5/4", "4/4"], written.Signatures);
        AreAt([times[0], times[4], times[8], times[12], times[16]], written.Bars);
    }

    [Theory]
    [InlineData(255, "255/4")]
    [InlineData(256, "128/4")]             // a time signature ends at 255: the bar is written as two
    [InlineData(300, "150/4")]
    [InlineData(257, "1/4")]
    [InlineData(int.MaxValue, "1/4")]
    public void A_bar_longer_than_a_time_signature_is_written_as_equal_parts(int meter, string signature)
    {
        var written = Written(Steady(0.25, 700, meter), 1, 75);
        Assert.Equal([signature], written.Signatures);
        AreAt([1, 75], written.Notes);
    }

    [Fact]
    public void Hours_of_beats_before_the_song_are_left_out()
    {
        var grid = Steady(0.5, 20000, 4, from: -7201);
        Assert.InRange(DrumMidiWriter.AudioOffsetSeconds(grid), 0, 2);
        AreAt([0.5, 100], Written(grid, 0.5, 100).Notes);
        Assert.Equal(30, DrumMidiWriter.AudioOffsetSeconds(Steady(0.5, 200, 4, from: -30)));      // a few bars stay
    }

    [Fact]
    public void The_file_of_an_ordinary_song_is_the_same_as_ever()
    {
        var grid = new TimingMap([new RedLine(731, 60000 / 174.5, 3), new RedLine(9000, 400), new RedLine(20020, 60000 / 95.2)], 12, TimingSources.Osu).ToBeatGrid(30);
        var bytes = Written(grid, [.. Enumerable.Range(0, 100).Select(i => 0.3 + i * 0.291)]).Bytes;
        // The first 160 bits of what 0.2.3 writes.
        Assert.StartsWith("09082C4311919703051EA2D6094FA55E68E40746", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)));
    }
}
