using HSAssist.Plugins;

namespace HSAssist.PluginHost.Tests;

public sealed class ArrangementDeltaTests
{
    private static LiveHit Hit(double t, int lane, float gain = 1, Dictionary<string, double>? parameters = null) =>
        new(t, lane, "x.wav", 0, 0, gain, gain, 1, 1, parameters);

    private static LiveArrangement Arrangement(float kickGain = 1, string snareState = "A", bool mainChanged = false) => new(
        "song.wav", [],
        [new LiveLane("kick", [new LiveDevice("d1", "native:utility", "", "{}", false)]),
         new LiveLane("snare", [new LiveDevice("d2", "C:\\p.vst3", "id", snareState, false)]),
         new LiveLane("hat", [])],
        [Hit(1, 0, kickGain), Hit(2, 0, kickGain), Hit(1.5, 1), Hit(3, 2, parameters: new() { ["x:1"] = 0.5, ["a:2"] = 0.25 })],
        [0, 0.5, 1], 4, 10, [new LiveGroup("group:g1", [])], new LiveGroup("main", [new LiveDevice("m", "native:limiter", "", mainChanged ? "{1}" : "{}", false)]));

    private static (Dictionary<string, long> Stamps, long Groups) Stamp(LiveArrangement a) => (ArrangementDelta.LaneStamps(a), ArrangementDelta.GroupsStamp(a));

    [Fact]
    public void Stamps_see_a_hit_a_device_state_and_the_groups_change_and_nothing_else()
    {
        var (a, ga) = Stamp(Arrangement());
        var (same, gs) = Stamp(Arrangement());
        Assert.Equal(a, same);
        Assert.Equal(ga, gs);
        var (b, _) = Stamp(Arrangement(kickGain: 0.5f));
        Assert.NotEqual(a["kick"], b["kick"]);
        Assert.Equal(a["snare"], b["snare"]);
        var (c, _) = Stamp(Arrangement(snareState: "B"));
        Assert.NotEqual(a["snare"], c["snare"]);
        Assert.Equal(a["kick"], c["kick"]);
        Assert.NotEqual(ga, Stamp(Arrangement(mainChanged: true)).Groups);
    }

    [Fact]
    public void A_patch_leaves_out_unchanged_lanes_and_the_host_puts_them_back_exactly()
    {
        var before = Arrangement();
        var (stamps0, groups0) = Stamp(before);
        var sent = new ArrangementDelta.Sent(stamps0, groups0, Revision: 7, HostGeneration: 1);
        var after = Arrangement(kickGain: 0.5f);
        var (stamps1, groups1) = Stamp(after);
        var patch = ArrangementDelta.MakePatch(after, stamps1, groups1, sent, 1)!;
        Assert.Equal(["snare", "hat"], patch.KeepLanes);
        Assert.True(patch.KeepGroups);
        Assert.All(patch.Lanes.Where(l => l.Id != "kick"), l => Assert.Empty(l.Devices));
        Assert.All(patch.Hits, h => Assert.Equal(0, h.Lane));            // only the kick's hits travel
        Assert.Empty(patch.Groups!);

        var full = ArrangementDelta.Resolve(before, 7, patch);
        Assert.Equal(after.Lanes.Select(l => l.Id), full.Lanes.Select(l => l.Id));
        Assert.Equal(after.Lanes[1].Devices[0].State, full.Lanes[1].Devices[0].State);
        Assert.Equal(Stamp(after).Stamps, Stamp(full).Stamps);          // every lane and its hits as the whole arrangement has them
        Assert.Equal(after.Hits.Count, full.Hits.Count);
        Assert.Equal(after.Main!.Devices[0].State, full.Main!.Devices[0].State);
    }

    [Fact]
    public void A_reordered_lane_list_still_resolves_with_the_right_indexes()
    {
        var before = Arrangement();
        var (s0, g0) = Stamp(before);
        var after = before with
        {
            Lanes = [before.Lanes[2], before.Lanes[0], before.Lanes[1]],
            Hits = [Hit(1, 1, 1), Hit(2, 1, 1), Hit(1.5, 2), Hit(3, 0, parameters: new() { ["x:1"] = 0.5, ["a:2"] = 0.25 })],
        };
        var (s1, g1) = Stamp(after);
        Assert.Equal(s0["kick"], s1["kick"]);                           // the same lane at another index is unchanged
        var patch = ArrangementDelta.MakePatch(after, s1, g1, new(s0, g0, 3, 1), 1)!;
        Assert.Empty(patch.Hits);
        var full = ArrangementDelta.Resolve(before, 3, patch);
        Assert.Equal(Stamp(after).Stamps, Stamp(full).Stamps);
    }

    [Fact]
    public void No_patch_for_another_host_and_the_host_refuses_a_patch_it_cannot_build()
    {
        var a = Arrangement();
        var (s, g) = Stamp(a);
        Assert.Null(ArrangementDelta.MakePatch(a, s, g, new(s, g, 1, HostGeneration: 1), 2));
        Assert.Null(ArrangementDelta.MakePatch(a, s, g, null, 1));
        var patch = ArrangementDelta.MakePatch(a, s, g, new(s, g, 5, 1), 1)!;
        Assert.Contains(ArrangementDelta.NeedFull, Assert.Throws<InvalidOperationException>(() => ArrangementDelta.Resolve(a, 4, patch)).Message);
        Assert.Contains(ArrangementDelta.NeedFull, Assert.Throws<InvalidOperationException>(() => ArrangementDelta.Resolve(null, 5, patch)).Message);
        Assert.Same(a, ArrangementDelta.Resolve(null, 0, a));           // a whole arrangement needs no base
    }
}
