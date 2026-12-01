using HSAssist.Core.Dsp;

namespace HSAssist.Tests.Dsp;

public class FftTests
{
    [Theory]
    [InlineData(8)]
    [InlineData(1024)]
    public void Forward_matches_naive_dft(int n)
    {
        var random = new Random(1);
        var re = Enumerable.Range(0, n).Select(_ => random.NextDouble() - 0.5).ToArray();
        var im = Enumerable.Range(0, n).Select(_ => random.NextDouble() - 0.5).ToArray();
        var (expRe, expIm) = NaiveDft(re, im);

        Fft.ForSize(n).Forward(re, im);

        for (int k = 0; k < n; k++)
        {
            Assert.Equal(expRe[k], re[k], 1e-9);
            Assert.Equal(expIm[k], im[k], 1e-9);
        }
    }

    [Fact]
    public void Inverse_undoes_forward()
    {
        var random = new Random(2);
        var re = Enumerable.Range(0, 256).Select(_ => random.NextDouble()).ToArray();
        var im = new double[256];
        var original = (double[])re.Clone();

        var fft = Fft.ForSize(256);
        fft.Forward(re, im);
        fft.Inverse(re, im);

        for (int i = 0; i < 256; i++)
            Assert.Equal(original[i], re[i], 1e-12);
    }

    private static (double[] Re, double[] Im) NaiveDft(double[] re, double[] im)
    {
        int n = re.Length;
        var outRe = new double[n];
        var outIm = new double[n];
        for (int k = 0; k < n; k++)
            for (int t = 0; t < n; t++)
            {
                double a = -2 * Math.PI * k * t / n;
                outRe[k] += re[t] * Math.Cos(a) - im[t] * Math.Sin(a);
                outIm[k] += re[t] * Math.Sin(a) + im[t] * Math.Cos(a);
            }
        return (outRe, outIm);
    }
}
