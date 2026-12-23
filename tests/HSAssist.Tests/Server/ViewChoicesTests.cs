using HSAssist.Server;

namespace HSAssist.Tests.Server;

public sealed class ViewChoicesTests
{
    private static readonly MidiTrack Track = new("t1", "MIDI 1", [new MidiClip("a", 2, 2, []), new MidiClip("b", 6, 2, []), new MidiClip("c", 10, 2, [])]);

    [Theory]
    [InlineData("c", "a", 6.5, "c")]        // the selected one wins
    [InlineData(null, "a", 6.5, "a")]       // then the one that shows already
    [InlineData(null, "gone", 6.5, "b")]    // then the one at the playhead
    [InlineData("gone", null, 11.0, "c")]
    [InlineData(null, null, 4.5, "a")]      // between clips: the first
    [InlineData(null, null, 0.0, "a")]
    public void A_midi_track_shows_a_clip_straight_away(string? selected, string? shown, double playhead, string expected) =>
        Assert.Equal(expected, ViewChoices.ClipToShow(Track, selected, shown, playhead)?.Id);

    [Fact]
    public void A_track_without_clips_shows_none() => Assert.Null(ViewChoices.ClipToShow(Track with { Clips = [] }, "a", "a", 3));

    [Fact]
    public void Tracks_are_as_high_as_fits()
    {
        // Four tracks and 56 px of rows that keep their height; one of the tracks is never lower than 64.
        double Total(double h) => 56 + 3 * h + Math.Max(h, 64);
        Assert.Equal(111, ViewChoices.TrackHeight(500, 28, 260, Total));
        Assert.Equal(45, ViewChoices.TrackHeight(257, 28, 260, Total));      // 56 + 135 + 64 = 255
        Assert.Equal(260, ViewChoices.TrackHeight(9000, 28, 260, Total));
        Assert.Null(ViewChoices.TrackHeight(200, 28, 260, Total));           // 204 at the least
    }
}
