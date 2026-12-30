using HSAssist.Core.Effects;
using static HSAssist.Tests.Effects.EffectSounds;

namespace HSAssist.Tests.Effects;

public sealed class BitcrusherTests
{
    private const int Rate = 48000;
    private static readonly BuiltInEffect Kind = BuiltInEffect.Of("native:bitcrusher")!;

    [Theory]
    [InlineData(1, 3)]
    [InlineData(2, 5)]
    [InlineData(4, 17)]
    [InlineData(8, 257)]
    public void Fewer_bits_leave_fewer_levels(double bits, int levels)
    {
        float[] output = Export(Kind, State(Kind, ("bits", bits), ("rateHz", 48000)), Sine(Rate, 97, 1), Rate)[0];
        Assert.Equal(levels, output.Distinct().Count());
        Assert.InRange(Peak(output), 0.99, 1.01);
    }

    [Fact]
    public void A_lower_rate_holds_each_value()
    {
        float[] output = Export(Kind, State(Kind, ("bits", 16), ("rateHz", 8000)), Sine(Rate, 300, 0.9), Rate)[0];
        // From the first frame that is not silent on.
        Assert.All(Enumerable.Range(0, 7000), i => Assert.Equal(output[i * 6 + 1], output[i * 6 + 6]));
        Assert.NotEqual(output[7], output[6]);
        // 3 kHz at a rate of 8 comes back at 5: that is what it is for.
        Assert.InRange(GainOf(5000), -8, -2);
        double GainOf(double hz)
        {
            float[] x = Export(Kind, State(Kind, ("bits", 16), ("rateHz", 8000)), Sine(Rate, 3000, 0.5), Rate)[0];
            double re = 0, im = 0;
            for (int i = 0; i < Rate; i++) { re += x[i] * Math.Cos(2 * Math.PI * hz * i / Rate); im += x[i] * Math.Sin(2 * Math.PI * hz * i / Rate); }
            return Db(2 * Math.Sqrt(re * re + im * im) / Rate / 0.5);
        }
    }

    [Fact]
    public void Its_highest_rate_holds_nothing_whatever_the_engine_runs_at()
    {
        foreach (int rate in (int[])[44100, 48000, 96000])
        {
            var sound = Snare(rate);
            float[] output = Export(Kind, State(Kind, ("bits", 16), ("rateHz", 48000)), sound, rate)[0];
            Assert.All(Enumerable.Range(0, 5000), i => Assert.Equal(sound[0][i], output[i], 1.0 / 60000));
        }
    }

    [Fact]
    public void Every_hit_comes_out_the_same_and_the_mix_brings_the_sound_back()
    {
        var hit = Snare(Rate);
        float[] twice = [.. hit[0], .. new float[20011], .. hit[0]];
        var output = Stream(Kind.Create(Kind.DefaultState, Rate), [twice, twice], () => 333)[0];
        Assert.Equal(output[..hit[0].Length], output[(hit[0].Length + 20011)..]);
        Assert.True(Kind.Create(State(Kind, ("mix", 0)), Rate).Neutral);
        float[] half = Export(Kind, State(Kind, ("mix", 50)), hit, Rate)[0], whole = Export(Kind, Kind.DefaultState, hit, Rate)[0];
        Assert.All(Enumerable.Range(0, 5000), i => Assert.Equal((hit[0][i] + whole[i]) / 2, half[i], 1e-5));
    }
}
