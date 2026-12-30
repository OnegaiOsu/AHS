using HSAssist.Core.Effects;
using static HSAssist.Tests.Effects.EffectSounds;

namespace HSAssist.Tests.Effects;

public sealed class TransientShaperTests
{
    private const int Rate = 48000;
    private static readonly BuiltInEffect Kind = BuiltInEffect.Of("native:transient")!;

    private static double Level(float[] x, double fromMs, double toMs) => Db(Rms(x.AsSpan((int)(fromMs * Rate / 1000), (int)((toMs - fromMs) * Rate / 1000))));

    /// <summary>How much louder a stretch of the hit became, dB.</summary>
    private static double Change(float[] before, float[] after, double fromMs, double toMs) => Level(after, fromMs, toMs) - Level(before, fromMs, toMs);

    [Fact]
    public void Attack_works_on_the_start_of_a_hit_and_sustain_on_what_follows()
    {
        var hit = Snare(Rate, 0.4);
        float[] sharp = Export(Kind, State(Kind, ("attack", 80)), hit, Rate)[0], soft = Export(Kind, State(Kind, ("attack", -80)), hit, Rate)[0];
        Assert.InRange(Change(hit[0], sharp, 1, 8), 5, 13);
        Assert.InRange(Change(hit[0], soft, 1, 8), -13, -5);
        Assert.InRange(Change(hit[0], sharp, 120, 300), -1, 1);
        Assert.InRange(Change(hit[0], soft, 120, 300), -1, 1);
        float[] full = Export(Kind, State(Kind, ("sustain", 80)), hit, Rate)[0], tight = Export(Kind, State(Kind, ("sustain", -80)), hit, Rate)[0];
        Assert.InRange(Change(hit[0], full, 150, 300), 6, 20);
        Assert.InRange(Change(hit[0], tight, 150, 300), -20, -6);
        Assert.InRange(Change(hit[0], full, 0, 8), -0.5, 0.5);
        Assert.InRange(Change(hit[0], tight, 0, 8), -0.5, 0.5);
    }

    [Fact]
    public void A_quiet_hit_is_shaped_as_a_loud_one()
    {
        string state = State(Kind, ("attack", 60), ("sustain", -50));
        float[] loud = Export(Kind, state, Snare(Rate, 0.9), Rate)[0], quiet = Export(Kind, state, Snare(Rate, 0.009), Rate)[0];
        Assert.All(Enumerable.Range(0, 9600), i => Assert.Equal(loud[i], quiet[i] * 100, 0.002));
    }

    [Fact]
    public void A_quiet_hit_after_a_loud_one_keeps_its_own_shape()
    {
        // 12 dB down, 200 ms later: what the first one's tail was given does not land on it.
        string state = State(Kind, ("attack", 50), ("sustain", 80));
        float[] first = Snare(Rate, 0.8, 0.2)[0], second = Snare(Rate, 0.2, 0.2)[0];
        float[] both = [.. first, .. second];
        float[] after = Export(Kind, state, [both, both], Rate)[0], alone = Export(Kind, state, [second, second], Rate)[0];
        Assert.InRange(Peak(after[first.Length..]) / Peak(alone), 0.7, 1.4);
    }

    [Fact]
    public void The_waves_of_a_low_kick_are_no_hits_of_their_own()
    {
        // 45 Hz that falls slowly: turned by the same amount all the way along each wave, it stays a sine.
        float[] tone = [.. Enumerable.Range(0, Rate / 2).Select(i => (float)(0.8 * Math.Sin(2 * Math.PI * 45 * i / Rate) * Math.Exp(-i / (0.15 * Rate))))];
        float[] output = Export(Kind, State(Kind, ("attack", 100), ("sustain", 60)), [tone, tone], Rate)[0];
        double was = double.NaN;
        for (int i = 4800; i < 16000; i++)
        {
            if (Math.Abs(tone[i]) < 0.02) continue;
            double gain = Db(output[i] / tone[i]);
            if (!double.IsNaN(was)) Assert.True(Math.Abs(gain - was) < 0.4, $"{gain - was:0.00} dB at {i}");
            was = gain;
        }
    }

    [Fact]
    public void Left_and_right_are_turned_together_and_as_it_is_added_nothing_is()
    {
        var hit = Snare(Rate);
        var output = Export(Kind, State(Kind, ("attack", 100), ("sustain", 40)), hit, Rate);
        Assert.All(Enumerable.Range(0, 10000), i => Assert.Equal(output[0][i] * 0.8, output[1][i], 0.0001));
        var fresh = Stream(Kind.Create(Kind.DefaultState, Rate), hit, () => 99);
        Assert.Equal(hit[0], fresh[0]);
        Assert.Equal(-6, Change(hit[0], Export(Kind, State(Kind, ("outputDb", -6)), hit, Rate)[0], 0, 300), 0.01);
    }
}
