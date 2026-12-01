using HSAssist.Core.Beats;
using HSAssist.Core.Drums;

namespace HSAssist.Tests.Drums;

public class GridQuantizerTests
{
    private const double Period = 0.5;   // 120 BPM

    private static BeatGrid SteadyGrid(int beats = 64) => new(
        Enumerable.Range(0, beats).Select(i => i * Period).ToList(), 4,
        [new TempoSegment(0, beats - 1, Period, Steady: true, 0)], beats * Period);

    [Fact]
    public void Hits_near_sixteenths_snap_and_keep_their_heard_time()
    {
        var hits = new[] { new DrumHit(DrumLane.Kick, 2.012, 1, 1), new DrumHit(DrumLane.ClosedHat, 2.118, 1, 1) };
        var snapped = GridQuantizer.Snap(hits, SteadyGrid());

        Assert.Equal(2.0, snapped[0].SnappedTime!.Value, 6);
        Assert.Equal(2.125, snapped[1].SnappedTime!.Value, 6);
        Assert.Equal(2.012, snapped[0].Time);
    }

    [Fact]
    public void A_bar_of_triplets_snaps_to_triplets()
    {
        // Eighth-note triplets through bar 2 (beats 4..7).
        var hits = Enumerable.Range(0, 12).Select(i => new DrumHit(DrumLane.ClosedHat, 2.0 + i * Period / 3 + 0.004, 1, 1)).ToList();
        var snapped = GridQuantizer.Snap(hits, SteadyGrid());

        for (int i = 0; i < 12; i++)
            Assert.Equal(2.0 + i * Period / 3, snapped[i].SnappedTime!.Value, 6);
    }

    [Fact]
    public void Far_off_grid_hits_are_left_and_flagged()
    {
        var hit = new DrumHit(DrumLane.Snare, 2.0 + Period / 8, 1, 1);   // a 32nd: halfway between sixteenths
        var snapped = Assert.Single(GridQuantizer.Snap([hit], SteadyGrid()));

        Assert.Null(snapped.SnappedTime);
        Assert.Equal("off-grid", snapped.Flag);
    }

    [Fact]
    public void Auto_mode_leaves_unsteady_stretches_alone()
    {
        var grid = new BeatGrid(Enumerable.Range(0, 32).Select(i => i * Period).ToList(), 4,
            [new TempoSegment(0, 31, Period, Steady: false, 0)], 16);
        var hit = new DrumHit(DrumLane.Kick, 2.01, 1, 1);

        Assert.Null(Assert.Single(GridQuantizer.Snap([hit], grid)).SnappedTime);
        Assert.NotNull(Assert.Single(GridQuantizer.Snap([hit], grid, new QuantizeOptions(QuantizeMode.On))).SnappedTime);
    }
}
