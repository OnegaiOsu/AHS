using AHS.Core.Audio;
using AHS.Core.IO;
using AHS.Osu;

namespace AHS.Tests.Osu;

/// <summary>A sample whose start is cut away begins without a click, and nothing else about it changes.</summary>
public sealed class CutStartTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ahs-cut").FullName;
    public void Dispose() => Directory.Delete(_folder, true);

    private static float[] Tone(double hz, int length, int rate = 48000) => [.. Enumerable.Range(0, length).Select(i => (float)(0.8 * Math.Cos(2 * Math.PI * hz * i / rate)))];
    private static float[] Cut(float[] data, SampleTrim trim, int rate = 48000) => SampleBouncer.Trim(new AudioBuffer(rate, [data]), trim).Channels[0];

    [Fact]
    public void A_start_cut_away_in_the_middle_of_a_wave_fades_in()
    {
        var tone = Tone(100, 9600);
        var cut = Cut(tone, new(10));                  // on a crest
        Assert.Equal(0, cut[0]);
        Assert.InRange(Enumerable.Range(1, cut.Length - 1).Max(i => Math.Abs(cut[i] - cut[i - 1])), 0, 0.04f);
        Assert.Equal(tone[(480 + 24)..], cut[24..]);         // half a millisecond, no more
    }

    [Fact]
    public void A_start_that_is_not_cut_stays_as_it_is()
    {
        var tone = Tone(100, 9600);
        Assert.Equal(tone[0], Cut(tone, new(0, 100))[0]);
        Assert.Equal(tone, Cut(tone, new(0, 0, 1e-12)));
    }

    [Theory]
    [InlineData(2), InlineData(6), InlineData(12), InlineData(40)]
    public void A_cut_right_before_the_attack_leaves_it_whole(int before)
    {
        // Almost silent up to a snap that is there at once.
        var data = new float[4800];
        for (int i = 0; i < 960; i++) data[i] = 0.002f;
        for (int i = 0; i < 2000; i++) data[960 + i] = (float)(0.9 * Math.Cos(2 * Math.PI * 1500 * i / 48000) * Math.Exp(-i / 200.0));
        var cut = Cut(data, new((960 - before) / 48.0));
        Assert.Equal(0, cut[0]);
        Assert.Equal(data[960..], cut[before..]);
    }

    [Fact]
    public void Only_sounds_with_a_cut_start_have_other_names()
    {
        string file = Path.Combine(_folder, "hat.wav"), cache = Path.Combine(_folder, "bounce");
        File.WriteAllBytes(file, [1, 2, 3, 4]);
        string Name(double pan, double pitch, SampleTrim? trim, string? chain = null) => Path.GetFileName(SampleBouncer.PathFor(file, pan, pitch, cache, trim, chain));
        Assert.Equal(["hat-p0.5-t0-ad3ce4485155332b.wav", "hat-p0-t3-89a932d96b0c0ab9.wav", "hat-p0-t0-fx-a26931904c6aee1e.wav"], new[] { Name(0.5, 0, null), Name(0, 3, new(0, 70, -6)), Name(0, 0, new(0, 0, 2), "chain") });
    }
}
