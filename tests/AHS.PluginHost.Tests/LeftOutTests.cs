using System.Text.Json;
using HSAssist.Plugins;
using NAudio.Vst3;

namespace HSAssist.PluginHost.Tests;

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
