using System.Text.Json;
using AHS.Plugins;
using NAudio.Vst3;

namespace AHS.PluginHost.Tests;

/// <summary>Playback goes without a plug-in that fails as it is loaded, and says which one; what is rendered for a file does not.</summary>
[Collection("NativeSeams")]
public sealed class LeftOutTests : IDisposable
{
    /// <summary>Settings no plug-in takes.</summary>
    internal const string NoSettings = "bm90IGEgYnVuZGxl";

    private readonly Rig _rig = new();
    private int _tries;
    public void Dispose() => _rig.Dispose();

    public LeftOutTests()
    {
        // Put back by the stand-in's own end.
        var load = Vst3Module.SharedLibrary.LoadNative;
        Vst3Module.SharedLibrary.LoadNative = path =>
        {
            if (!path.Contains("broken")) return load(path);
            _tries++;
            throw new DllNotFoundException("a part of it is missing");
        };
        _rig.Get(Ops.LiveOpen, new LiveOutput("offline"));
    }

    private static List<LeftOut> Of(System.Text.Json.Nodes.JsonNode? answer) => answer.Deserialize<LiveLoadResult>(Protocol.Json)!.LeftOut!;
    private static int Loaded => StandIn.Log.Count(l => l.EndsWith(" created"));

    [Theory]
    [InlineData("effect")]
    [InlineData("instrument")]
    [InlineData("group")]
    [InlineData("main")]
    public void The_others_play(string where)
    {
        LiveDevice broken = _rig.Device("broken");
        LiveDevice[] with = [_rig.Device("x"), broken, _rig.Device("y")];
        var a = new LiveArrangement(null, [],
            [new LiveLane("lane", where == "effect" ? [.. with] : [_rig.Device("a")], where == "instrument" ? broken : null, Group: "group:1")], [], [], 4, 10,
            [new LiveGroup("group:1", where == "group" ? [.. with] : [])], new LiveGroup("main", where == "main" ? [.. with] : []));
        var left = Assert.Single(Of(_rig.Get(Ops.LiveLoad, a)));
        Assert.Equal((where switch { "group" => "group:1", "main" => "main", _ => "lane" }, "broken"), (left.Lane, left.Device));
        Assert.Equal("could not be loaded: a part of it is missing", left.Why);
        Assert.Equal(where switch { "instrument" => 1, "effect" => 2, _ => 3 }, Loaded);
        _rig.Get(Ops.LivePlay, new LivePlayArgs(0));
        Assert.DoesNotContain(StandIn.Log, l => l.EndsWith(" gone"));
    }

    [Fact]
    public void A_render_of_it_fails_and_names_the_plug_in()
    {
        string file = Path.Combine(Path.GetTempPath(), "left-out.wav");
        var a = new LiveArrangement(null, [], [new LiveLane("lane", [_rig.Device("a"), _rig.Device("broken")])], [], [], 4, 1);
        Assert.Single(Of(_rig.Get(Ops.LiveLoad, a)));
        var mix = new LiveMix(1, 1, 1, [], [], [], null, false);
        foreach (bool onLive in new[] { false, true })
        {
            var e = Assert.ThrowsAny<Exception>(() => _rig.Get(Ops.LiveRender, new LiveRenderArgs(a, mix, 0, 1, file, OnLive: onLive)));
            Assert.Equal("broken could not be loaded: a part of it is missing", e.Message);
        }
        Assert.False(File.Exists(file));
    }

    /// <summary>What ends a load in the middle.</summary>
    public enum End { Stopped, ABrokenPlugIn, RefusedSettings, ABrokenSound }

    [Theory]
    [InlineData(End.Stopped)]
    [InlineData(End.ABrokenPlugIn)]
    [InlineData(End.RefusedSettings)]
    [InlineData(End.ABrokenSound)]
    public void A_load_that_fails_or_is_stopped_changes_nothing(End by)
    {
        const string gain = "{\"gainDb\":0}";
        LiveDevice Other(string id) => _rig.Device(id) with { Path = _rig.File("other") };
        LiveDevice Utility(string state) => new("u", "native:utility", "", state, false);
        LiveArrangement With(LiveDevice[] one, LiveDevice[] two, params LiveHit[] hits) => new(null, [], [new LiveLane("one", [.. one]), new LiveLane("two", [.. two])], [.. hits], [], 4, 1);
        var plays = With([_rig.Device("a", StandIn.Settings(0.1)), Utility(gain)], [_rig.Device("b", StandIn.Settings(0.2)), _rig.Device("c")]);
        Assert.Empty(Of(_rig.Get(Ops.LiveLoad, plays)));
        var live = _rig.Plugins.Live;
        LoadedPlugin?[] Now() => [live.InstanceOf("one", "a"), live.InstanceOf("two", "b"), live.InstanceOf("two", "c"), live.InstanceOf("two", "d")];
        var (before, arranged) = (Now(), live.MixerForProbe.Prepared);

        // Another plug-in in c's place, a new one, and other settings for those that go on.
        string sound = _rig.File("sound");
        var next = With([_rig.Device("a", StandIn.Settings(0.5)), Utility("{\"gainDb\":-6}"), Other("new")],
            [_rig.Device("b", by == End.RefusedSettings ? NoSettings : StandIn.Settings(0.6)), Other("c"), by == End.ABrokenPlugIn ? _rig.Device("broken") : Other("d")],
            by == End.ABrokenSound ? [new LiveHit(0, 0, sound, 0, 0, 1, 1, 1, 1)] : []);
        string file = Path.Combine(Path.GetTempPath(), "failed-load.wav");
        if (by == End.Stopped) live.Stopped = () => Loaded == 4;
        // A render on playback's own plug-ins ends at the first that fails; playback itself goes without it.
        bool render = by is End.ABrokenPlugIn or End.RefusedSettings;
        Assert.ThrowsAny<Exception>(() => _rig.Get(render ? Ops.LiveRender : Ops.LiveLoad, render ? new LiveRenderArgs(next, new LiveMix(1, 1, 1, [], [], [], null, false), 0, 1, file, OnLive: true) : next));
        live.Stopped = null;

        Assert.Equal(before, Now());
        Assert.Same(arranged, live.MixerForProbe.Prepared);
        Assert.Equal([0.1, 0.2], [StandIn.All[1].Value, StandIn.All[2].Value]);
        Rig.Until(() => Enumerable.Range(4, Loaded - 3).All(n => StandIn.Log.Contains($"{n} gone")), "what was made for it goes");
        Assert.DoesNotContain(StandIn.Log, l => l is "1 gone" or "2 gone" or "3 gone");
        // The same arrangement again: there is nothing to make or to give.
        int made = Loaded, given = StandIn.Log.Count(l => l.Contains(" has "));
        Assert.Empty(Of(_rig.Get(Ops.LiveLoad, plays)));
        Assert.Equal((made, given), (Loaded, StandIn.Log.Count(l => l.Contains(" has "))));
        Assert.Equal(before, Now());
        // And one that comes through has all of it.
        Assert.Empty(Of(_rig.Get(Ops.LiveLoad, With([_rig.Device("a", StandIn.Settings(0.5))], [_rig.Device("b", StandIn.Settings(0.6)), Other("c")]))));
        Assert.Equal([0.5, 0.6], [StandIn.All[1].Value, StandIn.All[2].Value]);
        Rig.Until(() => StandIn.Log.Contains("3 gone"), "the one in whose place another came");
    }

    [Fact]
    public void One_that_does_not_take_other_settings_goes_and_comes_back_with_ones_it_takes()
    {
        Assert.Empty(Of(Rig.Done(_rig.Load(_rig.Device("a", StandIn.Settings(0.1)), _rig.Device("b")), "the arrangement")));
        var left = Assert.Single(Of(Rig.Done(_rig.Load(_rig.Device("a", NoSettings), _rig.Device("b")), "the next")));
        Assert.StartsWith("did not take its settings: ", left.Why);
        Rig.Until(() => StandIn.Log.Contains("1 gone"), "the end of the old one");
        Assert.Empty(Of(Rig.Done(_rig.Load(_rig.Device("a", StandIn.Settings(0.3)), _rig.Device("b")), "the last")));
        Assert.Equal(0.3, StandIn.All[3].Value);
        Assert.DoesNotContain("2 gone", StandIn.Log);
    }

    [Fact]
    public void Lining_up_after_another_latency_does_not_try_it_again()
    {
        Assert.Single(Of(Rig.Done(_rig.Load(_rig.Device("a"), _rig.Device("broken")), "the arrangement")));
        Assert.Equal(1, _tries);
        _rig.Thread.Post(() => StandIn.All[1].NewLatency(100));
        Rig.Until(() => _rig.Get(Ops.LiveState)!.Deserialize<LiveState>(Protocol.Json)!.PluginLatencyFrames == 100, "the new latency");
        Assert.Equal(1, _tries);
        // The app sent it again: it is to be tried.
        Assert.Single(Of(Rig.Done(_rig.Load(_rig.Device("a"), _rig.Device("broken")), "the next")));
        Assert.Equal(2, _tries);
    }
}
