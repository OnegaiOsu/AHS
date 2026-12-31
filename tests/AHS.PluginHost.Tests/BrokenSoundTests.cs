using AHS.Plugins;
using AHS.PluginHost.Live;
using NAudio.Wave;

namespace AHS.PluginHost.Tests;

/// <summary>A plug-in that puts something in its sound that is no number, or one no sound has: silence there, and nothing after it breaks.</summary>
[Collection("NativeSeams")]
public sealed class BrokenSoundTests : IDisposable
{
    private const int Rate = 48000;
    private readonly Rig _rig = new();
    private readonly string _in, _out;

    public BrokenSoundTests()
    {
        _in = Path.Combine(Path.GetDirectoryName(_rig.File("fx"))!, "in.wav");
        _out = Path.ChangeExtension(_in, ".out.wav");
    }

    public void Dispose() => _rig.Dispose();

    /// <summary>An even sound with one sample that says where the plug-in breaks.</summary>
    private void Sound(int marked)
    {
        var sound = new float[2 * Rate];
        Array.Fill(sound, 0.25f);
        if (marked >= 0) sound[2 * marked] = 0.9f;
        using var writer = new WaveFileWriter(_in, WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2));
        writer.WriteSamples(sound, 0, sound.Length);
    }

    /// <summary>The first of them breaks its left side where the mark is, at one sample.</summary>
    private static void Breaks(float with, List<float> heard) => StandIn.OnSound = (plugin, sound) =>
    {
        if (plugin.Number > 1) { heard.AddRange(sound[0]); heard.AddRange(sound[1]); return; }
        int at = Array.IndexOf(sound[0], 0.9f);
        if (at >= 0) sound[0][at] = with;
    };

    private RenderDevice Device(string name) => new(_rig.File(name), StandIn.ClassId, "");

    [Theory]
    [InlineData(float.NaN), InlineData(float.PositiveInfinity), InlineData(float.NegativeInfinity), InlineData(1e20f)]
    public void In_an_exported_sound_it_is_silenced_at_that_plugin_and_named(float with)
    {
        Sound(marked: 5000);
        var heard = new List<float>();
        Breaks(with, heard);
        var result = _rig.Get(Ops.Render, new RenderArgs([Device("first"), Device("second")], _in, _out, new RenderRules(Rate: Rate)));
        Assert.All(heard, x => Assert.InRange(x, 0, 0.9f));
        var audio = ChainRenderer.Read(_out).Audio;
        // The block of both sides, and only that one.
        int from = 5000 / 512 * 512;
        foreach (var side in audio)
            for (int i = 0; i < Rate; i++) Assert.Equal(i >= from && i < from + 512 ? 0 : 0.25f, side[i]);
        Assert.InRange((double)result!["peakDb"]!, -12.1, -12);
        Assert.Equal("[0]", result["broken"]?.ToJsonString());
    }

    [Fact]
    public void A_sound_that_is_whole_stays_as_it_is_and_names_nobody()
    {
        Sound(marked: 5000);
        StandIn.OnSound = (_, sound) => { foreach (var side in sound) for (int i = 0; i < side.Length; i++) side[i] *= 40; };       // loud is not broken
        var result = _rig.Get(Ops.Render, new RenderArgs([Device("first")], _in, _out, new RenderRules(Rate: Rate)));
        Assert.Equal(36, ChainRenderer.Read(_out).Audio[0][5000], 4);
        Assert.Null(result!["broken"]);
    }

    [Theory]
    [InlineData(float.NaN), InlineData(float.PositiveInfinity), InlineData(1e20f)]
    public void In_playback_the_rest_goes_on(float with)
    {
        Sound(marked: 5000);
        var heard = new List<float>();
        Breaks(with, heard);
        var arrangement = new LiveArrangement(null, [], [new LiveLane("lane", [_rig.Device("first"), new("eq", "native:reverb", "", "", false), _rig.Device("second")])],
            [new LiveHit(0, 0, _in, 0, Rate, 1, 1, 1, 1)], [], 4, 2);
        _rig.Get(Ops.LiveRender, new LiveRenderArgs(arrangement, new LiveMix(1, 1, 1, [], [], [], null, false), 0, 1, _out, SampleRate: Rate));
        Assert.All(heard, x => Assert.InRange(x, -2, 2));
        var audio = ChainRenderer.Read(_out).Audio;
        Assert.All(audio, side => Assert.All(side, x => Assert.InRange(x, -1, 1)));
        Assert.All(audio, side => Assert.True(Math.Abs(side[10000]) > 0.1));
    }

    [Theory]
    [InlineData(1, true), InlineData(0.5, true), InlineData(1, false)]
    public void A_broken_file_does_not_silence_what_comes_after_it(double speed, bool limit)
    {
        float[] song = [.. Enumerable.Range(0, 2 * Rate).Select(i => (float)(0.5 * Math.Sin(i * 0.02)))], broken = [.. song];
        broken[20000] = float.NaN;
        broken[20001] = float.PositiveInfinity;
        float[] Play(float[] of)
        {
            var mixer = new LiveMixer(Rate) { Offline = true };
            mixer.Load(new LivePrepared { Rate = Rate, Song = [of, of], SongSeconds = 2 });
            mixer.SetMix(new LiveMix(1, 1, 1, [], [], [], null, false, Limit: limit, Speed: speed));
            mixer.Play(0);
            var all = new float[2 * Rate];
            for (int at = 0; at < all.Length; at += 480) mixer.Read(all.AsSpan(at, 480));
            // A preview of one too.
            mixer.Preview([broken, broken], 0, 30000, 1);
            var preview = new float[2 * 24000];
            mixer.Read(preview);
            Assert.All(preview, x => Assert.InRange(x, -1, 1));
            Assert.True(preview[^4000..].Max() > 0.4);
            return all;
        }
        float[] whole = Play(song), output = Play(broken);
        Assert.All(output, x => Assert.InRange(x, -1, 1));
        Assert.Equal(whole[..30000], output[..30000]);
        if (speed == 1) Assert.Equal(whole[50000..], output[50000..]);
        else Assert.True(output[90000..].Max() > 0.4);
    }
}
