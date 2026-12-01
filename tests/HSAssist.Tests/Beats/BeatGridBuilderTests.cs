using HSAssist.Core.Beats;

namespace HSAssist.Tests.Beats;

public class BeatGridBuilderTests
{
    private const double Period = 60.0 / 128;   // 128 BPM

    private static double[] Steady(double start, int count, double period = Period, double jitter = 0, int seed = 1)
    {
        var random = new Random(seed);
        return Enumerable.Range(0, count).Select(k => start + k * period + (random.NextDouble() * 2 - 1) * jitter).ToArray();
    }

    private static double[] Downbeats(double[] beats, int every = 4) => beats.Where((_, i) => i % every == 0).ToArray();

    [Fact]
    public void Jittered_constant_tempo_becomes_one_exact_line()
    {
        var beats = Steady(0.3, 200, jitter: 0.008);
        var grid = BeatGridBuilder.Build(new DetectedBeats(beats, Downbeats(beats)), 100);

        var steady = Assert.Single(grid.Segments, s => s.Steady);
        Assert.Equal(128, steady.Bpm, 0.05);
        // The fitted grid is far closer to the true beats than the ±8 ms detections.
        var truth = Steady(0.3, 200);
        double worst = truth.Max(t => grid.BeatTimes.Min(g => Math.Abs(g - t)));
        Assert.True(worst < 0.004, $"worst grid error {worst * 1000:F1} ms");
    }

    [Fact]
    public void Missed_beats_are_filled_in()
    {
        var beats = Steady(0.3, 64).Where((_, i) => i is not (10 or 11 or 30)).ToArray();
        var grid = BeatGridBuilder.Build(new DetectedBeats(beats, []), 40);

        var truth = Steady(0.3, 64);
        Assert.All(truth, t => Assert.True(grid.BeatTimes.Min(g => Math.Abs(g - t)) < 0.001));
    }

    [Fact]
    public void Double_tempo_stretch_is_brought_back_to_the_main_tempo()
    {
        // 64 beats at 128 BPM, then 32 beats detected at 256 BPM (eighth notes), then 64 at 128 BPM again.
        var first = Steady(0.5, 64);
        var doubled = Steady(first[^1] + Period, 32, Period / 2);
        var last = Steady(doubled[^1] + Period / 2, 64);
        var beats = first.Concat(doubled).Concat(last).ToArray();
        var grid = BeatGridBuilder.Build(new DetectedBeats(beats, Downbeats(first)), last[^1] + 1);

        Assert.All(grid.Segments.Where(s => s.Steady), s => Assert.Equal(128, s.Bpm, 0.5));
        var truth = Steady(0.5, 64 + 16 + 64);
        Assert.All(truth, t => Assert.True(grid.BeatTimes.Min(g => Math.Abs(g - t)) < 0.002));
    }

    [Fact]
    public void Off_beat_breakdown_between_matching_sections_is_bridged()
    {
        // The detector drifts onto the off-beat for 24 beats in the middle of a constant-tempo song.
        var truth = Steady(0.5, 160);
        var beats = truth.Select((t, i) => i is >= 60 and < 84 ? t + Period / 2 : t).ToArray();
        var grid = BeatGridBuilder.Build(new DetectedBeats(beats, Downbeats(truth)), truth[^1] + 1);

        Assert.Single(grid.Segments, s => s.Steady);
        Assert.All(truth, t => Assert.True(grid.BeatTimes.Min(g => Math.Abs(g - t)) < 0.001));
    }

    [Fact]
    public void Bar_lines_follow_the_downbeats_and_start_at_or_before_zero()
    {
        var beats = Steady(0.3, 100);
        var downbeats = beats.Where((_, i) => i % 4 == 1).ToArray();    // bar starts on the 2nd detected beat
        var grid = BeatGridBuilder.Build(new DetectedBeats(beats, downbeats), 50);

        Assert.Equal(4, grid.BeatsPerBar);
        Assert.True(grid.Origin <= 0);
        var barLines = grid.BeatTimes.Where((_, i) => i % 4 == 0).ToList();
        Assert.All(downbeats, d => Assert.True(barLines.Min(b => Math.Abs(b - d)) < 0.001));
    }
}
