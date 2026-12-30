using HSAssist.Server;

namespace HSAssist.Tests.Server;

public sealed class TrackColoursTests
{
    [Fact]
    public void Text_reads_on_every_possible_fill()
    {
        for (int r = 0; r < 256; r += 5) for (int g = 0; g < 256; g += 5) for (int b = 0; b < 256; b += 5)
        {
            var fill = ((byte)r, (byte)g, (byte)b);
            double contrast = TrackColours.Contrast(fill, TrackColours.TextOn(fill, (0x0d, 0x0d, 0x0d)));
            Assert.True(contrast >= 4.5, $"{fill}: {contrast:0.00}");
        }
    }

    [Fact]
    public void Contrast_is_WCAGs()
    {
        Assert.Equal(21, TrackColours.Contrast((0, 0, 0), (255, 255, 255)), 3);
        Assert.Equal(1, TrackColours.Contrast((10, 20, 30), (10, 20, 30)), 3);
    }

    [Fact]
    public void New_midi_tracks_take_the_colours_in_turn_and_fill_gaps()
    {
        var used = new List<string?>();
        foreach (string expected in TrackColours.Midi) { Assert.Equal(expected, TrackColours.Next(used)); used.Add(TrackColours.Next(used)); }
        Assert.Equal(TrackColours.Midi[0], TrackColours.Next(used));                    // round again
        Assert.Equal(TrackColours.Midi[1], TrackColours.Next([null, null]));            // tracks from before: violet, without a colour of their own
        Assert.Equal(TrackColours.Midi[1], TrackColours.Next([TrackColours.Midi[0], TrackColours.Midi[2]]));
    }
}
