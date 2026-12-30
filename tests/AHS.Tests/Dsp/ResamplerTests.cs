using HSAssist.Core.Audio;

namespace HSAssist.Tests.Dsp;

public class ResamplerTests
{
    [Fact]
    public void Click_stays_at_the_same_time()
    {
        // Timing must survive resampling exactly: a click at 1.000 s stays at 1.000 s.
        var input = new float[48000 * 2];
        input[48000] = 1f;
        var output = Resampler.Resample(input, 48000, 44100);

        int peak = Array.IndexOf(output, output.Max());
        Assert.Equal(44100, peak);
    }

    [Fact]
    public void Low_sine_passes_with_unit_gain()
    {
        var input = Enumerable.Range(0, 44100).Select(i => (float)Math.Sin(2 * Math.PI * 440 * i / 44100.0)).ToArray();
        var output = Resampler.Resample(input, 44100, 22050);

        float peak = output.Skip(2000).Take(18000).Max();
        Assert.InRange(peak, 0.99f, 1.01f);
    }

    [Fact]
    public void Content_above_the_new_nyquist_is_removed()
    {
        var input = Enumerable.Range(0, 44100).Select(i => (float)Math.Sin(2 * Math.PI * 15000 * i / 44100.0)).ToArray();
        var output = Resampler.Resample(input, 44100, 22050);

        float peak = output.Skip(2000).Take(18000).Max(Math.Abs);
        Assert.True(peak < 1e-3f, $"15 kHz leaked through at {peak}");
    }
}
