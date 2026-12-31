using System.Reflection;
using AHS.PluginHost.Live;
using AHS.Plugins;
using NAudio.Wave;

namespace AHS.PluginHost.Tests;

/// <summary>The song rendered on playback's own engine: a render in everything but the plug-ins it uses.</summary>
[Collection("NativeSeams")]
public sealed class SongRenderTests : IDisposable
{
    private const int Rate = 48000;
    private readonly Rig _rig = new();
    private readonly string _wav;
    private readonly LiveArrangement _song;
    private static readonly LiveMix Mix = new(1, 1, 1, [], [], [], null, false, Limit: false);

    public SongRenderTests()
    {
        _wav = Path.ChangeExtension(_rig.File("song"), ".wav");
        _song = new(null, [], [new LiveLane("lane", [_rig.Device("fx")])], [], [], 4, 1);
    }

    public void Dispose() { StandIn.OnProcess = null; _rig.Dispose(); }

    /// <summary>Playback as it is after the output of a device was let go (there is no device here).</summary>
    private LiveMixer Playback(int rate)
    {
        var mixer = new LiveMixer(rate) { CountDropouts = true };
        typeof(LiveEngine).GetField("_mixer", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(_rig.Plugins.Live, mixer);
        _rig.Get(Ops.LiveLoad, _song);
        return mixer;
    }

    private void Render(string? name = null) => _rig.Get(Ops.LiveRender, new LiveRenderArgs(_song, Mix, 0, 1, _wav, OnLive: true, SampleRate: Rate, Name: name));

    /// <summary>A plug-in in playback is stopped after 5 s, one in a render after a minute (<see cref="HangWatch"/>).</summary>
    [Fact]
    public void Its_plugins_have_the_time_of_a_render_and_nothing_counts_as_a_dropout()
    {
        var mixer = Playback(Rate);
        int played = 0, rendered = 0;
        StandIn.OnProcess = _ =>
        {
            if (Trail.Record.InPlayback.Plugin >= 0) played++;
            if (Trail.Record.InRender.Plugin >= 0) rendered++;
            if (played + rendered == 20) Thread.Sleep(100);
        };
        Render();
        Assert.Equal(0, played);
        Assert.True(rendered > 100, $"{rendered} blocks");
        Assert.Equal((0, 0), (mixer.Late, mixer.Overrun));
        Assert.Single(StandIn.All);
        Assert.False(mixer.Rendering);
    }

    /// <summary>However it ends, playback has its own time limit after it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void One_that_is_stopped_or_fails_leaves_playback_as_it_was(bool stopped)
    {
        var mixer = Playback(Rate);
        bool during = false, once = false;
        StandIn.OnProcess = _ =>
        {
            during |= mixer.Rendering;
            if (once) return;
            once = true;
            if (stopped) _rig.Plugins.HandleFast(Ops.CancelRender, System.Text.Json.JsonSerializer.SerializeToNode(new CancelRenderArgs("song"), Protocol.Json));
        };
        if (!stopped) Directory.CreateDirectory(_wav);          // it can't be written
        Assert.ThrowsAny<Exception>(() => Render("song"));
        Assert.True(during);
        Assert.False(mixer.Rendering);
        int played = 0;
        StandIn.OnProcess = _ => { if (Trail.Record.InPlayback.Plugin >= 0) played++; };
        mixer.Play(0);
        mixer.Read(new float[1024]);
        mixer.Stop();
        Assert.True(played > 0);
    }

    /// <summary>The process was started again meanwhile, and its output opened at another rate: the arrangement is not for that one.</summary>
    [Fact]
    public void At_another_rate_it_has_an_engine_of_its_own()
    {
        Playback(16000);
        Render();
        using var made = new WaveFileReader(_wav);
        Assert.Equal((Rate, 1.0), (made.WaveFormat.SampleRate, Math.Round(made.TotalTime.TotalSeconds, 2)));
        Assert.Equal(2, StandIn.All.Count);
    }
}
