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

    [Fact]
    public void Several_dragged_together_keep_their_order()
    {
        Assert.Equal(["snare", "hat", "kick", "ride", "tom", "crash"], TrackGroups.Move([.. Order, "ride"], Groups(), ["ride", "kick"], 1));
        // Two free lanes above Drums and Top; a grouped track dragged with a free one takes its group along.
        Assert.Equal(["kick", "ride", "snare", "hat", "tom", "crash"], TrackGroups.Move([.. Order, "ride"], Groups(), ["ride", "kick"], 0));
        Assert.Equal(["tom", "crash", "kick", "snare", "hat"], TrackGroups.Move(Order, Groups(), ["hat", "kick"], 1));
        // All of a group's tracks are the group.
        Assert.Equal(["snare", "hat", "kick", "tom", "crash"], TrackGroups.Move(Order, Groups(), ["snare", "hat"], 0));
    }

    [Fact]
    public void A_track_alone_in_its_group_moves_the_group()
    {
        var alone = new List<TrackGroup> { new("g1", "Drums", ["tom"]) };
        Assert.Equal(["kick", "tom", "snare", "hat", "crash"], TrackGroups.Move(Order, alone, "tom", 1));
    }

    private static (List<TrackGroup> Groups, List<string> Order, TrackGroup Group)? Together(string[] picked, out string? why, params string[] devices) =>
        TrackGroups.Together(Groups(), [.. Order, "midi:m1"], picked, devices.Contains, out why);

    [Fact]
    public void Grouping_lanes_and_MIDI_tracks_puts_them_together_at_the_first_ones_place()
    {
        var made = Together(["midi:m1", "kick"], out _)!.Value;
        Assert.Equal(["kick", "midi:m1"], made.Group.Members);
        Assert.Equal(["kick", "midi:m1", "snare", "hat", "tom", "crash"], made.Order);
        Assert.Equal(["g1", "g2", "g3"], made.Groups.Select(g => g.Id).Order());
        // Tracks of another group leave it.
        made = Together(["hat", "crash", "midi:m1"], out _)!.Value;
        Assert.Equal(["kick", "snare", "hat", "crash", "midi:m1", "tom"], made.Order);
        Assert.Equal(["snare"], made.Groups.Single(g => g.Id == "g1").Members);
    }

    [Fact]
    public void Grouping_a_whole_group_with_more_tracks_adds_them_to_it()
    {
        var made = Together(["group:g1", "midi:m1"], out _, "group:g1")!.Value;
        Assert.Equal(("g1", "Drums"), (made.Group.Id, made.Group.Name));
        Assert.Equal(["snare", "hat", "midi:m1"], made.Group.Members);
        Assert.Equal(["kick", "snare", "hat", "midi:m1", "tom", "crash"], made.Order);
        // Of two whole groups the one with devices stays; with devices on both nothing is thrown away unasked.
        Assert.Equal("g2", Together(["group:g1", "group:g2"], out _, "group:g2")!.Value.Group.Id);
        Assert.Null(Together(["group:g1", "group:g2"], out string? why, "group:g1", "group:g2"));
        Assert.Contains("Drums and Top both have devices", why);
        Assert.Null(Together(["group:g1"], out why));
        Assert.Contains("already", why);
        Assert.Null(Together([], out why));
        Assert.Contains("Ctrl+click", why);
    }

    [Fact]
    public void The_shown_order_mixes_both_kinds_and_follows_each_ones_own_order()
    {
        string[] lanes = ["kick", "snare", "hat"], midi = ["midi:m1", "midi:m2"];
        Assert.Equal(["kick", "snare", "hat", "midi:m1", "midi:m2"], TrackOrder.Merge([], lanes, midi));
        Assert.Equal(["midi:m1", "kick", "snare", "midi:m2", "hat"], TrackOrder.Merge(["midi:m1", "kick", "snare", "midi:m2", "hat"], lanes, midi));
        // A copy sits under its original, a new track after the last of its kind, a deleted one is gone.
        Assert.Equal(["midi:m1", "kick", "kick-2", "snare", "midi:m2", "midi:m3", "hat", "tom"],
                     TrackOrder.Merge(["midi:m1", "kick", "snare", "midi:m2", "gone", "hat"], ["kick", "kick-2", "snare", "hat", "tom"], [.. midi, "midi:m3"]));
        // The first of a kind: lanes at the top, MIDI tracks at the end.
        Assert.Equal(["kick", "midi:m1"], TrackOrder.Merge(["midi:m1"], ["kick"], ["midi:m1"]));
        Assert.Equal(["kick", "midi:m1"], TrackOrder.Merge(["kick"], ["kick"], ["midi:m1"]));
        // One before the first one known.
        Assert.Equal(["kick", "midi:m1", "midi:m2", "snare", "hat"], TrackOrder.Merge(["kick", "midi:m2", "snare", "hat"], lanes, midi));
        // Reordered in its own file since (an older version of the app): the places stay, the kind's order counts.
        Assert.Equal(["midi:m2", "hat", "midi:m1", "kick", "snare"], TrackOrder.Merge(["midi:m1", "kick", "midi:m2", "snare", "hat"], ["hat", "kick", "snare"], ["midi:m2", "midi:m1"]));
    }
}
