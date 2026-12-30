using System.Numerics;
using HSAssist.Core.Effects;
using static HSAssist.Tests.Effects.EffectSounds;

namespace HSAssist.Tests.Effects;

public sealed class EqualizerTests
{
    private static readonly BuiltInEffect Eq = BuiltInEffect.Of("native:eq")!;

    /// <summary>What a bell, a shelf and a low cut are as analog filters, dB.</summary>
    private static double Bell(double hz, double centre, double db, double octaves)
    {
        double a = Math.Pow(10, db / 40), q = Math.Sqrt(Math.Pow(2, octaves)) / (Math.Pow(2, octaves) - 1);
        var s = new Complex(0, hz / centre);
        return Db(((s * s + s * a / q + 1) / (s * s + s / (a * q) + 1)).Magnitude);
    }

    private static double HighShelf(double hz, double corner, double db)
    {
        double a = Math.Pow(10, db / 40), r = Math.Sqrt(a), q = Math.Sqrt(0.5);
        var s = new Complex(0, hz / corner);
        return Db((a * (a * s * s + r / q * s + 1) / (s * s + r / q * s + a)).Magnitude);
    }

    private static double LowShelf(double hz, double corner, double db) => HighShelf(corner * corner / hz, corner, db);

    private static double LowCut(double hz, double corner) => -10 * Math.Log10(1 + Math.Pow(corner / hz, 4));

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    public void Each_band_is_the_analog_filter_it_stands_for(int rate)
    {
        foreach (double hz in (double[])[40, 100, 250, 1000, 2500, 6000, 10000])
        {
            Assert.Equal(LowCut(hz, 120), GainAt(Eq, State(Eq, ("lowCutHz", 120)), hz, rate), 0.1);
            Assert.Equal(LowShelf(hz, 150, 6), GainAt(Eq, State(Eq, ("lowDb", 6), ("lowHz", 150)), hz, rate), 0.1);
            Assert.Equal(Bell(hz, 1000, 9, 1.5), GainAt(Eq, State(Eq, ("midDb", 9)), hz, rate), 0.1);
            Assert.Equal(Bell(hz, 3000, -12, 0.7), GainAt(Eq, State(Eq, ("midDb", -12), ("midHz", 3000), ("midWidth", 0.7)), hz, rate), 0.15);
            Assert.Equal(HighShelf(hz, 8000, -5), GainAt(Eq, State(Eq, ("highDb", -5)), hz, rate), 0.2);
        }
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    public void The_highest_bands_are_not_squeezed_against_half_the_sample_rate(int rate)
    {
        // The usual digital filters are 5 dB and more off here.
        foreach (double hz in (double[])[8000, 12000, 15000, 18000])
        {
            Assert.Equal(Bell(hz, 10000, 9, 1), GainAt(Eq, State(Eq, ("midDb", 9), ("midHz", 10000), ("midWidth", 1)), hz, rate), 0.6);
            Assert.Equal(HighShelf(hz, 10000, 8), GainAt(Eq, State(Eq, ("highDb", 8), ("highHz", 10000)), hz, rate), 0.4);
        }
    }

    [Fact]
    public void Its_bands_add_up_and_the_curve_the_card_draws_is_what_is_heard()
    {
        string state = State(Eq, ("lowCutHz", 60), ("lowDb", 4), ("midDb", -8), ("midHz", 700), ("highDb", 5), ("highHz", 6000));
        foreach (double hz in (double[])[30, 80, 200, 700, 3000, 9000, 16000])
        {
            double drawn = Equalizer.GainDb(Eq.Settings(state), hz, 48000);
            Assert.Equal(drawn, GainAt(Eq, state, hz, 48000), 0.1);
            Assert.Equal(LowCut(hz, 60) + LowShelf(hz, 100, 4) + Bell(hz, 700, -8, 1.5) + HighShelf(hz, 6000, 5), drawn, 0.3);
        }
    }

    [Fact]
    public void As_it_is_added_it_changes_nothing()
    {
        Assert.True(Eq.Create(Eq.DefaultState, 48000).Neutral);
        var sound = Snare(48000);
        var output = Stream(Eq.Create(Eq.DefaultState, 48000), sound, () => 100);
        Assert.Equal(sound[0], output[0]);
        Assert.Equal(sound[1], output[1]);
        // A frequency or a width does nothing while its gain is 0; the low cut does, from its first Hz on.
        Assert.True(Eq.Create(State(Eq, ("midHz", 300), ("midWidth", 3)), 48000).Neutral);
        Assert.False(Eq.Create(State(Eq, ("lowCutHz", 11)), 48000).Neutral);
    }

    [Theory]
    [InlineData("lowCutHz", 10, 2000)]
    [InlineData("lowDb", -15, 15)]
    [InlineData("midDb", -15, 15)]
    [InlineData("midHz", 100, 12000)]
    [InlineData("highDb", -15, 15)]
    public void A_control_that_is_thrown_over_does_not_click(string key, double from, double to)
    {
        // In a low tone a click is what is far above it.
        var x = Eq.Parameters.Single(p => p.Key == key);
        string state = State(Eq, ("midDb", key == "midHz" ? 12 : 0), (key, from));
        var output = Stream(Eq.Create(state, 48000), Sine(48000, 100, 0.25), () => 64, (24000, x.Id, x.Normalized(to)))[0];
        double high = 0, was = 0, before = 0;
        for (int i = 20000; i < 30000; i++)
        {
            // What two differences leave of it: 100 Hz is 75 dB down there.
            double bend = output[i] - 2 * was + before;
            if (i > 20002) high = Math.Max(high, Math.Abs(bend));
            (before, was) = (was, output[i]);
        }
        Assert.True(high < 0.004, $"{Db(high):0.0} dB");
    }
}
