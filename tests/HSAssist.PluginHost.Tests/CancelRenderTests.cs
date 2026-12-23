using System.Text.Json;
using System.Text.Json.Nodes;
using HSAssist.PluginHost.Live;
using HSAssist.Plugins;

namespace HSAssist.PluginHost.Tests;

/// <summary>
/// A cancel stops the render it names, whenever it arrives. Regression: a render cleared every cancel as it began, so one
/// that came while it waited behind other work was lost.
/// </summary>
public sealed class CancelRenderTests : IDisposable
{
    private readonly string _wav = Path.Combine(Path.GetTempPath(), $"hsassist-cancel-{Guid.NewGuid():N}.wav");
    public void Dispose() => File.Delete(_wav);

    private static readonly LiveArrangement Silence = new(null, [], [], [], [], 4, 2);
    private static readonly LiveMix Mix = new(1, 1, 1, [], [], [], null, false);

    private JsonNode Render(string name)
    {
        var args = JsonSerializer.SerializeToNode(new LiveRenderArgs(Silence, Mix, 0, 1, _wav), Protocol.Json)!;
        args["name"] = name;
        return args;
    }

    private static JsonNode Cancel(string name) => new JsonObject { ["name"] = name };

    [Fact]
    public void A_cancel_that_arrives_before_its_render_begins_stops_it()
    {
        using var ui = new Control();
        using var plugins = new Plugins(ui);
        plugins.HandleFast(Ops.CancelRender, Cancel("a"));         // the pipe thread, while the render waits for the UI thread
        Assert.Throws<OperationCanceledException>(() => plugins.Handle(Ops.LiveRender, Render("a")));
        Assert.False(File.Exists(_wav));
    }

    [Fact]
    public void A_late_cancel_does_not_stop_the_next_render()
    {
        using var ui = new Control();
        using var plugins = new Plugins(ui);
        plugins.HandleFast(Ops.CancelRender, Cancel("over"));
        plugins.Handle(Ops.LiveRender, Render("next"));
        Assert.True(new FileInfo(_wav).Length > 44100);
    }

    [Fact]
    public void A_bounce_stops_at_the_block_it_is_told_in()
    {
        using var ui = new Control();
        int asked = 0;
        using var engine = new LiveEngine(ui) { Stopped = () => ++asked > 5 };
        engine.Open(new LiveOutput("offline", SampleRate: 48000));
        engine.Load(Silence);
        engine.SetMix(Mix);
        Assert.Throws<OperationCanceledException>(() => engine.Bounce(new LiveBounceArgs(0, 1, _wav)));
        Assert.Equal(6, asked);
        Assert.False(engine.Playing);
    }
}
