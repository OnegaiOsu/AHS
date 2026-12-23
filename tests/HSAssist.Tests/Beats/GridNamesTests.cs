using HSAssist.Core.Beats;

namespace HSAssist.Tests.Beats;

public class GridNamesTests
{
    [Theory]
    [InlineData(1, false, "1/1")]
    [InlineData(2, false, "1/2")]
    [InlineData(4, false, "1/4")]
    [InlineData(8, false, "1/8")]
    [InlineData(16, false, "1/16")]
    [InlineData(1, true, "1/1")]
    [InlineData(2, true, "1/3")]
    [InlineData(4, true, "1/6")]
    [InlineData(8, true, "1/12")]
    [InlineData(16, true, "1/24")]
    public void A_step_is_named_by_its_part_of_a_beat(int division, bool triplets, string name) =>
        Assert.Equal(name, GridNames.PerBeat(GridNames.Steps(division, triplets)));

    [Theory]
    [InlineData(1, 4, "1/1")]
    [InlineData(2, 4, "2 beats")]
    [InlineData(4, 4, "1 bar")]
    [InlineData(3, 3, "1 bar")]
    [InlineData(8, 4, "2 bars")]
    [InlineData(6, 4, "6 beats")]
    public void A_longer_step_is_counted_in_beats_or_bars(int beats, int perBar, string name) => Assert.Equal(name, GridNames.Beats(beats, perBar));
}
