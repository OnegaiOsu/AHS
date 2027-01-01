using AHS.Core.Audio;
using AHS.Osu.Effects;

namespace AHS.Tests.Osu;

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

    /// <summary>An even sound with one peak in it, and what a limiter makes of it as its gain at each sample.</summary>
    private static double[] GainsAround(double peak, LimiterSettings settings)
    {
        var x = Enumerable.Repeat(0.1f, 44100).ToArray();
        x[10000] = (float)peak;
        var output = new Limiter(settings).Process(new AudioBuffer(44100, [x])).Channels[0];
        return [.. output.Select((v, i) => v / (double)x[i])];
    }

    [Fact]
    public void The_limiter_turns_down_step_by_step_over_its_look_ahead()
    {
        // 6 dB over the ceiling, looked ahead for 66 samples.
        var gains = GainsAround(2, new LimiterSettings(0));
        Assert.Equal(0.5, gains[10000], 4);
        Assert.Equal(1, gains[10000 - 67], 6);
        Assert.InRange(gains[10000 - 33], 0.7, 0.8);
        for (int i = 9900; i <= 10000; i++) Assert.InRange(gains[i - 1] - gains[i], -1e-6, 0.5 / 66 + 1e-4);
    }

    [Theory]
    [InlineData(1.1), InlineData(2), InlineData(8)]
    public void The_limiter_recovers_as_smoothly_from_a_small_peak_as_from_a_large_one(double peak)
    {
        var gains = GainsAround(peak, new LimiterSettings(0, ReleaseMs: 60));
        double held = 1 - gains[10000];
        // What is left of it after a third of the release time and after all of it.
        Assert.InRange((1 - gains[10000 + 882]) / held, 0.33, 0.40);
        Assert.InRange((1 - gains[10000 + 2646]) / held, 0.03, 0.07);
        Assert.Equal(0.1f, (float)(gains[^1] * 0.1f));
    }

    [Fact]
    public void The_limiters_gain_is_the_least_that_any_peak_ahead_needs()
    {
        // Against the plain way: look at every sample ahead, for each sample.
        var random = new Random(5);
        float[] noise = [.. Enumerable.Range(0, 6000).Select(i => (float)((random.NextDouble() - 0.5) * (i % 900 < 60 ? 5 : 1.5)))];
        var limiter = new Limiter(new LimiterSettings(CeilingDb: -1, ReleaseMs: 5));
        int ahead = (int)(limiter.Settings.LookaheadMs / 1000 * 44100);
        float ceiling = (float)Math.Pow(10, -1 / 20.0);
        double back = 1 - Math.Exp(-3 / (5.0 / 1000 * 44100)), gain = 1;
        // Before the sound there is silence: it starts turned down when it starts with a peak.
        double Least(int i) => Enumerable.Range(i, ahead + 1).Where(k => k >= 0 && k < noise.Length).Select(k => Math.Abs(noise[k]) > ceiling ? ceiling / Math.Abs(noise[k]) : 1).DefaultIfEmpty(1).Min();
        var output = limiter.Process(new AudioBuffer(44100, [noise])).Channels[0];
        for (int i = 0; i < noise.Length; i++)
        {
            gain = Math.Min(Enumerable.Range(i - ahead, ahead + 1).Average(Least), gain + (1 - gain) * back);
            Assert.InRange(output[i] - noise[i] * gain, -3e-5, 3e-5);
            Assert.True(Math.Abs(output[i]) <= ceiling);
        }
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
