using HSAssist.Core.Dsp;

namespace HSAssist.Tests.Dsp;

public class StftTests
{
    [Theory]
    [InlineData(2048, 512, false)]
    [InlineData(4096, 1024, true)]
    [InlineData(1024, 441, true)]
    public void Inverse_reconstructs_the_signal(int nFft, int hop, bool normalized)
    {
        var random = new Random(3);
        var signal = Enumerable.Range(0, 44100).Select(_ => (float)(random.NextDouble() * 2 - 1)).ToArray();
        var stft = new Stft(new StftSettings(nFft, hop, Normalized: normalized));

        var spec = stft.Forward(signal);
        var back = stft.Inverse(spec, signal.Length);

        Assert.Equal(stft.FrameCount(signal.Length), spec.Frames);
        Assert.Equal(nFft / 2 + 1, spec.Bins);
        for (int i = 0; i < signal.Length; i++)
            Assert.Equal(signal[i], back[i], 1e-4f);
    }

    [Fact]
    public void Sine_peaks_in_its_bin()
    {
        const int nFft = 1024, rate = 44100;
        int bin = 40;
        double freq = bin * (double)rate / nFft;
        var signal = Enumerable.Range(0, rate).Select(i => (float)Math.Sin(2 * Math.PI * freq * i / rate)).ToArray();
        var spec = new Stft(new StftSettings(nFft, 256)).Forward(signal);

        int frame = spec.Frames / 2;
        int peak = Enumerable.Range(0, spec.Bins)
            .MaxBy(k => Math.Abs(spec.Real[k * spec.Frames + frame]) + Math.Abs(spec.Imag[k * spec.Frames + frame]));
        Assert.Equal(bin, peak);
    }

    [Theory]
    [InlineData(-1, 5, 1)]
    [InlineData(-4, 5, 4)]
    [InlineData(5, 5, 3)]
    [InlineData(8, 5, 0)]
    public void Reflect_padding_matches_numpy(int index, int length, int expected) =>
        Assert.Equal(expected, Stft.Reflect(index, length));
}
