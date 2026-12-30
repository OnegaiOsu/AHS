using System.Numerics;
using HSAssist.Core.Effects;
using static HSAssist.Tests.Effects.EffectSounds;

namespace HSAssist.Tests.Effects;

public sealed class PassFilterTests
{
    private static readonly BuiltInEffect Filter = BuiltInEffect.Of("native:filter")!;

    /// <summary>The analog filter: low, band or high pass, two poles (12 dB an octave).</summary>
    private static double Analog(int type, double hz, double cutoff, double q, int rate)
    {
        // The digital one has all of the analog one's frequencies below half the rate: its cutoff is exact.
        double Warp(double f) => Math.Tan(Math.PI * f / rate);
        var s = new Complex(0, Warp(hz) / Warp(cutoff));
        var over = s * s + s / q + 1;
        return Db(((type switch { 0 => 1, 1 => s / q, _ => s * s }) / over).Magnitude);
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    public void It_passes_what_its_type_says(int rate)
    {
        foreach (double cutoff in (double[])[100, 1000, 8000])
            for (int type = 0; type < 3; type++)
                foreach (double hz in (double[])[50, 300, 1000, 5000, 15000])
                {
                    string state = State(Filter, ("type", type), ("cutoffHz", cutoff), ("resonance", 0));
                    double wanted = Analog(type, hz, cutoff, Math.Sqrt(0.5), rate);
                    if (wanted > -70) Assert.Equal(wanted, GainAt(Filter, state, hz, rate), 0.1);
                    Assert.Equal(wanted, PassFilter.GainDb(Filter.Settings(state), hz, rate), 0.01);
                }
    }

    [Fact]
    public void Its_resonance_lifts_the_cutoff_by_up_to_22_dB()
    {
        string At(double resonance) => State(Filter, ("cutoffHz", 1000), ("resonance", resonance));
        Assert.Equal(-3, GainAt(Filter, At(0), 1000, 48000), 0.05);
        Assert.Equal(21.6, GainAt(Filter, At(100), 1000, 48000), 0.1);
        Assert.InRange(GainAt(Filter, At(50), 1000, 48000), 8, 11);
        Assert.Equal(0, GainAt(Filter, At(100), 40, 48000), 0.1);        // the lows stay
    }

    [Fact]
    public void As_it_is_added_it_takes_only_the_highs()
    {
        Assert.Equal(0, GainAt(Filter, Filter.DefaultState, 500, 48000), 0.5);
        Assert.InRange(GainAt(Filter, Filter.DefaultState, 12000, 48000), -30, -15);
    }

    [Fact]
    public void A_sweep_through_the_whole_range_stays_smooth_and_in_bounds()
    {
        const int rate = 48000;
        var cutoff = Filter.Parameters[1];
        for (int type = 0; type < 3; type++)
        {
            string state = State(Filter, ("type", type), ("cutoffHz", 20), ("resonance", 60));
            // Up and down five times a second, set every 5 ms as automation does.
            (int, uint, double)[] moves = [.. Enumerable.Range(1, 199).Select(i => (i * rate / 200, cutoff.Id, 0.5 - 0.5 * Math.Cos(2 * Math.PI * 5 * i / 200)))];
            var output = Stream(Filter.Create(state, rate), Sine(rate, 110, 0.25), () => 480, moves)[0];
            Assert.True(Peak(output) < 0.25 * 6);
            // Steps of the cutoff would be heard as a buzz of 200 Hz and up: what is far above the tone stays far below it.
            double high = Enumerable.Range(2, output.Length - 2).Max(i => Math.Abs(output[i] - 2.0 * output[i - 1] + output[i - 2]));
            Assert.True(high < 0.01, $"type {type}: {high}");
        }
    }

    [Fact]
    public void Another_type_fades_in()
    {
        var output = Stream(Filter.Create(State(Filter, ("cutoffHz", 1000)), 48000), Sine(48000, 100, 0.25), () => 64, (24120, 0, 1), (36120, 0, 0.5))[0];
        double jump = Enumerable.Range(20000, 28000 - 100).Max(i => Math.Abs((double)output[i] - output[i - 1]));
        Assert.True(jump < 0.01, $"{jump}");
        Assert.True(Rms(output.AsSpan(30000, 4800)) < 0.004);       // a high pass now
    }
}
