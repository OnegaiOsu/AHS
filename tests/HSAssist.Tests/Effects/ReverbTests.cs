using HSAssist.Core.Audio;
using HSAssist.Core.Effects;
using HSAssist.Osu.Effects;
using static HSAssist.Tests.Effects.EffectSounds;

namespace HSAssist.Tests.Effects;

public sealed class ReverbTests
{
    private static readonly BuiltInEffect Kind = BuiltInEffect.Of("native:reverb")!;

    private static float[][] Impulse(int rate, double seconds, double right = 1)
    {
        var left = new float[(int)(seconds * rate)];
        left[0] = 1;
        return [left, [.. left.Select(x => (float)(x * right))]];
    }

    private static float[][] Answer(string state, int rate = 48000, double seconds = 3, double right = 1) => Stream(Kind.Create(state, rate), Impulse(rate, seconds, right), () => 512);

    /// <summary>How long a sound takes to fall by 60 dB, from what is left of its energy at each moment (Schroeder), between 5 and 35 dB down.</summary>
    private static double Decay(float[] x, int rate)
    {
        var left = new double[x.Length + 1];
        for (int i = x.Length - 1; i >= 0; i--) left[i] = left[i + 1] + (double)x[i] * x[i];
        int At(double db) => Array.FindIndex(left, e => e < left[0] * Math.Pow(10, -db / 10));
        return (At(35) - At(5)) / (double)rate * 2;
    }

    [Theory]
    [InlineData(300, 44100)]
    [InlineData(600, 48000)]
    [InlineData(1500, 44100)]
    [InlineData(2000, 48000)]
    public void Its_tail_falls_by_60_dB_in_the_time_that_is_set(double ms, int rate)
    {
        foreach (double size in (double[])[0, 40, 100])
            Assert.Equal(ms / 1000, Decay(Answer(State(Kind, ("decayMs", ms), ("damping", 0), ("mix", 100), ("size", size)), rate)[0], rate), ms / 1000 * 0.2);
    }

    [Fact]
    public void Damping_takes_the_highs_out_first()
    {
        double Highs(double damping)
        {
            float[] x = Answer(State(Kind, ("damping", damping), ("mix", 100)))[0];
            double sharp = 0, all = 0;
            for (int i = 9601; i < 24000; i++) { sharp += Math.Pow(x[i] - x[i - 1], 2); all += Math.Pow(x[i], 2); }
            return sharp / all;
        }
        double[] by = [Highs(0), Highs(40), Highs(80), Highs(100)];
        Assert.True(by[0] > 3 * by[1] && by[1] > 3 * by[2] && by[2] > by[3], string.Join(' ', by));
    }

    [Fact]
    public void The_pre_delay_holds_the_reverb_back_and_not_the_sound()
    {
        var output = Answer(State(Kind, ("preDelayMs", 50), ("mix", 50)))[0];
        Assert.Equal(1, output[0], 0.001);
        Assert.Equal(0, Peak(output[1..2400]));
        Assert.True(Peak(output[2400..3600]) > 0.01);
    }

    [Fact]
    public void The_mix_adds_the_reverb_first_and_then_takes_the_sound_away()
    {
        double[] dry = [.. ((double[])[0, 20, 50, 75, 100]).Select(mix => (double)Answer(State(Kind, ("mix", mix)), seconds: 0.1)[0][0])];
        Assert.Equal([1, 1, 1, 0.5, 0], dry.Select(x => Math.Round(x, 4)));
        Assert.True(Kind.Create(State(Kind, ("mix", 0)), 48000).Neutral);
        // At 100 % there is about as much of it as of the sound that went in, however long it rings.
        foreach (double ms in (double[])[200, 800, 2000])
        {
            var x = Answer(State(Kind, ("mix", 100), ("decayMs", ms), ("damping", 0)));
            Assert.InRange(Db(Math.Sqrt(x.Sum(c => c.Sum(v => (double)v * v)) / 2)), -2.5, 1.5);
        }
    }

    [Fact]
    public void Its_tail_is_wide_and_whole_in_mono()
    {
        float[][] x = Answer(State(Kind, ("mix", 100), ("decayMs", 1200)));
        double l = 0, r = 0, both = 0, mono = 0;
        for (int i = 2400; i < 60000; i++) { l += x[0][i] * x[0][i]; r += x[1][i] * x[1][i]; both += x[0][i] * x[1][i]; mono += Math.Pow((x[0][i] + x[1][i]) / 2, 2); }
        Assert.InRange(both / Math.Sqrt(l * r), -0.15, 0.15);
        Assert.InRange(10 * Math.Log10(l / r), -1.5, 1.5);
        // Two sides that are nothing alike are 3 dB down in mono; what is against each other would be gone.
        Assert.InRange(10 * Math.Log10(mono / ((l + r) / 2)), -4, -2);
        // Also a sound that is only on one side comes back from both.
        var one = Answer(State(Kind, ("mix", 100), ("decayMs", 1200)), right: 0);
        Assert.InRange(Db(Rms(one[1].AsSpan(2400, 40000)) / Rms(one[0].AsSpan(2400, 40000))), -2, 2);
    }

    [Theory]
    [InlineData(20, 400)]
    [InlineData(40, 600)]
    [InlineData(70, 1200)]
    [InlineData(100, 2000)]
    public void No_tone_and_no_echo_stands_out_of_its_tail(double size, double ms)
    {
        // A metallic ring is a few tones that are left over. In noise the strongest of so many is 10 to 13 dB over the mean.
        const int n = 16384;
        float[] x = Answer(State(Kind, ("mix", 100), ("size", size), ("decayMs", ms), ("damping", 0)))[0];
        // Evenly loud all the way: what is left is what kind of sound it is.
        double fall = Math.Log(1000) / (ms / 1000 * 48000);
        var tail = new double[n];
        for (int i = 0; i < n; i++) tail[i] = x[3000 + i] * Math.Exp(fall * i) * (0.5 - 0.5 * Math.Cos(2 * Math.PI * i / n));
        double[] power = [.. Enumerable.Range(70, 600).Select(k =>
        {
            double re = 0, im = 0;
            for (int i = 0; i < n; i++) { double a = 2 * Math.PI * k * i / n; re += tail[i] * Math.Cos(a); im += tail[i] * Math.Sin(a); }
            return re * re + im * im;
        })];
        Assert.True(10 * Math.Log10(power.Max() / power.Average()) < 14, $"{10 * Math.Log10(power.Max() / power.Average()):0.0} dB");
        // As many samples near nothing and far out as noise has: no gaps with single echoes between them.
        double level = Math.Sqrt(tail.Average(v => v * v));
        Assert.InRange(tail.Average(v => Math.Pow(v / level, 4)), 3, 8);
    }

    [Fact]
    public void The_sound_gets_longer_until_the_tail_is_silent_or_its_time_is_up()
    {
        const int rate = 48000;
        var sound = Snare(rate);
        AudioBuffer Through(string state, Tail tail, out bool cut)
        {
            var effect = new StreamedEffect(Kind, state, tail);
            var output = effect.Process(new AudioBuffer(rate, sound));
            cut = effect.Cut;
            return output;
        }
        string some = Kind.DefaultState, much = State(Kind, ("mix", 60), ("decayMs", 2000));
        var whole = Through(some, new(), out bool cut);
        Assert.False(cut);
        Assert.InRange(whole.Length / (double)rate, 0.6, 1.1);
        // It ends where it stays below the threshold: not before, and not long after.
        Assert.True(Peak([.. whole.Channels.Select(c => c[^200..])]) is < 2e-4 and > 5e-5);
        Assert.True(Through(some, new(ThresholdDb: -60), out _).Length < whole.Length - rate / 20);
        // With a second to ring at most, it is faded out by then.
        var capped = Through(much, new(CapSeconds: 1), out cut);
        Assert.True(cut);
        Assert.Equal(sound[0].Length + rate, capped.Length);
        Assert.True(Peak([.. capped.Channels.Select(c => c[^20..])]) < 1e-3);
        var free = Through(much, new(), out cut);
        Assert.False(cut);
        Assert.True(free.Length > capped.Length + rate / 2);
        Assert.Equal(free.Channels[0][..(sound[0].Length + rate / 2)], capped.Channels[0][..(sound[0].Length + rate / 2)]);
        // No tail is wanted at all.
        Assert.Equal(sound[0].Length, Through(much, new(CapSeconds: 0), out cut).Length);
    }

    [Fact]
    public void One_channel_becomes_two_and_a_reverb_that_is_not_mixed_in_leaves_it_as_it_was()
    {
        var mono = new AudioBuffer(48000, [Snare(48000)[0]]);
        Assert.Equal(2, new StreamedEffect(Kind, "").Process(mono).ChannelCount);
        Assert.Same(mono, new StreamedEffect(Kind, State(Kind, ("mix", 0))).Process(mono));
    }

    [Fact]
    public void How_long_it_rings_is_known_beforehand()
    {
        string state = State(Kind, ("decayMs", 900), ("preDelayMs", 100));
        Assert.Equal(0.1 + 1.2, Kind.Rings(state, 80, []), 6);
        Assert.Equal(0.1 + 2 * 80 / 60.0, Kind.Rings(state, 80, [Reverb.Decay]), 6);
        Assert.Equal(0, Kind.Rings(State(Kind, ("mix", 0)), 80, []));
        // And it is not less than it takes.
        double takes = new StreamedEffect(Kind, state).Process(new AudioBuffer(48000, Snare(48000))).Length / 48000.0 - 0.35;
        Assert.InRange(takes, 0.5, 1.3);
    }

    [Fact]
    public void Turning_the_room_while_it_rings_neither_clicks_nor_bends_the_tail()
    {
        const int rate = 48000;
        foreach (uint id in (uint[])[Reverb.Size, Reverb.Decay, Reverb.Damping, Reverb.PreDelay, Reverb.Mix])
        {
            string state = State(Kind, ("size", 30), ("mix", 50));
            var output = Stream(Kind.Create(state, rate), Sine(rate, 100, 0.25, 1.5), () => 480, [.. Enumerable.Range(0, 40).Select(i => (24000 + i * 480, id, i / 39.0))])[0];
            double high = Enumerable.Range(20000, output.Length - 20000).Max(i => Math.Abs(output[i] - 2.0 * output[i - 1] + output[i - 2]));
            Assert.True(high < 0.004, $"{Kind.Parameters[(int)id].Title}: {high}");
        }
    }
}
