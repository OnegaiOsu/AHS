using HSAssist.Core.Effects;
using HSAssist.PluginHost.Live;
using HSAssist.Plugins;

namespace HSAssist.PluginHost.Tests;

/// <summary>The built-in effects in live playback: an edit does not cut what rings in them, and they ring on after Stop.</summary>
public sealed class EffectPlaybackTests : IDisposable
{
    private const int Rate = 48000;
    private readonly string _wav = Path.Combine(Path.GetTempPath(), $"hsassist-effect-{Guid.NewGuid():N}.wav");
    private readonly LiveEngine _engine = new(null);

    public EffectPlaybackTests()
    {
        using (var writer = new NAudio.Wave.WaveFileWriter(_wav, NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2)))
            writer.WriteSamples(Hit(), 0, Hit().Length);
        _engine.Open(new LiveOutput("offline", SampleRate: Rate));
        _engine.SetMix(new(1, 1, 1, [], new() { ["snare"] = 1 }, [], null, false, Limit: false));
    }

    public void Dispose()
    {
        _engine.Dispose();
        File.Delete(_wav);
    }

    /// <summary>A tenth of a second of a tone that falls, the same on both sides (a sample for each in turn).</summary>
    private static float[] Hit() => [.. Enumerable.Range(0, Rate / 10).SelectMany(i => { float x = (float)(0.5 * Math.Sin(2 * Math.PI * 700 * (i + 1) / Rate) * Math.Exp(-i / 1500.0)); return (float[])[x, x]; })];

    private void Load(string path, string state, bool off = false, List<LiveCurve>? curves = null, params double[] times) =>
        _engine.Load(new(null, [], [new LiveLane("snare", [new LiveDevice("d", path, "", state, off)], Curves: curves)],
                         [.. times.Select(t => new LiveHit(t, 0, _wav, 0, Rate / 10, 1, 1, 1, 1))], [], 4, 20));

    private float[] Read(double seconds)
    {
        var all = new float[2 * (int)(seconds * Rate)];
        for (int at = 0; at < all.Length; at += 960) _engine.MixerForProbe.Read(all.AsSpan(at, Math.Min(960, all.Length - at)));
        return [.. Enumerable.Range(0, all.Length / 2).Select(i => all[2 * i])];
    }

    private static string Settings(string path, params (int Id, double Value)[] set)
    {
        var kind = BuiltInEffect.Of(path)!;
        double[] values = kind.Settings("");
        foreach (var (id, value) in set) values[id] = value;
        return kind.State(values);
    }

    private static double Peak(IEnumerable<float> x) => x.Max(v => (double)Math.Abs(v));

    [Fact]
    public void Playback_makes_each_effect_from_its_path_and_runs_the_exports_code()
    {
        foreach (var kind in BuiltInEffect.All)
        {
            string state = kind.State([.. kind.Parameters.Select(x => x.Value(0.7))]);
            var processor = NativeProcessor.Create(kind.Path, state, Rate)!;
            var effect = kind.Create(state, Rate);
            Assert.Equal(effect.Latency, processor.Latency);
            float[] hit = [.. Hit().Where((_, i) => i % 2 == 0)], l = [.. hit], r = [.. hit], wantedL = [.. hit], wantedR = [.. hit];
            processor.Set(0, 0.2);
            effect.Set(0, 0.2);
            // Only the frames asked for.
            processor.Process(l, r, 4000);
            effect.Process(wantedL.AsSpan(0, 4000), wantedR.AsSpan(0, 4000));
            Assert.Equal(wantedL, l);
            Assert.Equal(wantedR, r);
            processor.Reset();
        }
        Assert.Null(NativeProcessor.Create("native:other", "", Rate));
    }

    [Fact]
    public void A_reverb_rings_on_after_the_hit_and_after_stop_and_a_jump()
    {
        Load("native:reverb", Settings("native:reverb", (Reverb.Decay, 1500), (Reverb.Mix, 50)), times: 0.1);
        _engine.Play(new(0));
        Read(0.3);
        Assert.True(Peak(Read(0.1)) > 0.005);          // the hit is over
        _engine.Stop();
        Assert.True(Peak(Read(0.2)) > 0.002);
        _engine.Play(new(5));
        Assert.True(Peak(Read(0.1)) > 0.001);
        Read(4);
        Assert.Equal(0, Peak(Read(0.1)));
    }

    [Fact]
    public void Turning_a_control_does_not_cut_the_tail_and_what_follows_has_the_new_setting()
    {
        string wet = Settings("native:reverb", (Reverb.Decay, 1500), (Reverb.Mix, 50)), wetter = Settings("native:reverb", (Reverb.Decay, 1500), (Reverb.Mix, 60));
        Load("native:reverb", wet, times: [0.1, 5]);
        _engine.Play(new(0));
        Read(0.3);
        double before = Peak(Read(0.05));
        Load("native:reverb", wetter, times: [0.1, 5]);
        Assert.InRange(Peak(Read(0.05)), before * 0.5, before * 1.2);
        // The hit at 5 s, when nothing rings any more, is the effect's as it is made with the new setting.
        Read(4.4);
        float[] later = Read(1);
        var fresh = BuiltInEffect.Of("native:reverb")!.Create(wetter, Rate);
        float[] l = [.. Hit().Where((_, i) => i % 2 == 0), .. new float[20000]], r = [.. l];
        fresh.Process(l, r);
        int start = Array.FindIndex(later, x => x != 0);
        Assert.All(Enumerable.Range(0, 20000), i => Assert.Equal(l[i], later[start + i], 1e-4));
    }

    [Fact]
    public void An_effect_that_was_off_starts_without_what_was_in_it()
    {
        string wet = Settings("native:reverb", (Reverb.Decay, 2000), (Reverb.Mix, 100));
        Load("native:reverb", wet, times: 0.1);
        _engine.Play(new(0));
        Read(0.3);
        Load("native:reverb", wet, off: true, times: 0.1);
        Read(3);
        Load("native:reverb", wet, times: 0.1);
        Assert.Equal(0, Peak(Read(0.5)));
    }

    [Fact]
    public void A_control_whose_automation_is_deleted_goes_back_to_its_setting()
    {
        string open = Settings("native:filter", (PassFilter.Cutoff, 20000), (PassFilter.Resonance, 0));
        Load("native:filter", open, curves: [new("d", PassFilter.Cutoff, [0], [0], [], 0)], times: [0.1, 1, 2]);
        _engine.Play(new(0));
        Assert.True(Peak(Read(0.3)) < 0.02);           // shut at 20 Hz
        // Another control turned meanwhile: the automated one stays where its curve has it.
        Load("native:filter", Settings("native:filter", (PassFilter.Cutoff, 20000), (PassFilter.Resonance, 1)), curves: [new("d", PassFilter.Cutoff, [0], [0], [], 0)], times: [0.1, 1, 2]);
        Assert.True(Peak(Read(1)) < 0.02);
        Load("native:filter", open, times: [0.1, 1, 2]);
        Assert.True(Peak(Read(1)) > 0.3);
    }

    [Fact]
    public void The_saturators_delay_is_taken_out()
    {
        foreach (bool off in (bool[])[true, false])
        {
            Load("native:saturator", Settings("native:saturator"), off, times: 0.1);
            _engine.Play(new(0));
            float[] output = Read(0.3);
            // Playback hears everything as late as its slowest track: that and no more.
            Assert.InRange(Array.FindIndex(output, x => Math.Abs(x) > 0.02), 4800, 4800 + 45);
            _engine.Stop();
            Read(0.1);
        }
    }
}
