using AHS.Core.Automation;
using AHS.Plugins;
using AHS.Server;

namespace AHS.Tests.Server;

public sealed class AutomationCopyTests
{
    private const string Song = @"C:\projects\song";
    private static readonly AutomationPoint[] Sweep = [new(1, 0.2), new(3, 0.9)], Dip = [new(1, 100), new(2, 40), new(3, 100)];

    private static ChainDevice Plugin(string id, string plugin) => new(id, $@"C:\vst3\{plugin}.vst3", $"class of {plugin}", plugin, "Maker", "settings");
    private static LaneChain Chain(params ChainDevice[] devices) => new([.. devices]);
    private static LaneChain Synth(string plugin, params ChainDevice[] devices) => new([.. devices]) { Instrument = Plugin("instrument", plugin) };

    private static AutomationFile Kick(params (string Key, string Label)[] devices)
    {
        var file = new AutomationFile();
        file.Set("kick", AutomationParameter.Volume, new AutomationCurve(Dip, 5));
        foreach (var (key, label) in devices) file.SetDevice("kick", key, new DeviceCurve(Sweep, 0.01, label, 0.3));
        return file;
    }

    private static PasteResult Paste(AutomationFile file, LaneChain from, LaneChain to, string onto = "snare", string project = Song) =>
        AutomationCopy.Whole(Song, file, from, "kick").PasteWhole(file, project, onto, to);

    [Fact]
    public void Every_curve_of_a_track_goes_onto_another_whole()
    {
        var file = Kick(("a:7", "EQ: Gain"));
        file.Set("kick", AutomationParameter.Pan, new AutomationCurve([new(0, -1)], 0.5));
        file.Set("snare", AutomationParameter.Volume, new AutomationCurve([new(0, 10)], 1));
        file.Set("snare", AutomationParameter.Pitch, new AutomationCurve([new(0, 3)], 1));
        file.SetOverride("snare", AutomationParameter.Volume, true);
        var done = Paste(file, Chain(Plugin("a", "EQ")), Chain(Plugin("x", "Reverb"), Plugin("b", "EQ")));
        Assert.Equal(3, done.Curves);
        Assert.Equal("", done.Note("Snare"));
        Assert.Equal(Dip, file.Lanes["snare"][AutomationParameter.Volume].Points);
        Assert.Equal(5, file.Lanes["snare"][AutomationParameter.Volume].Step);
        Assert.False(file.IsOverridden("snare", AutomationParameter.Volume));       // the hand was on the curve that went
        Assert.Equal(-1, file.Lanes["snare"][AutomationParameter.Pan].Points[0].Value);
        Assert.Equal(3, file.Lanes["snare"][AutomationParameter.Pitch].Points[0].Value);    // none of it was copied: it stays
        var curve = Assert.Single(file.Devices["snare"]);
        Assert.Equal(("b:7", "EQ: Gain", 0.01), (curve.Key, curve.Value.Label, curve.Value.Step));
        Assert.Equal(Sweep, curve.Value.Points);
        Assert.Equal(Dip, file.Lanes["kick"][AutomationParameter.Volume].Points);
    }

    [Fact]
    public void A_group_takes_no_pan_and_no_pitch_and_both_are_named()
    {
        var file = Kick(("a:7", "EQ: Gain"), ("b:1", "Reverb: Size"));
        file.Set("kick", AutomationParameter.Pan, new AutomationCurve([new(0, -1)], 0.5));
        file.Set("kick", AutomationParameter.Pitch, new AutomationCurve([new(0, 3)], 1));
        var done = Paste(file, Chain(Plugin("a", "EQ"), Plugin("b", "Reverb")), Chain(Plugin("x", "EQ")), onto: "group:g1");
        Assert.Equal(2, done.Curves);
        Assert.Equal(" Left out, as groups have none: Pan, Pitch. Left out, as Drums does not have the plug-in: Reverb: Size.", done.Note("Drums"));
        Assert.Equal([AutomationParameter.Volume], file.Lanes["group:g1"].Keys);
        Assert.Equal(["x:7"], file.Devices["group:g1"].Keys);
    }

    [Fact]
    public void A_curve_without_its_plugin_there_is_left_out_and_named()
    {
        var file = Kick(("a:7", "EQ: Gain"), ("instrument:3", "Synth: Cutoff"));
        // The other track has an instrument too, and a device with the same id: other plug-ins.
        var done = Paste(file, Synth("Synth", Plugin("a", "EQ")), Synth("Piano", Plugin("a", "Reverb")));
        Assert.Equal(1, done.Curves);
        Assert.Equal(" Left out, as Snare does not have the plug-in: EQ: Gain, Synth: Cutoff.", done.Note("Snare"));
        Assert.False(file.Devices.ContainsKey("snare"));
        Assert.Equal(2, file.Devices["kick"].Count);
    }

    [Fact]
    public void Between_instruments_of_a_kind_it_goes_along()
    {
        var file = Kick(("instrument:3", "Synth: Cutoff"));
        Assert.Equal(2, Paste(file, Synth("Synth"), Synth("Synth"), "midi:m1").Curves);
        Assert.Equal("instrument:3", Assert.Single(file.Devices["midi:m1"]).Key);
        // As an effect on one track and the instrument of the other, it is still the same plug-in.
        Assert.Equal(2, Paste(file, Synth("Synth"), Chain(Plugin("fx", "Synth")), "hat").Curves);
        Assert.Equal("fx:3", Assert.Single(file.Devices["hat"]).Key);
    }

    [Fact]
    public void Two_of_a_kind_go_in_their_order_and_one_takes_what_there_is()
    {
        var file = Kick(("a:1", "EQ: Gain"), ("b:2", "EQ: Q"));
        var two = Chain(Plugin("a", "EQ"), Plugin("b", "EQ"));
        Assert.Equal(3, Paste(file, two, Chain(Plugin("c", "EQ"), Plugin("r", "Reverb"), Plugin("d", "EQ"))).Curves);
        Assert.Equal(["c:1", "d:2"], file.Devices["snare"].Keys.Order());
        // One EQ there: the first one's curves. The second's have none left.
        var done = Paste(file, two, Chain(Plugin("e", "EQ")), "hat");
        Assert.Equal(["e:1"], file.Devices["hat"].Keys);
        Assert.Equal(["EQ: Q"], done.LeftOut);
        // Only the second one is automated: its curve goes to the only one there.
        file = Kick(("b:2", "EQ: Q"));
        Assert.Equal(2, Paste(file, two, Chain(Plugin("e", "EQ")), "hat").Curves);
        Assert.Equal(["e:2"], file.Devices["hat"].Keys);
    }

    [Fact]
    public void Back_on_its_own_track_each_curve_is_its_own_devices()
    {
        var chain = Chain(Plugin("b", "EQ"), Plugin("a", "EQ"));
        var file = Kick(("a:1", "EQ: Gain"), ("gone:4", "Old: Mix"));
        var copy = AutomationCopy.Whole(Song, file, chain, "kick");
        var kept = file.Copy();
        AutomationMenu.ClearTrack(file, "kick");
        Assert.Equal(3, copy.PasteWhole(file, Song, "KICK", chain).Curves);
        Assert.Equal(kept.Devices["kick"].Keys.Order(), file.Devices["kick"].Keys.Order());
        // A device that was deleted since is not made up again, and one that was gone already has no place on another track or in another project.
        Assert.Equal(["EQ: Gain"], copy.PasteWhole(file, Song, "kick", Chain()).LeftOut);
        Assert.Equal(["Old: Mix"], copy.PasteWhole(file, Song, "snare", chain).LeftOut);
        Assert.Equal(["Old: Mix"], copy.PasteWhole(file, @"C:\projects\other", "kick", chain).LeftOut);
    }

    [Fact]
    public void A_range_brings_every_curve_and_a_control_without_one_goes_back_to_where_it_stands()
    {
        var chain = Chain(Plugin("a", "EQ"));
        var file = Kick(("a:7", "EQ: Gain"));
        var copy = AutomationCopy.Range(Song, file, chain, "kick", 1, 3);
        // On its own track, right after itself.
        Assert.Equal(2, copy.PasteAt(file, Song, "kick", chain, 3).Curves);
        var volume = file.Lanes["kick"][AutomationParameter.Volume];
        Assert.Equal((40, 40, 100), (volume.At(2, 0), volume.At(4, 0), volume.At(5, 0)));
        var gain = file.Devices["kick"]["a:7"].Curve;
        Assert.Equal((0.2, 0.55, 0.9), (gain.At(3, 0), Math.Round(gain.At(4, 0), 9), gain.At(5, 0)));
        // On a track without the curves: its volume is 100 %, its EQ at 0.6 (or, not known, as the copied one's was).
        Assert.Equal(2, copy.PasteAt(file, Song, "snare", Chain(Plugin("b", "EQ")), 10, key => key == "b:7" ? 0.6 : null).Curves);
        var snare = file.Devices["snare"]["b:7"].Curve;
        Assert.Equal((0.6, 0.2, 0.6), (snare.At(9, 0), snare.At(10, 0), snare.At(12, 0)));
        Assert.Equal(5, file.Lanes["snare"][AutomationParameter.Volume].Step);
        copy.PasteAt(file, Song, "hat", Chain(Plugin("b", "EQ")), 10);
        Assert.Equal(0.3, file.Devices["hat"]["b:7"].Curve.At(20, 0));
    }

    [Fact]
    public void A_range_makes_no_curve_where_there_is_nothing_to_hear()
    {
        var file = Kick();
        var copy = AutomationCopy.Range(Song, file, Chain(), "kick", 20, 22);      // 100 % all along
        Assert.Equal(0, copy.PasteAt(file, Song, "snare", Chain(), 4).Curves);
        Assert.False(file.Lanes.ContainsKey("snare"));
        Assert.Empty(AutomationCopy.Range(Song, file, Chain(), "hat", 0, 2).Curves);
    }

    // ---- Moved and cut ------------------------------------------------------------------------------

    /// <summary>What is at some times of a track goes elsewhere on it, all by as much, as clips that are moved do.</summary>
    private static List<AutomationPoint> Moved(IReadOnlyList<AutomationPoint> points, double by, params (double Start, double End)[] times)
    {
        var file = new AutomationFile();
        file.Set("kick", AutomationParameter.Volume, new AutomationCurve(points, 0));
        var pieces = times.Select(t => (t.Start, Copy: AutomationCopy.Range(Song, file, Chain(), "kick", t.Start, t.End))).ToList();
        AutomationCopy.TakeOut(file, "kick", times, [.. times.Select(t => (t.Start + by, t.End + by))]);
        foreach (var (start, copy) in pieces) copy.PasteAt(file, Song, "kick", Chain(), start + by);
        return [.. file.Lanes["kick"][AutomationParameter.Volume].Points];
    }

    private static double At(IReadOnlyList<AutomationPoint> curve, double time) => new AutomationCurve(curve, 0).At(time, 100);

    [Fact]
    public void Any_curve_moves_with_its_times_and_stays_as_it_was_everywhere_else()
    {
        var random = new Random(7);
        for (int i = 0; i < 4000; i++)
        {
            var points = Enumerable.Range(0, random.Next(1, 10)).Select(_ => new AutomationPoint(random.Next(3) == 0 ? Math.Round(random.NextDouble() * 20, 3) : random.Next(0, 21), random.Next(5, 101), random.Next(3) == 0))
                .DistinctBy(x => x.Time).OrderBy(x => x.Time).ToList();
            double a = random.Next(0, 8), b = a + random.Next(1, 4), c = b + random.Next(0, 3), e = c + random.Next(1, 4);
            (double Start, double End)[] times = random.Next(2) == 0 ? [(a, b)] : [(a, b), (c, e)];
            double by = random.Next(3) == 0 ? (random.Next(2) == 0 ? 0.005 : -0.005) : random.Next(-8, 9);
            by = Math.Max(by, -a);
            var got = Moved(points, by, times);
            string all = $"{string.Join(" ", times)} by {by}\nfrom {string.Join(" ", points)}\ngot {string.Join(" ", got)}";
            Assert.True(got.OrderBy(x => x.Time).SequenceEqual(got), all);
            double[] edges = [.. times.SelectMany(t => new[] { t.Start, t.End, t.Start + by, t.End + by })];
            for (double t = 0.013; t < 24; t += 0.037)
            {
                if (edges.Any(x => Math.Abs(x - t) < 0.0011)) continue;
                if (times.Any(x => t >= x.Start + by && t < x.End + by)) Assert.True(Math.Abs(At(got, t) - At(points, t - by)) < 1e-6, $"moved, at {t}: {all}");
                else if (!times.Any(x => t >= x.Start && t < x.End)) Assert.True(Math.Abs(At(got, t) - At(points, t)) < 1e-6, $"outside, at {t}: {all}");
            }
        }
    }

    [Fact]
    public void Where_it_was_the_curve_goes_from_the_value_before_to_the_one_after()
    {
        AutomationPoint[] curve = [new(0, 100), new(4, 100), new(5, 30), new(6, 60), new(20, 60)];
        var got = Moved(curve, 6, (4, 6));
        Assert.Equal([100, 80, 60, 60, 100, 30, 60], new[] { 4, 5, 6, 9.9, 10, 11, 13 }.Select(t => Math.Round(At(got, t))));
        // A held value is held on, and a line without a point there stays the line it is.
        got = Moved([new(0, 100, true), new(4, 20, true), new(8, 50)], 10, (3, 6));
        Assert.Equal([100, 100, 20, 20, 50], new[] { 3, 5.9, 6.1, 7.9, 9 }.Select(t => At(got, t)));
        got = Moved([new(0, 100), new(20, 60)], 10, (4, 6));
        Assert.Equal([92, 90, 88], new double[] { 4, 5, 6 }.Select(t => Math.Round(At(got, t), 6)));
    }

    [Theory]
    [InlineData(0.005)]
    [InlineData(-0.005)]
    public void Nudged_again_and_again_it_leaves_no_trail_of_points(double by)
    {
        foreach (bool hold in new[] { false, true })
        {
            List<AutomationPoint> start = [new(0, 100, hold), new(4, 90, hold), new(5, 30, hold), new(5.5, 45, hold), new(9, 70, hold)], now = start;
            double at = 4;
            for (int i = 0; i < 100; i++, at += by) now = Moved(now, by, (at, at + 2));
            Assert.InRange(now.Count, 1, start.Count + 6);
            Assert.Equal([.. new[] { 0.1, 0.9, 1.4, 1.6 }.Select(t => Math.Round(At(start, 4 + t), 4))], new[] { 0.1, 0.9, 1.4, 1.6 }.Select(t => Math.Round(At(now, at + t), 4)));
        }
    }

    [Fact]
    public void Cut_out_only_the_curves_with_points_there_change()
    {
        var file = Kick(("a:7", "EQ: Gain"));
        file.Set("kick", AutomationParameter.Pan, new AutomationCurve([new(0, -1), new(9, 1)], 0.5));
        file.Set("snare", AutomationParameter.Volume, new AutomationCurve(Dip, 1));
        Assert.Equal(2, AutomationCopy.TakeOut(file, "kick", [(1, 2.5), (2.5, 4)], []));
        Assert.Equal([100, 100, 100], new double[] { 0, 2, 5 }.Select(t => file.Lanes["kick"][AutomationParameter.Volume].At(t, 0)));
        Assert.Equal(5, file.Lanes["kick"][AutomationParameter.Volume].Step);
        Assert.Equal([new(0, -1), new(9, 1)], file.Lanes["kick"][AutomationParameter.Pan].Points);
        var gain = file.Devices["kick"]["a:7"];
        Assert.Equal((0.2, 0.9, "EQ: Gain", 0.3), (gain.Curve.At(0.5, 0), gain.Curve.At(5, 0), gain.Label, gain.Default));
        Assert.Equal(Dip, file.Lanes["snare"][AutomationParameter.Volume].Points);
    }

    [Fact]
    public void Between_controls_the_shape_is_carried_over_to_the_other_range()
    {
        CopiedCurve Of(AutomationParameter? mixer, string? key, params AutomationPoint[] points) => AutomationCopy.Curve(Chain(Plugin("a", "EQ")), mixer, key, new CurvePiece(points, 0), 0, "", 0);
        Assert.Equal([new(1, 1), new(2, 0, true), new(3, -1)], Of(AutomationParameter.Volume, null, new(1, 100), new(2, 52.5, true), new(3, 5)).ScaledTo(-1, 1).Points);
        Assert.Equal([new(1, 5), new(2, 100)], Of(null, "a:1", new(1, 0), new(2, 1)).ScaledTo(5, 100).Points);
        AutomationPoint[] odd = [new(1, 33.333333333333336)];
        Assert.Equal(odd, Of(AutomationParameter.Volume, null, odd).ScaledTo(5, 100).Points);       // on its own range not a digit changes
    }

    [Fact]
    public void A_long_list_of_what_was_left_out_is_cut_short() =>
        Assert.Equal(" Left out, as Hat does not have the plug-in: a, b, c, d and 2 more.", new PasteResult(0, ["a", "b", "c", "d", "e", "f"]).Note("Hat"));
}
