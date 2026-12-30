using HSAssist.Core.Beats;

namespace HSAssist.Tests.Beats;

public class TimingMapTests
{
    [Fact]
    public void Grid_follows_red_lines_and_the_audio_offset()
    {
        // 120 BPM from 1000 ms, 150 BPM from 5000 ms; osu! time is 20 ms later than the audio.
        var map = new TimingMap([new RedLine(1000, 500), new RedLine(5000, 400)], 20, TimingSources.Osu);
        var grid = map.ToBeatGrid(10);

        Assert.True(grid.Origin <= 0);
        Assert.Equal(4, grid.BeatsPerBar);
        Assert.Contains(grid.BeatTimes, t => Math.Abs(t - 0.980) < 1e-9);    // the first red line, in audio time
        Assert.Contains(grid.BeatTimes, t => Math.Abs(t - 4.980) < 1e-9);    // the second
        Assert.Contains(grid.BeatTimes, t => Math.Abs(t - 5.380) < 1e-9);    // one 400 ms beat later
        Assert.DoesNotContain(grid.BeatTimes, t => t > 4.5 && t < 4.98 && Math.Abs(t - 4.480) > 1e-9);
        // Every beat is in a steady segment, so snapping applies everywhere.
        Assert.All(Enumerable.Range(0, grid.BeatTimes.Count), b => Assert.True(grid.SegmentOf(b)?.Steady));
        Assert.Equal(1000, map.ToOsuMs(0.980), 6);
        Assert.Equal(0.980, map.ToAudioSeconds(1000), 9);
    }

    [Fact]
    public void Detected_grid_becomes_one_red_line_per_steady_tempo()
    {
        var times = Enumerable.Range(0, 40).Select(i => -0.2 + i * 0.5).ToList();
        var grid = new BeatGrid(times, 4, [new TempoSegment(0, 39, 0.5, true, 0)], 19);
        var map = TimingMap.FromBeatGrid(grid);
        Assert.Single(map.RedLines);
        Assert.Equal(120, map.RedLines[0].Bpm, 6);
        Assert.Equal(TimingSources.Detected, map.Source);
    }

    [Fact]
    public void Fit_suggests_the_offset_that_puts_the_grid_on_the_detected_beats()
    {
        // Detected beats every 500 ms from 0.1 s; the osu! timing has them at 125 ms in osu! time:
        // osu! time = audio time + 25 ms.
        var times = Enumerable.Range(0, 60).Select(i => -0.4 + i * 0.5).ToList();
        var detected = new BeatGrid(times, 4, [new TempoSegment(0, 59, 0.5, true, 0)], 25);
        var timing = new TimingMap([new RedLine(125, 500)], 0, TimingSources.Osu);

        var before = TimingScores.Fit(timing, detected, 25);
        Assert.Equal(25, before.MedianErrorMs, 1);
        Assert.Equal(25, before.SuggestedOffsetMs!.Value, 1);

        var after = TimingScores.Fit(timing with { AudioOffsetMs = 25 }, detected, 25);
        Assert.Equal(0, after.MedianErrorMs, 1);
        Assert.True(after.Within10Ms > 0.95);
    }

    [Fact]
    public void On_objects_counts_hits_within_the_tolerance()
    {
        // 205 is exactly 5 ms from 200 and counts; 412 is 12 ms off.
        Assert.Equal(0.75, TimingScores.OnObjects([100, 205, 300, 412], [100, 200, 300, 400], 5));
    }
}
