using HSAssist.Core.Automation;
using HSAssist.Core.Beats;
using HSAssist.Server;

namespace HSAssist.Tests.Server;

public sealed class PointEditsTests
{
    private static readonly AutomationPoint[] Curve = [new(1, 50), new(2, 60, Hold: true), new(3, 20), new(3, 80), new(6, 100)];

    private static List<AutomationPoint> Move(HashSet<int> moved, double time, double value) => PointEdits.Move(Curve, moved, time, value, 0, 100, 10);

    [Fact]
    public void Selected_points_move_by_the_same_amount_and_keep_their_hold()
    {
        var after = Move([1, 2, 3], 0.5, 10);
        Assert.Equal([new(1, 50), new(2.5, 70, true), new(3.5, 30), new(3.5, 90), new(6, 100)], after);
    }

    [Theory]
    [InlineData(-9, -1.0)]       // up to the point before them
    [InlineData(9, 3.0)]         // up to the point after them
    public void They_stop_together_at_a_neighbour(double asked, double got)
    {
        var after = Move([1, 2, 3], asked, 0);
        Assert.Equal(Curve.Length, after.Count);
        Assert.Equal([2 + got, 3 + got, 3 + got], after.Skip(1).Take(3).Select(p => p.Time));
        Assert.Equal(after.OrderBy(p => p.Time), after);
    }

    [Fact]
    public void They_stay_in_the_song_and_in_range()
    {
        Assert.Equal([0.0, 1, 2, 2, 5], Move([0, 1, 2, 3, 4], -50, 0).Select(p => p.Time));
        Assert.Equal([5.0, 6, 7, 7, 10], Move([0, 1, 2, 3, 4], 50, 0).Select(p => p.Time));
        Assert.Equal([50.0, 100, 60, 80, 100], Move([1, 2], 0, 99).Select(p => p.Value));
        Assert.Equal([30.0, 40, 0, 60, 80], Move([0, 1, 2, 3, 4], 0, -99).Select(p => p.Value));
    }

    [Fact]
    public void A_point_past_the_end_of_the_song_can_only_come_back()
    {
        AutomationPoint[] past = [new(1, 5), new(12, 5)];
        Assert.Equal(12, PointEdits.Move(past, new HashSet<int> { 1 }, 3, 0, 0, 10, 10)[1].Time);
        Assert.Equal(9, PointEdits.Move(past, new HashSet<int> { 1 }, -3, 0, 0, 10, 10)[1].Time);
    }

    [Fact]
    public void A_range_picks_the_points_in_it_and_forgets_changed_ones()
    {
        var pick = new PointPick("kick", "Volume", PointEdits.Between(Curve, 3.1, 1.5));
        Assert.Equal([1, 2, 3], pick.In("Kick", "Volume", Curve).Order());
        Assert.Empty(pick.In("kick", "Pan", Curve));
        Assert.Empty(pick.In("snare", "Volume", Curve));
        Assert.Equal([1, 3], pick.In("kick", "Volume", [.. Curve.Select((p, i) => i == 2 ? p with { Value = 21 } : p)]).Order());
    }

    [Fact]
    public void A_time_reads_as_bar_beat_and_sixteenth()
    {
        var grid = new BeatGrid(Enumerable.Range(0, 33).Select(i => i * 0.5).ToList(), 4, [new TempoSegment(0, 32, 0.5, true, 0)], 16);
        Assert.Equal("1.1.1", ViewChoices.BarText(grid, 0));
        Assert.Equal("3.2.3", ViewChoices.BarText(grid, 4.75));
        Assert.Equal("2.1.1", ViewChoices.BarText(grid, 1.9999999999));
    }
}
