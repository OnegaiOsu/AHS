using HSAssist.Core.Refinement;
using HSAssist.Server;

namespace HSAssist.Tests.Server;

public class TrackNamesTests
{
    [Theory]
    [InlineData("kick", "Kick")]
    [InlineData("kick-2", "Kick 2")]
    [InlineData("hat", "Closed hat")]
    [InlineData("openhat-3", "Open hat 3")]
    [InlineData("tom", "Toms")]
    [InlineData("perc", "Perc")]
    [InlineData("", "")]
    public void A_lane_without_a_name_is_called_by_its_sound(string id, string name) => Assert.Equal(name, TrackNames.OfId(id));

    [Fact]
    public void A_lanes_own_name_comes_first()
    {
        Assert.Equal("Boom", TrackNames.Of(new InstrumentEntry { Id = "kick-2", Type = "kick", Name = "Boom" }));
        Assert.Equal("Kick 2", TrackNames.Of(new InstrumentEntry { Id = "kick-2", Type = "kick", Name = " " }));
    }

    [Theory]
    [InlineData("drums", "Drum stem")]
    [InlineData("kit_hh", "Hi-hat stem")]
    [InlineData("kit_toms", "Toms stem")]
    public void Stems_have_words_too(string stem, string name) => Assert.Equal(name, TrackNames.OfStem(stem));
}
