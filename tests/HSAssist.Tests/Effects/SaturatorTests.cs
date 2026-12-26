using HSAssist.Core.Effects;
using static HSAssist.Tests.Effects.EffectSounds;

namespace HSAssist.Tests.Effects;

public sealed class SaturatorTests
{
    private static readonly BuiltInEffect Kind = BuiltInEffect.Of("native:saturator")!;

    /// <summary>What there is at a frequency of a tone that went in, as an amplitude (over a whole second: every Hz fits).</summary>
    private static double At(float[] x, double hz, int rate)
    {
        double re = 0, im = 0;
        int from = x.Length - rate;
        for (int i = 0; i < rate; i++) { double a = 2 * Math.PI * hz * i / rate; re += x[from + i] * Math.Cos(a); im += x[from + i] * Math.Sin(a); }
        return 2 * Math.Sqrt(re * re + im * im) / rate;
    }

    [Theory]
    [InlineData(0, 0.95)]
    [InlineData(12, 0.95)]
    [InlineData(36, 0.95)]
    [InlineData(6, 0.3)]
    public void A_low_tone_follows_its_curve(double drive, double level)
    {
        const int rate = 48000;
        double gain = Math.Pow(10, drive / 20);
        foreach (int hard in (int[])[0, 1])
        {
            var tone = Sine(rate, 100, level, 0.1);
            var kind = Kind.Create(State(Kind, ("driveDb", drive), ("curve", hard), ("outputDb", 0)), rate);
            var output = Stream(kind, tone, () => 256)[0];
            for (int i = 1000; i < 4000; i++)
            {
                double x = tone[0][i] * gain, wanted = hard == 1 ? Math.Clamp(x, -1, 1) : x / Math.Sqrt(1 + x * x);
                // Where the clipped tone has its corners, a sample is the mean around it.
                if (Math.Abs(Math.Abs(x) - 1) > 0.02 * gain) Assert.Equal(wanted, output[i + kind.Latency], 0.02);
            }
        }
    }

    [Fact]
    public void What_it_adds_above_the_audible_range_does_not_fold_down()
    {
        const int rate = 48000;
        // 5 kHz: its seventh and ninth harmonics would fold to 13 and 3 kHz. (Its fifth, to 23 kHz, nobody hears.)
        foreach (var (drive, hard, most) in ((double, int, double)[])[(6, 0, -75), (18, 0, -60), (18, 1, -55)])
        {
            var output = Stream(Kind.Create(State(Kind, ("driveDb", drive), ("curve", hard)), rate), Sine(rate, 5000, 0.7, 1.2), () => 500)[0];
            double tone = At(output, 5000, rate);
            foreach (double hz in (double[])[13000, 3000]) Assert.True(Db(At(output, hz, rate) / tone) < most, $"{drive} dB, {hz} Hz: {Db(At(output, hz, rate) / tone):0} dB");
            Assert.InRange(Db(At(output, 15000, rate) / tone), -40, -8);        // the third harmonic is there
        }
    }

    [Fact]
    public void Its_delay_is_told_and_taken_out_of_the_export()
    {
        var click = new float[2000];
        click[100] = 0.5f;
        string state = State(Kind, ("driveDb", 0), ("outputDb", 0));
        float[] export = Export(Kind, state, [click, click], 48000)[0];
        Assert.Equal(100, Array.IndexOf(export, export.Max()));
        float[] played = Stream(Kind.Create(state, 48000), [click, click], () => 128)[0];
        Assert.Equal(100 + Kind.Create(state, 48000).Latency, Array.IndexOf(played, played.Max()));
        // Mixed with the dry sound the two lie on each other: nothing is hollowed out.
        Assert.Equal(0, GainAt(Kind, State(Kind, ("driveDb", 0), ("outputDb", 0), ("mix", 50)), 6000, 48000, level: 0.01), 0.1);
    }

    [Fact]
    public void As_it_is_added_a_drum_is_about_as_loud_as_before()
    {
        var sound = Snare(48000);
        float[] output = Export(Kind, Kind.DefaultState, sound, 48000)[0];
        Assert.InRange(Db(Rms(output.AsSpan(0, 5000)) / Rms(sound[0].AsSpan(0, 5000))), -1.5, 1.5);
        Assert.NotEqual(sound[0][..5000], output[..5000]);
        Assert.True(Peak(output) < Peak(sound));       // the peaks are rounded
    }
}
