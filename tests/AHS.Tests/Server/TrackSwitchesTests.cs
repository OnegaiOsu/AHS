using HSAssist.Server;

namespace HSAssist.Tests.Server;

/// <summary>Mutes and solos: what they silence, and what becomes of them when their track is deleted.</summary>
public sealed class TrackSwitchesTests
{
    private static readonly string[] Tracks = ["kick", "snare", "hat", "midi:m2"];
    private static readonly TrackGroup[] Drums = [new("g1", "Drums", ["kick", "snare"])];

    private static HashSet<string> Keys(params string[] keys) => new(keys, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void A_solo_silences_the_other_tracks() =>
        Assert.Equal(["kick", "hat", "midi:m2"], TrackSwitches.Silenced(Tracks, [], [], ["snare"]));

    [Fact]
    public void Solos_of_deleted_tracks_silence_nothing() =>
        Assert.Empty(TrackSwitches.Silenced(Tracks, [], [], ["ride", "midi:m1"]));

    [Fact]
    public void A_deleted_tracks_solo_leaves_the_other_solos_as_they_are() =>
        Assert.Equal(["kick", "hat", "midi:m2"], TrackSwitches.Silenced(Tracks, [], [], ["ride", "snare"]));

    [Fact]
    public void A_mute_stays_when_a_soloed_track_is_deleted() =>
        Assert.Equal(["hat"], TrackSwitches.Silenced(Tracks, [], ["hat", "ride"], ["midi:m1"]));

    [Fact]
    public void A_groups_solo_is_its_tracks_and_ends_with_the_group()
    {
        Assert.Equal(["hat", "midi:m2"], TrackSwitches.Silenced(Tracks, Drums, [], ["group:g1"]));
        Assert.Empty(TrackSwitches.Silenced(Tracks, [], [], ["group:g1"]));
    }

    [Fact]
    public void A_group_of_deleted_tracks_only_silences_nothing() =>
        Assert.Empty(TrackSwitches.Silenced(Tracks, [new("g2", "Old", ["ride"])], [], ["group:g2"]));

    [Fact]
    public void Opening_a_project_forgets_what_its_deleted_tracks_left()
    {
        var now = Keys(Tracks);
        Assert.True(TrackSwitches.Forget("ride", null, now, undone: false));
        Assert.False(TrackSwitches.Forget("snare", null, now, undone: false));
    }

    [Fact]
    public void A_deleted_track_keeps_its_switches_for_undo_but_a_new_one_with_its_key_starts_plain()
    {
        var with = Keys("kick", "midi:m1");
        var without = Keys("kick");
        Assert.False(TrackSwitches.Forget("midi:m1", with, without, undone: false));      // deleted
        Assert.False(TrackSwitches.Forget("midi:m1", without, with, undone: true));       // undone
        Assert.True(TrackSwitches.Forget("midi:m1", without, with, undone: false));       // another one added
        Assert.False(TrackSwitches.Forget("kick", without, with, undone: false));         // was there all along
    }
}
