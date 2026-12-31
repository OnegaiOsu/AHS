using System.Diagnostics;
using AHS.Core.Audio;
using AHS.Core.Dsp;
using Xunit.Abstractions;

namespace AHS.Tests.Audio;

/// <summary>Slowing down gives the same samples as the plain way of working it out (<see cref="PlainStretch"/>), and its work comes in small parts.</summary>
[Collection("Alone")]
public sealed class TimeStretchTests(ITestOutputHelper output)
{
    /// <summary>Tones that come and go, noise and clicks, other ones on each side.</summary>
    private static float[] Music(int rate, double seconds)
    {
        var random = new Random(5);
        var sound = new float[2 * (int)(seconds * rate)];
        for (int i = 0; i < sound.Length / 2; i++)
        {
            double t = i / (double)rate, note = 220 * Math.Pow(2, (int)(t * 4) % 7 / 12.0), fade = Math.Exp(-(t * 4 % 1) * 3);
            double click = i % (rate / 5) is var c && c < 200 ? (random.NextDouble() - 0.5) * Math.Exp(-c / 40.0) : 0;
            double hiss = (random.NextDouble() - 0.5) * 0.02;
            sound[2 * i] = (float)(0.3 * fade * Math.Sin(2 * Math.PI * note * t) + 0.1 * Math.Sin(2 * Math.PI * 1000 * t) + click + hiss);
            sound[2 * i + 1] = (float)(0.2 * fade * Math.Sin(2 * Math.PI * note * 1.5 * t) + 0.5 * click - hiss);
        }
        return sound;
    }

    private const int Part = 64;

    [Theory]
    [InlineData(44100), InlineData(48000), InlineData(96000), InlineData(192000)]
    public void The_same_samples_come_out(int rate)
    {
        float[] sound = Music(rate, 2);
        foreach (double speed in (double[])[0.5, 0.6, 0.75, 0.9, 1])
            foreach (int frames in (int[])[128, 256, 480, 1024])
            {
                var plain = new PlainStretch(rate);
                var real = new TimeStretch(rate);
                plain.Start(speed); real.Start(speed);
                float[] expected = new float[2 * frames], got = new float[2 * frames];
                long putPlain = 0, putReal = 0, compared = 0;
                double loudest = 0;
                while (true)
                {
                    for (; putPlain < plain.Wants(frames); putPlain += Part) { if (2 * (putPlain + Part) > sound.Length) goto end; plain.Write(sound.AsSpan((int)(2 * putPlain), 2 * Part)); }
                    plain.Read(expected);
                    // As playback does it: no more than four times as much as comes out, and silence until enough is in.
                    bool has;
                    do
                    {
                        for (int left = 4 * frames / Part; left > 0 && putReal < real.Wants(frames); left--, putReal += Part) { if (2 * (putReal + Part) > sound.Length) goto end; real.Write(sound.AsSpan((int)(2 * putReal), 2 * Part)); }
                        has = real.Has(frames);
                        real.Read(got);
                    } while (!has);
                    for (int i = 0; i < got.Length; i++)
                    {
                        if (BitConverter.SingleToInt32Bits(expected[i]) != BitConverter.SingleToInt32Bits(got[i]) && (expected[i] != 0 || got[i] != 0))
                            Assert.Fail($"{rate} Hz, speed {speed}, {frames} frames: sample {compared + i} is {got[i]:r}, not {expected[i]:r}");
                        loudest = Math.Max(loudest, Math.Abs(got[i]));
                    }
                    compared += got.Length;
                }
                end:
                Assert.True(compared > 2 * rate, $"only {compared}");
                Assert.True(loudest > 0.2);
            }
    }

    [Theory]
    [InlineData(8), InlineData(1024), InlineData(4096), InlineData(16384)]
    public void The_spectrum_is_the_same_to_the_last_bit(int size)
    {
        var random = new Random(size);
        double[] re = [.. Enumerable.Range(0, size).Select(_ => random.NextDouble() - 0.5)], im = [.. Enumerable.Range(0, size).Select(_ => random.NextDouble() - 0.5)];
        double[] plainRe = [.. re], plainIm = [.. im];
        Fft.ForSize(size).Forward(re, im); PlainFft.ForSize(size).Forward(plainRe, plainIm);
        Assert.Equal(plainRe, re); Assert.Equal(plainIm, im);
        Fft.ForSize(size).Inverse(re, im); PlainFft.ForSize(size).Inverse(plainRe, plainIm);
        Assert.Equal(plainRe, re); Assert.Equal(plainIm, im);
    }

    [Fact]
    public void Each_callback_works_out_one_long_spectrum_at_most()
    {
        foreach (int rate in (int[])[44100, 48000, 96000, 192000])
            foreach (double speed in (double[])[0.5, 0.6, 0.75, 0.9])
                foreach (int frames in (int[])[64, 128, 256])
                {
                    var stretch = new TimeStretch(rate);
                    stretch.Start(speed);
                    float[] part = new float[2 * Part], buffer = new float[2 * frames];
                    long put = 0, most = 0;
                    for (int i = 0; i < 4 * rate / 10 / frames; i++)
                    {
                        long before = stretch.Transforms;
                        for (int left = 4 * frames / Part; left > 0 && put < stretch.Wants(frames); left--, put += Part) stretch.Write(part);
                        stretch.Read(buffer);
                        if (i > rate / 5 / frames) most = Math.Max(most, stretch.Transforms - before);
                    }
                    Assert.True(most == 1, $"{rate} Hz, speed {speed}, {frames} frames: {most}");
                }
    }

    [Fact]
    public void The_longest_callback_is_much_shorter_than_with_all_the_work_at_once()
    {
        foreach (int rate in (int[])[44100, 48000, 96000, 192000])
        {
            float[] sound = Music(rate, 2);
            foreach (int frames in (int[])[128, 256])
                foreach (double speed in (double[])[0.5, 0.75])
                {
                    double plain = double.MaxValue, real = double.MaxValue, plainStart = double.MaxValue, realStart = double.MaxValue;
                    // The best of several rounds: what else the computer does is not what is measured.
                    for (int round = 0; round < 5; round++)
                    {
                        var (a, b) = (new PlainStretch(rate), new TimeStretch(rate));
                        a.Start(speed); b.Start(speed);
                        var (first, rest) = Longest(sound, frames, a.Wants, a.Write, a.Read);
                        (plainStart, plain) = (Math.Min(plainStart, first), Math.Min(plain, rest));
                        (first, rest) = Longest(sound, frames, b.Wants, b.Write, b.Read);
                        (realStart, real) = (Math.Min(realStart, first), Math.Min(real, rest));
                    }
                    output.WriteLine($"{rate} Hz, {frames} frames ({frames * 1e6 / rate:0} us), speed {speed}: longest {plain:0} us before, {real:0} us now; at the start {plainStart:0} and {realStart:0} us");
                    Assert.True(real < 0.6 * plain, $"{rate} Hz, {frames} frames, speed {speed}: {real:0} us, all at once {plain:0} us");
                }
        }
    }

    private delegate void Writes(ReadOnlySpan<float> sound);
    private delegate void Reads(Span<float> sound);

    /// <summary>The longest callback, microseconds: in the first tenth of a second, and after it.</summary>
    private static (double Start, double Later) Longest(float[] sound, int frames, Func<int, long> wants, Writes write, Reads read)
    {
        var buffer = new float[2 * frames];
        long put = 0, start = 0, rest = 0;
        for (int i = 0, first = sound.Length / 2 / 20 / frames; ; i++)
        {
            long began = Stopwatch.GetTimestamp();
            for (int left = 4 * frames / Part; left > 0 && put < wants(frames); left--, put += Part)
            {
                if (2 * (put + Part) > sound.Length) return (start * 1e6 / Stopwatch.Frequency, rest * 1e6 / Stopwatch.Frequency);
                write(sound.AsSpan((int)(2 * put), 2 * Part));
            }
            read(buffer);
            long took = Stopwatch.GetTimestamp() - began;
            if (i < first) start = Math.Max(start, took); else rest = Math.Max(rest, took);
        }
    }

    [Fact]
    public void Nothing_is_allocated()
    {
        float[] sound = Music(48000, 2), buffer = new float[256];
        var stretch = new TimeStretch(48000);
        stretch.Start(0.5);
        long put = 0, before = 0;
        for (int i = 0; i < 1000; i++)
        {
            if (i == 200) before = GC.GetAllocatedBytesForCurrentThread();
            for (; put < stretch.Wants(128); put += Part) stretch.Write(sound.AsSpan((int)(2 * put), 2 * Part));
            stretch.Read(buffer);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
