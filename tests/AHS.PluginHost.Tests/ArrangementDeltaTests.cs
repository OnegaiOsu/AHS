using HSAssist.Plugins;

namespace HSAssist.PluginHost.Tests;

public sealed class ArrangementDeltaTests
{
    private static LiveHit Hit(double t, int lane, float gain = 1) => new(t, lane, "x.wav", 0, 0, gain, gain, 1, 1);

    private static LiveCurve Curve(double value = 0.5, params int[] holds) => new("d2", 3, [0, 1], [0, value], holds, 0.01);

    private static LiveArrangement Arrangement(float kickGain = 1, string snareState = "A", bool mainChanged = false, LiveCurve? snare = null, LiveCurve? main = null) => new(
        "song.wav", [],
        [new LiveLane("kick", [new LiveDevice("d1", "native:utility", "", "{}", false)]),
         new LiveLane("snare", [new LiveDevice("d2", "C:\\p.vst3", "id", snareState, false)], Curves: snare is null ? null : [snare]),
         new LiveLane("hat", [])],
        [Hit(1, 0, kickGain), Hit(2, 0, kickGain), Hit(1.5, 1), Hit(3, 2)],
        [0, 0.5, 1], 4, 10, [new LiveGroup("group:g1", [])], new LiveGroup("main", [new LiveDevice("m", "native:limiter", "", mainChanged ? "{1}" : "{}", false)], main is null ? null : [main]));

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
    public void Stamps_see_an_automation_curve_change()
    {
        LiveCurve?[] curves = [null, Curve(), Curve(0.6), Curve(0.5, 0), Curve() with { Step = 0.1 }, Curve() with { Parameter = 4 }];
        Assert.Equal(curves.Length, curves.Select(c => Stamp(Arrangement(snare: c)).Stamps["snare"]).Distinct().Count());
        Assert.Equal(curves.Length, curves.Select(c => Stamp(Arrangement(main: c)).Groups).Distinct().Count());
        Assert.Equal(Stamp(Arrangement()).Stamps["kick"], Stamp(Arrangement(snare: Curve())).Stamps["kick"]);
        // An unchanged lane's curve stays with the host.
        var before = Arrangement(snare: Curve());
        var (s0, g0) = Stamp(before);
        var after = Arrangement(kickGain: 0.5f, snare: Curve());
        var (s1, g1) = Stamp(after);
        var patch = ArrangementDelta.MakePatch(after, s1, g1, new(s0, g0, 1, 1), 1)!;
        Assert.All(patch.Lanes, l => Assert.Null(l.Curves));
        Assert.Equal(s1, Stamp(ArrangementDelta.Resolve(before, 1, patch)).Stamps);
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
            Hits = [Hit(1, 1, 1), Hit(2, 1, 1), Hit(1.5, 2), Hit(3, 0)],
        };
        var (s1, g1) = Stamp(after);
        Assert.Equal(s0["kick"], s1["kick"]);                           // the same lane at another index is unchanged
        var patch = ArrangementDelta.MakePatch(after, s1, g1, new(s0, g0, 3, 1), 1)!;
        Assert.Empty(patch.Hits);
        var full = ArrangementDelta.Resolve(before, 3, patch);
        Assert.Equal(Stamp(after).Stamps, Stamp(full).Stamps);
    }

    [Fact]
    public void The_added_hitnormals_travel_only_when_they_changed()
    {
        static LiveFill Fill(string sample = "own.wav", int start = 0, float level = 1, float under = 0, int normal = 0, int synth = 2, double time = 1.5, int lane = 1, float loud = 0.5f,
                             bool skin = false, int which = 0) =>
            new([new(sample, start), new("soft.wav")], skin, level, under, [normal], [synth], [1, time], [0, which], [[0], [lane]], [[1], [loud]]);
        LiveArrangement With(LiveFill? fill, float kickGain = 1) => Arrangement(kickGain) with { Fill = fill };
        LiveFill?[] others = [null, Fill(), Fill("b.wav"), Fill(start: 3), Fill(level: 0.5f), Fill(under: 0.25f), Fill(normal: 1), Fill(synth: 1), Fill(time: 1.6), Fill(lane: 2), Fill(loud: 0.6f),
                              Fill(skin: true), Fill(which: 1)];
        Assert.Equal(others.Length, others.Select(f => ArrangementDelta.FillStamp(With(f))).Distinct().Count());

        LiveArrangement? Patch(LiveArrangement from, LiveArrangement to)
        {
            var (s0, g0) = Stamp(from);
            var (s1, g1) = Stamp(to);
            return ArrangementDelta.MakePatch(to, s1, g1, new(s0, g0, 4, 1, ArrangementDelta.FillStamp(from)), 1, ArrangementDelta.FillStamp(to));
        }
        var before = With(Fill());
        var kept = Patch(before, With(Fill(), kickGain: 0.5f))!;
        Assert.True(kept.KeepFill && kept.Fill is null);
        Assert.Same(before.Fill, ArrangementDelta.Resolve(before, 4, kept).Fill);
        var changed = Patch(before, With(Fill(level: 0.5f)))!;
        Assert.False(changed.KeepFill);
        Assert.Equal(0.5f, ArrangementDelta.Resolve(before, 4, changed).Fill!.Level);
        var gone = Patch(before, With(null))!;
        Assert.False(gone.KeepFill);
        Assert.Null(ArrangementDelta.Resolve(before, 4, gone).Fill);
        Assert.NotNull(ArrangementDelta.Resolve(With(null), 4, Patch(With(null), before)!).Fill);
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
