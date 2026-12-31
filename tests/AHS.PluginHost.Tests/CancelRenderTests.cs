using System.Text.Json;
using System.Text.Json.Nodes;
using AHS.PluginHost.Live;
using AHS.Plugins;

namespace AHS.PluginHost.Tests;

/// <summary>
/// A cancel stops the render it names, whenever it arrives. Regression: a render cleared every cancel as it began, so one
/// that came while it waited behind other work was lost.
/// </summary>
public sealed class CancelRenderTests : IDisposable
{
    private readonly string _wav = Path.Combine(Path.GetTempPath(), $"ahs-cancel-{Guid.NewGuid():N}.wav");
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
        using var thread = new HostThread();
        using var plugins = new Plugins(thread);
        plugins.HandleFast(Ops.CancelRender, Cancel("a"));         // the pipe thread, while the render waits for the UI thread
        Assert.Throws<OperationCanceledException>(() => plugins.Handle(Ops.LiveRender, Render("a")));
        Assert.False(File.Exists(_wav));
    }

    [Fact]
    public void A_late_cancel_does_not_stop_the_next_render()
    {
        using var thread = new HostThread();
        using var plugins = new Plugins(thread);
        plugins.HandleFast(Ops.CancelRender, Cancel("over"));
        plugins.Handle(Ops.LiveRender, Render("next"));
        Assert.True(new FileInfo(_wav).Length > 44100);
    }

    [Fact]
    public void A_bounce_stops_at_the_block_it_is_told_in()
    {
        int asked = 0;
        using var engine = new LiveEngine(null) { Stopped = () => ++asked > 5 };
        engine.Open(new LiveOutput("offline", SampleRate: 48000));
        engine.Load(Silence);
        engine.SetMix(Mix);
        Assert.Throws<OperationCanceledException>(() => engine.Bounce(new LiveBounceArgs(0, 1, _wav)));
        Assert.Equal(6, asked);
        Assert.False(engine.Playing);
    }
}

/// <summary>The same for the sounds of an osu! export, which load plug-ins of their own. Regression: those heard no cancel.</summary>
[Collection("NativeSeams")]
public sealed class CancelSoundTests : IDisposable
{
    private readonly Rig _rig = new();
    private readonly string _in, _out;

    public CancelSoundTests()
    {
        _in = Path.Combine(Path.GetDirectoryName(_rig.File("fx"))!, "in.wav");
        _out = Path.ChangeExtension(_in, ".out.wav");
        using var writer = new NAudio.Wave.WaveFileWriter(_in, NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(44100, 2));
        writer.WriteSamples(new float[200_000], 0, 200_000);
    }

    public void Dispose() => _rig.Dispose();

    private RenderArgs Sound(string? name) => new([new(_rig.File("fx"), StandIn.ClassId, "")], _in, _out, new RenderRules(), Name: name);
    private void Cancel(string name) => _rig.Plugins.HandleFast(Ops.CancelRender, new JsonObject { ["name"] = name });

    [Fact]
    public void A_sound_ends_at_the_block_the_cancel_comes_in_and_writes_no_file()
    {
        int blocks = 0;
        StandIn.OnProcess = _ => { if (++blocks == 30) Cancel("a"); };
        Assert.Throws<OperationCanceledException>(() => _rig.Get(Ops.Render, Sound("a")));
        Assert.Equal(30, blocks);
        Assert.False(File.Exists(_out));
        Assert.Contains("1 gone", StandIn.Log);                 // its plug-in went with it
        _rig.Get(Ops.Render, Sound("b"));
        _rig.Get(Ops.Render, Sound(null));
        Assert.True(File.Exists(_out));
    }

    [Fact]
    public void An_effect_is_told_the_songs_tempo_and_time_signature_from_the_first_block_on()
    {
        var told = new List<(double Tempo, int Beats, int Unit, double Place)>();
        StandIn.OnProcess = plugin => told.Add(plugin.Transport);
        _rig.Get(Ops.Render, Sound(null) with { Bpm = 150, BeatsPerBar = 3 });
        Assert.All(told, t => Assert.Equal((150, 3, 4), (t.Tempo, t.Beats, t.Unit)));
        Assert.All(told, t => Assert.InRange(t.Place, 0, 3));
        Assert.True(told.Max(t => t.Place) > 2.9);             // 4.5 s are 11 beats: whole bars of three
        told.Clear();
        _rig.Get(Ops.Render, Sound(null));
        Assert.All(told, t => Assert.Equal((120, 4, 4), (t.Tempo, t.Beats, t.Unit)));
    }

    [Fact]
    public void One_cancelled_while_it_waits_loads_no_plugin()
    {
        Cancel("a");
        Assert.Throws<OperationCanceledException>(() => _rig.Get(Ops.Render, Sound("a")));
        var note = new RenderNoteArgs(new(_rig.File("synth"), StandIn.ClassId, ""), 60, 0.8, 0.1, _out, new RenderRules(), Name: "b");
        Cancel("b");
        Assert.Throws<OperationCanceledException>(() => _rig.Get(Ops.RenderNote, note));
        Assert.Empty(StandIn.Log);
    }
}
