using HSAssist.Server;

namespace HSAssist.Tests.Server;

/// <summary>What clicks on a drum lane do with Draw mode off and on, what a click on a hit selects, and the hint.</summary>
public sealed class LaneClicksTests
{
    [Theory]
    [InlineData(false, false, false, LaneClick.SetStart)]
    [InlineData(false, false, true, LaneClick.Select)]
    [InlineData(false, true, false, LaneClick.Nothing)]
    [InlineData(false, true, true, LaneClick.Nothing)]
    [InlineData(true, false, false, LaneClick.Add)]
    [InlineData(true, false, true, LaneClick.Remove)]
    [InlineData(true, true, false, LaneClick.Nothing)]
    [InlineData(true, true, true, LaneClick.Remove)]
    public void Only_draw_mode_adds_and_removes(bool draw, bool right, bool onHit, LaneClick expected) =>
        Assert.Equal(expected, LaneClicks.Of(draw, right, onHit));

    [Theory]
    [InlineData(false, false, false, true)]
    [InlineData(false, false, true, true)]
    [InlineData(false, true, true, true)]
    [InlineData(false, true, false, false)]      // a right click on the empty lane never did anything
    [InlineData(true, false, false, false)]
    [InlineData(true, true, true, false)]
    public void The_hint_is_for_clicks_that_would_have_edited(bool draw, bool right, bool onHit, bool hints) =>
        Assert.Equal(hints, LaneClicks.Hints(draw, right, onHit));

    [Fact]
    public void A_hits_selection_is_a_cell_long_and_stops_at_the_next_hit()
    {
        Assert.Equal((1.0, 1.125), LaneClicks.SpanOf(1.0, 0.125, [0.5, 1.0, 2.0]));
        Assert.Equal((1.0, 1.04), LaneClicks.SpanOf(1.0, 0.125, [1.08, 1.04, 1.0]));
    }

    [Fact]
    public void A_drawn_run_fills_the_cells_without_a_hit_and_stands_beside_other_grids()
    {
        const double beat = 1 / 3.0;                                                       // 180 BPM
        foreach (int cells in new[] { 1, 2, 3, 4, 6, 8, 12, 16, 24 })
        {
            double cell = beat / cells;
            Assert.False(LaneClicks.IsFree(2, cell, [1, 2]));                              // its own hit
            Assert.False(LaneClicks.IsFree(2, cell, [2 + cell / 10]));      // one a little off
            Assert.True(LaneClicks.IsFree(2, cell, [2 - cell, 2 + cell]));                 // its neighbours
        }
        Assert.True(LaneClicks.IsFree(beat / 4, beat / 4, [beat / 3]));                    // a sixteenth beside a triplet
        Assert.True(LaneClicks.IsFree(beat / 3, beat / 3, [beat / 4]));                    // and the other way round
    }

    [Fact]
    public void The_hint_is_not_repeated_while_it_still_shows()
    {
        var now = new DateTime(2026, 1, 1);
        var hint = new QuietHint("Press B", 8, () => now);
        Assert.Equal("Press B", hint.Next());
        now = now.AddSeconds(5);
        Assert.Equal("", hint.Next());
        now = now.AddSeconds(3);
        Assert.Equal("Press B", hint.Next());
    }
}
