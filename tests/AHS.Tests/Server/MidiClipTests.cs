using AHS.Server;

namespace AHS.Tests.Server;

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

    /// <summary>The song's grid at a tempo: beats that are no round numbers, as in most songs.</summary>
    private static AHS.Core.Beats.BeatGrid Grid(double bpm) =>
        new([.. Enumerable.Range(0, 200).Select(i => 0.317 + i * 60 / bpm)], 4, [new AHS.Core.Beats.TempoSegment(0, 199, 60 / bpm, true, 0)], 70);

    /// <summary>Sixteen notes on the grid in a clip that was moved from one place on it to another, cut at each of them: every note is in one of the parts, where it was.</summary>
    [Theory]
    [InlineData(120, 0)]
    [InlineData(174, 0)]
    [InlineData(174, 4)]
    [InlineData(174, 6)]
    [InlineData(222.22, 0)]
    public void A_note_right_where_a_clip_is_cut_is_the_second_parts(double bpm, int loop)
    {
        var grid = Grid(bpm);
        double T(int step) => grid.TimeAt(step / 4.0);
        double[] Times(IEnumerable<MidiClip> clips) => [.. MidiTracks.Played(new MidiTrack("m", "x", [.. clips])).Select(n => Math.Round(n.Time, 5))];
        for (int from = 0; from < 20; from++)
            for (int to = 40; to < 48; to++)
            {
                var clip = new MidiClip("c1", T(to), T(from + 16) - T(from),
                    [.. Enumerable.Range(0, loop > 0 ? loop : 16).Select(i => N(T(from + i) - T(from), 40 + i, 0.05))], loop > 0 ? T(from + loop) - T(from) : 0);
                double[] all = Times([clip]);
                Assert.Equal(16, all.Length);
                for (int at = 1; at < 16; at++)
                {
                    Assert.Equal(all, Times([.. MidiTracks.Carve(clip, T(to + at), 1000), .. MidiTracks.Carve(clip, 0, T(to + at))]));
                    if (at < 14) Assert.Equal([.. all[..at], .. all[(at + 2)..]], Times(MidiTracks.Carve(clip, T(to + at), T(to + at + 2))));      // out of its middle
                }
            }
    }

    [Fact]
    public void Tracks_from_before_clips_keep_a_first_note_on_a_bar_at_any_tempo()
    {
        foreach (double bpm in new[] { 120, 128, 174, 222.22 })
            for (int bar = 0; bar < 40; bar++)
            {
                double at = 0.317 + bar * 4 * 60 / bpm;
                foreach (double off in new[] { 0, -1e-7 })       // written with a rounding of its own
                    Assert.Single(MidiTracks.Played(MidiTracks.Upgrade(new MidiTrack("m", "x", Notes: [N(at + off)]), Grid(bpm))));
            }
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
