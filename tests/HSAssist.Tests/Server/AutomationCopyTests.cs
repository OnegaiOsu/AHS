using HSAssist.Core.Automation;
using HSAssist.Plugins;
using HSAssist.Server;

namespace HSAssist.Tests.Server;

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
