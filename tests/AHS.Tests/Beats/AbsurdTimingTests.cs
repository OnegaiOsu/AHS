using AHS.Core.Audio;
using AHS.Core.Beats;
using AHS.Core.Drums;
using AHS.Core.Pipeline;
using AHS.Core.Refinement;
using AHS.Core.Separation;
using AHS.Osu;
using AHS.Server;

namespace AHS.Tests.Beats;

/// <summary>A map can say anything about its timing. Whatever it says, the grid is there within a moment, and every timing a song can have keeps its beats.</summary>
[Collection("Alone")]
public sealed class AbsurdTimingTests : IDisposable
{
    private const double Song = 200;
    private static readonly TimeSpan Moment = TimeSpan.FromSeconds(5);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ahs-absurd-" + Guid.NewGuid().ToString("N"));

    public AbsurdTimingTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Map(string timing)
    {
        string file = Path.Combine(_root, "a [Hard].osu");
        File.WriteAllText(file, $"osu file format v14\n\n[General]\nAudioFilename: audio.mp3\n\n[Metadata]\nVersion:Hard\n\n[TimingPoints]\n{timing}\n\n[HitObjects]\n256,192,1000,1,0,0:0:0:0:\n");
        return file;
    }

    // A thread of its own that does not keep the process: a loop without an end cannot hold up the run.
    private static async Task<T> Soon<T>(Func<T> work) => await Task.Factory.StartNew(work, TaskCreationOptions.LongRunning).WaitAsync(Moment);

    /// <summary>What every grid is: from a bar line at or before the song's start to past its end, in steady tempo.</summary>
    private static void Covers(BeatGrid grid, double song)
    {
        Assert.InRange(grid.Origin, -1e7, 0);
        Assert.True(grid.BeatTimes[^1] >= song, $"The last beat is at {grid.BeatTimes[^1]} s.");
        Assert.InRange(grid.BeatTimes.Count, 2, 1_000_000);
        Assert.InRange(grid.BeatsPerBar, 1, 1_000_000);
        Assert.Equal(1, grid.SteadyFraction);
    }

    private static void HasBeat(BeatGrid grid, double at) => Assert.Equal(at, grid.TimeAt(Math.Round(grid.BeatPosition(at))), 6);

    [Theory]
    [InlineData("-1E+12,500,4,2,0,60,1,0", 100.0)]                                      // long before the song
    [InlineData("-1E+29,500,4,2,0,60,1,0", null)]
    [InlineData("-1E+308,500,4,2,0,60,1,0", null)]
    [InlineData("-1E+12,500,4,2,0,60,1,0\n1003,400,4,2,0,60,1,0", 1.403)]
    [InlineData("-1E+29,500,4,2,0,60,1,0\n1003,400,4,2,0,60,1,0", 1.403)]
    [InlineData("-1E+29,500,4,2,0,60,1,0\n-1E+12,500,3,2,0,60,1,0\n1003,400,4,2,0,60,1,0", 1.403)]
    [InlineData("1E+12,500,4,2,0,60,1,0", 100.0)]                                       // long after it
    [InlineData("1E+29,500,4,2,0,60,1,0", null)]
    [InlineData("1003,400,4,2,0,60,1,0\n1E+12,500,4,2,0,60,1,0", 1.403)]                // a gap no song has
    [InlineData("1003,400,4,2,0,60,1,0\n1E+29,500,4,2,0,60,1,0", 1.403)]
    [InlineData("1003,400,2147483647,2,0,60,1,0", 1.403)]                               // a bar no song has
    [InlineData("1003,60000,2147483647,2,0,60,1,0", 1.003)]
    [InlineData("-1E+12,6,2147483647,2,0,60,1,0\n1003,400,4,2,0,60,1,0", 1.403)]
    public async Task The_grid_of_an_absurd_map_is_there_within_a_moment(string timing, double? beat)
    {
        string map = Map(timing);
        var grid = await Soon(() => OsuTimingSource.Lift(map).ToBeatGrid(Song));
        Covers(grid, Song);
        if (beat is { } at) HasBeat(grid, at);
    }

    [Theory]
    [InlineData(1E-298)]
    [InlineData(1E-9)]
    [InlineData(1E+300)]
    [InlineData(double.MaxValue)]
    public async Task So_is_that_of_a_project_with_such_a_beat_in_its_timing(double msPerBeat)
    {
        var timing = new TimingMap([new RedLine(1000, 500), new RedLine(50000, msPerBeat), new RedLine(51000, 500)], 0, TimingSources.Osu);
        var grid = await Soon(() => timing.ToBeatGrid(Song));
        Covers(grid, Song);
        HasBeat(grid, 10.5);
        HasBeat(grid, 60.5);
        await Soon(() => new TimingMap([new RedLine(1000, msPerBeat)], 0, TimingSources.Osu).ToBeatGrid(Song));
    }

    [Fact]
    public async Task Bars_go_on_counting_from_a_red_line_long_before_the_song()
    {
        // 2,000,000,000 beats lie between the red line and -1.5 s: whole bars of 4, so a bar begins there.
        var grid = await Soon(() => new TimingMap([new RedLine(-1E+12 - 1500, 500)], 0, TimingSources.Osu).ToBeatGrid(Song));
        Assert.Equal(-1.5, grid.Origin, 6);
        // The second red line comes one beat into a bar of 3: the bar goes on in its tempo.
        grid = await Soon(() => new TimingMap([new RedLine(-1.2E+12 - 2000, 400, 3), new RedLine(-1600, 400, 3)], 0, TimingSources.Osu).ToBeatGrid(Song));
        Assert.Equal(-0.8, grid.Origin, 6);
    }

    [Fact]
    public async Task A_song_from_an_absurd_map_opens_and_its_MIDI_is_written()
    {
        File.WriteAllText(Path.Combine(_root, "audio.mp3"), "not really a song");
        foreach (string timing in new[] { "-1E+12,500,4,2,0,60,1,0", "1E+29,500,4,2,0,60,1,0", "1003,400,2147483647,2,0,60,1,0", "1003,400,4,2,0,60,1,0\n1E+12,500,4,2,0,60,1,0", "-7200000,500,4,2,0,60,1,0", "500,20000,4,2,0,60,1,0" })
        {
            Map(timing);
            string folder = Path.Combine(_root, "project-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var p = await Soon(() => Open(folder));
            Assert.Equal(TimingSources.Osu, p.Timing!.Source);
            p.AddHit("kick", 1.003);
            string midi = await Soon(p.ExportMidi);
            Assert.True(new FileInfo(midi).Length > 0);
            // The song waits for its place in the MIDI file, a few bars at most.
            Assert.InRange(new FileInfo(Path.Combine(folder, "song_aligned_to_midi.wav")).Length, 1, 5_000_000);
        }
    }

    private ProjectSession Open(string folder)
    {
        const int rate = 1000;
        var silence = new AudioBuffer(rate, [new float[rate * 64], new float[rate * 64]]);
        var grid = new BeatGrid(Enumerable.Range(0, 129).Select(i => i * 0.5).ToList(), 4, [new TempoSegment(0, 128, 0.5, true, 0)], 64);
        var result = new DrumPipelineResult
        {
            Mix = silence, Beats = null!, MemberDrumStems = new Dictionary<string, AudioBuffer>(), DrumStem = silence,
            Kit = new StemSet([new("kick", silence)]), Alignment = new GridAlignment(grid, 0, 0, "test"),
            TranscribedHits = [], Timings = [],
        };
        var refine = new RefineFile
        {
            InstrumentLanes = [new() { Id = "kick", Type = "kick" }], PlacedOnly = true, FormatVersion = ProjectFormat.Current,
            AudioHash = "test", SourcePath = Path.Combine(_root, "audio.mp3"),
        };
        return ProjectSession.FromResult(Path.Combine(_root, "audio.mp3"), folder, result, refine, new StemCache(Path.Combine(_root, "stems")));
    }

    [Fact]
    public void Ordinary_and_odd_timing_keeps_exactly_its_beats()
    {
        var random = new Random(24);
        double Pick(params double[] of) => of[random.Next(of.Length)];
        for (int i = 0; i < 3000; i++)
        {
            double song = Pick(5, 90, 200, 611.3);
            // Mostly songs; also a line minutes away, effects of 6 ms, a pause of a minute per beat, long bars, two lines at one place.
            var lines = new List<RedLine> { new(Pick(-700000, -20000, -512.5, 0, 0, 731, 1000, 90000, 700000) + random.NextDouble() * 1000, Beat(), Meter()) };
            for (int n = random.Next(6); n > 0; n--)
                lines.Add(new(lines[^1].OffsetMs + Pick(0, 1e-4, 1, 33, 4000, 30000) * (1 + random.NextDouble()), Beat(), Meter()));
            var timing = new TimingMap(lines, Pick(0, 0, 12.5, -31), TimingSources.Osu);
            var (times, meter, segments) = Before(timing, song);
            var grid = timing.ToBeatGrid(song);
            Assert.Equal(meter, grid.BeatsPerBar);
            Assert.True(times.SequenceEqual(grid.BeatTimes), $"Other beats for {string.Join(", ", lines)}");
            Assert.True(segments.SequenceEqual(grid.Segments), $"Other segments for {string.Join(", ", lines)}");
        }
        double Beat() => random.Next(10) switch { 0 => 60000, 1 => 60000.0 / 3.5, 2 => 6 + random.NextDouble() * 20, _ => 60000 / (60 + random.NextDouble() * 240) };
        int Meter() => random.Next(8) switch { 0 => 3, 1 => 7, 2 => random.Next(1, 400), _ => 4 };
    }

    /// <summary>The beats as 0.2.3 makes them.</summary>
    private static (List<double> Times, int Meter, List<TempoSegment> Segments) Before(TimingMap map, double durationSeconds)
    {
        var lines = map.RedLines.OrderBy(l => l.OffsetMs).ToList();
        var times = new List<double>();
        var segments = new List<TempoSegment>();
        var first = lines[0];
        int meter = Math.Max(1, first.Meter);
        double firstStart = map.ToAudioSeconds(first.OffsetMs);
        double beat = first.MsPerBeat / 1000;
        int barsBefore = Math.Max(0, (int)Math.Ceiling(firstStart / (beat * meter) + 1e-9));
        double origin = firstStart - barsBefore * meter * beat;
        for (int i = 0; i < lines.Count; i++)
        {
            double start = i == 0 ? origin : map.ToAudioSeconds(lines[i].OffsetMs);
            double length = lines[i].MsPerBeat / 1000;
            double end = i + 1 < lines.Count ? map.ToAudioSeconds(lines[i + 1].OffsetMs) - 1e-6 : durationSeconds + 4 * length * meter;
            int firstBeat = times.Count;
            for (int n = 0; ; n++)
            {
                double t = start + n * length;
                if (n > 0 && t > end) break;
                if (times.Count > 0 && t <= times[^1] + 1e-9) continue;
                times.Add(t);
            }
            if (times.Count > firstBeat)
                segments.Add(new TempoSegment(firstBeat, times.Count - 1, length, Steady: true, MaxResidualMs: 0));
        }
        if (times.Count < 2) times.Add(times[0] + first.MsPerBeat / 1000);
        return (times, meter, segments);
    }
}
