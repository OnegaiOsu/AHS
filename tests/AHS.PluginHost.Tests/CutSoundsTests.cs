using System.Diagnostics;
using AHS.PluginHost.Live;
using AHS.Plugins;
using Xunit.Abstractions;

namespace AHS.PluginHost.Tests;

/// <summary>Sounds that are cut, pitched while they play or give way to others: none of it clicks.</summary>
[Collection("Alone")]
public sealed class CutSoundsTests(ITestOutputHelper output)
{
    private const int Rate = 48000;

    private static LiveHitState Hit(long frame, float[] data, double step = 1, float level = 1) => new(frame, 0, [data, data], 0, data.Length, level, level, step, 1);

    private static LiveMixer Mixer(params LiveHitState[] hits)
    {
        var mixer = new LiveMixer(Rate);
        mixer.Load(new LivePrepared
        {
            Rate = Rate, SongSeconds = 10, Hits = hits,
            Lanes = [new LiveLaneState { Id = "kick", Devices = [], L = new float[LiveMixer.Chunk], R = new float[LiveMixer.Chunk], DelayLine = new float[2] }],
        });
        mixer.SetMix(new LiveMix(1, 1, 1, [], new() { ["kick"] = 1 }, [], null, false));
        return mixer;
    }

    /// <summary>The left side.</summary>
    private static float[] Read(LiveMixer mixer, int frames)
    {
        var buffer = new float[2 * frames];
        for (int at = 0; at < frames; at += LiveMixer.Chunk) mixer.Read(buffer.AsSpan(2 * at, 2 * Math.Min(LiveMixer.Chunk, frames - at)));
        return [.. Enumerable.Range(0, frames).Select(i => buffer[2 * i])];
    }

    private static float Step(float[] x) => Enumerable.Range(1, x.Length - 1).Max(i => Math.Abs(x[i] - x[i - 1]));
    private static float[] Flat(int length, float value) => [.. Enumerable.Repeat(value, length)];

    [Theory]
    [InlineData(1), InlineData(0.5), InlineData(1.7)]
    public void A_voice_that_gives_way_fades_out(double step)
    {
        // The first one plays longest; the 513th sound takes its place.
        var silent = new float[Rate];
        var mixer = Mixer([Hit(0, Flat(Rate, 0.5f), step), .. Enumerable.Range(0, 511).Select(_ => Hit(200, silent)), Hit(900, silent)]);
        mixer.Play(0);
        mixer.Skip();
        var heard = Read(mixer, 2048);
        Assert.Equal(1, mixer.Stolen);
        Assert.Equal(0.5f, heard[899], 3);
        Assert.Equal(0, heard[1100]);
        Assert.InRange(Step(heard[100..]), 0, 0.01f);
    }

    [Fact]
    public void Many_that_give_way_at_once_all_fade_out()
    {
        var mixer = Mixer([.. Enumerable.Range(0, 512).Select(_ => Hit(0, Flat(Rate, 0.001f))), .. Enumerable.Range(0, 512).Select(_ => Hit(900, new float[Rate]))]);
        mixer.Play(0);
        mixer.Skip();
        var heard = Read(mixer, 2048);
        Assert.Equal(0.512f, heard[899], 3);
        Assert.Equal(0, heard[1100], 5);
        Assert.InRange(Step(heard[100..]), 0, 0.01f);
    }

    [Fact]
    public void What_is_heard_over_the_song_gives_way_to_no_hit()
    {
        // Heard longest, but it is a tap; the hits after it take each other's places.
        var mixer = Mixer([.. Enumerable.Range(0, 600).Select(i => Hit(1000 + i, new float[Rate]))]);
        mixer.Play(0);
        Read(mixer, LiveMixer.Chunk);
        var tap = Flat(Rate, 0.25f);
        mixer.Preview([tap, tap], 0, tap.Length, 1, over: true);
        Assert.Equal(0.25f, Read(mixer, 4096)[^1], 3);
        Assert.Equal(89, mixer.Stolen);
    }

    [Theory]
    [InlineData(0.5), InlineData(0.8), InlineData(1.3)]
    public void A_sample_pitched_while_it_plays_keeps_its_tone(double step)
    {
        const double tone = 4000;
        var sine = Enumerable.Range(0, Rate).Select(i => (float)(0.5 * Math.Sin(2 * Math.PI * tone * i / Rate))).ToArray();
        var mixer = Mixer(Hit(0, sine, step));
        mixer.Play(0);
        mixer.Skip();
        var heard = Read(mixer, 8192);
        double off = 0;
        for (int i = 100; i < heard.Length; i++) off = Math.Max(off, Math.Abs(heard[i] - 0.5 * Math.Sin(2 * Math.PI * tone * i * step / Rate)));
        output.WriteLine($"step {step}: {20 * Math.Log10(off / 0.5):0.0} dB");
        Assert.InRange(20 * Math.Log10(off / 0.5), -200, -40);
    }

    [Fact]
    public void A_fade_of_a_sample_slowed_down_has_no_stairs()
    {
        var flat = Flat(4800, 0.5f);
        var mixer = Mixer(Hit(0, flat, 0.25) with { FadeIn = 24, FadeOut = 96 });
        mixer.Play(0);
        mixer.Skip();
        var heard = Read(mixer, 4 * 4800 + 256);
        Assert.Equal(0, heard[0]);
        Assert.InRange(Step(heard), 0, 0.5f / 24 / 4 * 1.1f);          // with stairs it is four times that
    }

    [Fact]
    public void A_preview_of_a_cut_sample_begins_and_ends_without_a_click()
    {
        var wave = Enumerable.Range(0, 9600).Select(i => (float)(0.5 * Math.Cos(2 * Math.PI * 100 * i / Rate))).ToArray();
        var mixer = new LiveMixer(Rate);
        mixer.Preview([wave, wave], 480, 480 + 960, 1);
        mixer.Skip();
        var heard = Read(mixer, 1280);
        Assert.Equal(0, heard[0]);
        Assert.InRange(Step(heard), 0, 0.03f);
        Assert.Equal(wave[480 + 200], heard[200], 4);
        // Whole, it is as it is.
        mixer.Preview([wave, wave], 0, wave.Length, 1);
        mixer.Skip();
        Assert.Equal(0.5f, Read(mixer, 256)[0], 4);
    }

    [Fact]
    public void Giving_way_and_pitching_allocate_nothing()
    {
        var noise = new Random(3);
        var sample = Enumerable.Range(0, Rate).Select(_ => (float)(noise.NextDouble() - 0.5) * 0.01f).ToArray();
        // Twice: the first time some of it is still being compiled.
        foreach (var (name, step, every) in new[] { ("own speed", 1.0, 40), ("pitched", 1.3, 40), ("own speed", 1.0, 40), ("pitched", 1.3, 40) })
        {
            var mixer = Mixer([.. Enumerable.Range(0, 6000).Select(i => Hit(i * every, sample, step))]);
            mixer.Play(0);
            var buffer = new float[2 * LiveMixer.Chunk];
            for (int i = 0; i < 200; i++) mixer.Read(buffer);
            GC.Collect();
            var times = new List<long>(600);
            long t, before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 500; i++) { t = Stopwatch.GetTimestamp(); mixer.Read(buffer); times.Add(Stopwatch.GetTimestamp() - t); }
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
            Assert.True(mixer.Stolen > 1000);
            times.Sort();
            double Ms(double t) => t * 1000 / Stopwatch.Frequency;
            output.WriteLine($"512 voices, {name}: middle {Ms(times[250]):0.000} ms, the longest three {string.Join(", ", times[^3..].Select(t => $"{Ms(t):0.000}"))} ms of {1000.0 * LiveMixer.Chunk / Rate:0.00} ms");
        }
    }
}
