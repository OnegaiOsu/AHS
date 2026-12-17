using HSAssist.Server;

namespace HSAssist.Tests.Server;

/// <summary>Dragging in the track list: a group moves whole, a lane never lands inside a group, a grouped lane moves among its group's.</summary>
public sealed class TrackGroupsTests
{
    private static readonly string[] Order = ["kick", "snare", "hat", "tom", "crash"];

    private static List<TrackGroup> Groups() => [new("g1", "Drums", ["snare", "hat"]), new("g2", "Top", ["tom", "crash"])];

    [Fact]
    public void A_group_moves_whole_with_its_tracks_in_order()
    {
        var moved = TrackGroups.Move(Order, Groups(), "group:g1", 2);
        Assert.Equal(["kick", "tom", "crash", "snare", "hat"], moved);
    }

    [Fact]
    public void A_group_moves_to_the_top()
    {
        Assert.Equal(["tom", "crash", "kick", "snare", "hat"], TrackGroups.Move(Order, Groups(), "group:g2", 0));
    }

    [Fact]
    public void A_free_lane_lands_between_units_never_inside_a_group()
    {
        // Units without kick: [Drums, Top]; index 1 is between them.
        Assert.Equal(["snare", "hat", "kick", "tom", "crash"], TrackGroups.Move(Order, Groups(), "kick", 1));
        Assert.Equal(["snare", "hat", "tom", "crash", "kick"], TrackGroups.Move(Order, Groups(), "kick", 2));
    }

    [Fact]
    public void A_grouped_lane_moves_among_its_groups_tracks_only()
    {
        Assert.Equal(["kick", "hat", "snare", "tom", "crash"], TrackGroups.Move(Order, Groups(), "snare", 5));
        Assert.Equal(["kick", "hat", "snare", "tom", "crash"], TrackGroups.Move(Order, Groups(), "hat", 0));
    }

    [Fact]
    public void Members_scattered_in_the_order_are_gathered_at_the_first_one()
    {
        string[] scattered = ["snare", "kick", "hat", "tom"];
        var groups = new List<TrackGroup> { new("g1", "Drums", ["snare", "hat"]) };
        Assert.Equal(["snare", "hat", "kick", "tom"], TrackGroups.Move(scattered, groups, "tom", 2));
    }

    [Fact]
    public void Lanes_of_another_kind_are_left_out()
    {
        // The MIDI tracks' order: a group of sample lanes does not appear in it.
        string[] midi = ["midi:m1", "midi:m2", "midi:m3"];
        var groups = new List<TrackGroup> { new("g1", "Drums", ["kick", "snare"]), new("g2", "Keys", ["midi:m2", "midi:m3"]) };
        Assert.Equal(["midi:m2", "midi:m3", "midi:m1"], TrackGroups.Move(midi, groups, "group:g2", 0));
    }

    [Fact]
    public void Deleted_tracks_leave_their_groups_and_an_emptied_group_goes()
    {
        var left = TrackGroups.Without(Groups(), new HashSet<string>(["kick", "snare", "tom"]));
        Assert.Equal(["snare"], left.Single(g => g.Id == "g1").Members);
        Assert.Equal(["tom"], left.Single(g => g.Id == "g2").Members);
        Assert.Empty(TrackGroups.Without(Groups(), new HashSet<string>(["kick"])));
    }

    [Fact]
    public void An_unknown_subject_changes_nothing()
    {
        Assert.Equal(Order, TrackGroups.Move(Order, Groups(), "nothing", 0));
    }
}
