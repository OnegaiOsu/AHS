using HSAssist.Server;

namespace HSAssist.Tests.Server;

/// <summary>MIDI clips as Live has them: what a track plays, cutting a clip, and tracks from before clips.</summary>
public sealed class MidiClipTests
{
    private static MidiNote N(double t, int pitch = 60, double length = 0.25) => new(t, length, pitch, 0.8);

    [Fact]
    public void A_clip_plays_its_notes_from_its_start_and_cuts_them_at_its_end()
    {
        var track = new MidiTrack("m1", "x", [new("c1", 10, 2, [N(0), N(1.9, length: 1), N(2.5), N(-0.5)])]);
        var played = MidiTracks.Played(track);
        Assert.Equal([10.0, 11.9], played.Select(n => Math.Round(n.Time, 6)));
        Assert.Equal(0.1, played[1].Length, 6);                 // cut at the clip's end
    }

    [Fact]
    public void A_looped_clip_repeats_its_loop_until_it_ends()
    {
        var track = new MidiTrack("m1", "x", [new("c1", 4, 5, [N(0), N(0.5), N(1.5)], Loop: 2)]);
        Assert.Equal([4, 4.5, 5.5, 6, 6.5, 7.5, 8, 8.5], MidiTracks.Played(track).Select(n => Math.Round(n.Time, 6)));
    }

    [Fact]
    public void Carving_keeps_what_sounds_where_it_was()
    {
        var clip = new MidiClip("c1", 0, 8, [N(1), N(3), N(5), N(7)]);
        var parts = MidiTracks.Carve(clip, 2, 4).ToList();
        Assert.Equal(2, parts.Count);
        var before = MidiTracks.Played(new MidiTrack("m", "x", [clip])).Select(n => n.Time).Where(t => t < 2 || t >= 4);
        Assert.Equal(before, MidiTracks.Played(new MidiTrack("m", "x", parts)).Select(n => n.Time));
        Assert.Empty(MidiTracks.Carve(clip, -1, 9));
    }

    [Fact]
    public void Carving_a_looped_clip_keeps_its_phase()
    {
        var clip = new MidiClip("c1", 0, 8, [N(0), N(0.5)], Loop: 2);
        var parts = MidiTracks.Carve(clip, 0, 3).ToList();
        Assert.Equal([4, 4.5, 6, 6.5], MidiTracks.Played(new MidiTrack("m", "x", parts)).Select(n => Math.Round(n.Time, 6)).Where(t => t >= 4));
        Assert.Equal(3, Assert.Single(parts).Start);
        Assert.Empty(MidiTracks.Played(new MidiTrack("m", "x", parts)).Where(n => n.Time < 4));
    }

    [Fact]
    public void Splitting_a_loop_on_a_note_keeps_that_note_at_the_parts_start()
    {
        // 3.86 = 0.331 + 2 * 1.7647 (as in the app): float remainders must not push the note to the loop's end.
        var clip = new MidiClip("c1", 3.535, 7.059, [N(0.331), N(0.772)], Loop: 1.7647058823529398);
        double cut = 3.535 + 0.331 + 2 * 1.7647058823529398;
        var right = MidiTracks.Carve(clip, 0, cut).Single();
        Assert.Equal(0, right.Notes.Min(n => n.Time), 6);
        Assert.Equal(cut, MidiTracks.Played(new MidiTrack("m", "x", [right]))[0].Time, 6);
    }

    [Fact]
    public void A_track_from_before_clips_becomes_one_clip_and_plays_the_same()
    {
        var old = new MidiTrack("m1", "x", Notes: [N(3.2), N(5.7, 64)]);
        var upgraded = MidiTracks.Upgrade(old, null);
        Assert.Null(upgraded.Notes);
        var clip = Assert.Single(upgraded.Clips!);
        Assert.Equal(3, clip.Start); Assert.Equal(3, clip.Length);
        Assert.Equal([3.2, 5.7], MidiTracks.Played(upgraded).Select(n => Math.Round(n.Time, 6)));
    }
}
