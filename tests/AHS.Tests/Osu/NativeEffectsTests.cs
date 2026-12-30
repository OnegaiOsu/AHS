using HSAssist.Core.Audio;
using HSAssist.Osu.Effects;

namespace HSAssist.Tests.Osu;

public sealed class NativeEffectsTests
{
    private static AudioBuffer Hit(float peak, int rate = 44100)
    {
        int n = rate / 5;
        var l = new float[n]; var r = new float[n];
        for (int i = 0; i < n; i++)
        {
            float v = (float)(peak * Math.Sin(2 * Math.PI * 200 * i / rate) * Math.Exp(-i / (0.04 * rate)));
            l[i] = v; r[i] = v * 0.5f;
        }
        return new AudioBuffer(rate, [l, r]);
    }

    [Fact]
    public void The_limiter_keeps_every_sample_under_its_ceiling_without_moving_the_attack()
    {
        var input = Hit(1.8f);
        var limiter = new Limiter(new LimiterSettings(CeilingDb: -0.3));
        var output = limiter.Process(input);
        float ceiling = (float)Math.Pow(10, -0.3 / 20);
        Assert.True(output.Channels.Max(c => c.Max(Math.Abs)) <= ceiling + 1e-6f);
        double over = 20 * Math.Log10(input.Channels.Max(c => c.Max(Math.Abs)) / ceiling);
        Assert.Equal(over, limiter.LastReductionDb, 2);                                         // exactly what the peak needs
        int Onset(float[] c) => Array.FindIndex(c, v => Math.Abs(v) > 0.01f);
        Assert.Equal(Onset(input.Channels[0]), Onset(output.Channels[0]));
        Assert.Equal(input.Length, output.Length);
    }

    [Fact]
    public void The_limiters_gain_is_the_least_that_any_peak_ahead_needs()
    {
        // Against the plain way: look at every sample ahead, for each sample.
        var random = new Random(5);
        float[] noise = [.. Enumerable.Range(0, 6000).Select(i => (float)((random.NextDouble() - 0.5) * (i % 900 < 60 ? 5 : 1.5)))];
        var limiter = new Limiter(new LimiterSettings(CeilingDb: -1, ReleaseMs: 5));
        int ahead = (int)(limiter.Settings.LookaheadMs / 1000 * 44100);
        float ceiling = (float)Math.Pow(10, -1 / 20.0), step = 1f / (float)(5.0 / 1000 * 44100), gain = 1;
        var expected = new float[noise.Length];
        for (int i = 0; i < noise.Length; i++)
        {
            float least = noise[i..Math.Min(noise.Length, i + ahead + 1)].Min(x => Math.Abs(x) > ceiling ? ceiling / Math.Abs(x) : 1);
            gain = least < gain ? least : Math.Min(least, gain + step);
            expected[i] = noise[i] * gain;
        }
        Assert.Equal(expected, limiter.Process(new AudioBuffer(44100, [noise])).Channels[0]);
    }

    [Fact]
    public void The_limiter_leaves_a_quiet_sound_alone()
    {
        var input = Hit(0.5f);
        var limiter = new Limiter(new LimiterSettings());
        Assert.Same(input, limiter.Process(input));
        Assert.Equal(0, limiter.LastReductionDb);
    }

    [Fact]
    public void Utility_gain_mono_and_polarity()
    {
        var input = Hit(0.5f);
        var mono = new Utility(new UtilitySettings(GainDb: -6.0206, Mono: true)).Process(input);
        Assert.Equal(mono.Channels[0], mono.Channels[1]);
        int at = 100;
        Assert.Equal((input.Channels[0][at] + input.Channels[1][at]) / 2 * 0.5f, mono.Channels[0][at], 4);
        var flipped = new Utility(new UtilitySettings(InvertRight: true, Width: 1)).Process(input);
        Assert.Equal(-input.Channels[1][at], flipped.Channels[1][at], 5);
        Assert.Equal(input.Channels[0][at], flipped.Channels[0][at], 5);
        Assert.True(new Utility(new UtilitySettings()).Neutral);
    }

    [Fact]
    public void A_limiters_ceiling_can_move_during_a_sound()
    {
        const int rate = 44100;
        var flat = new AudioBuffer(rate, [Enumerable.Repeat(0.9f, rate).ToArray()]);
        // The ceiling from 0 dB (1) to -12 dB (0.5) at half a second.
        var output = NativeDevices.Process(NativeDevices.LimiterPath, NativeDevices.DefaultState(NativeDevices.LimiterPath),
                                           new Dictionary<uint, double> { [0] = 1 }, [(0.5, 0, 0.5)], flat).Channels[0];
        Assert.Equal(0.9f, output[rate / 4], 4);
        Assert.Equal(Math.Pow(10, -12 / 20.0), output[rate * 3 / 4], 4);
        Assert.True(output[rate / 2] <= Math.Pow(10, -12 / 20.0) + 1e-4);        // already down as it starts
    }

    [Fact]
    public void Built_in_devices_read_their_settings_from_json()
    {
        var limiter = Assert.IsType<Limiter>(NativeDevices.Create(NativeDevices.LimiterPath, "{\"ceilingDb\":-1,\"releaseMs\":100}"));
        Assert.Equal(-1, limiter.Settings.CeilingDb);
        var utility = Assert.IsType<Utility>(NativeDevices.Create(NativeDevices.UtilityPath, NativeDevices.DefaultState(NativeDevices.UtilityPath)));
        Assert.True(utility.Neutral);
        Assert.NotEqual(new Utility(new UtilitySettings(GainDb: 1)).Key, utility.Key);
    }
}
