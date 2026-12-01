using HSAssist.Core.Audio;
using HSAssist.Core.Dsp;

namespace HSAssist.Core.Refinement;

/// <summary>
/// The feature space the template fit works in, kept identical to the research prototype
/// (hsproto/dsp.py) so its results carry over: mono 22.05 kHz, 1024-point periodic Hann frames
/// every 256 samples (11.6 ms) starting at sample t * 256 (no centring), magnitude scaled by the
/// window sum as scipy.signal.stft does, projected onto 96 triangular mel bands (30 Hz to 10.5 kHz)
/// that each sum to one. Spectrograms are band-major: <c>[band * Frames + frame]</c>.
/// </summary>
public static class MelFeatures
{
    public const int SampleRate = 22050;
    public const int NFft = 1024;
    public const int Hop = 256;
    public const int Bands = 96;
    public const double FrameSeconds = (double)Hop / SampleRate;

    private static readonly Lazy<float[]> Filterbank = new(BuildFilterbank);   // [band, bin]
    private static readonly double[] Window = Enumerable.Range(0, NFft)
        .Select(i => 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / NFft)).ToArray();

    public static int FrameOf(double seconds) => (int)Math.Round(seconds / FrameSeconds);
    public static double TimeOf(int frame) => frame * FrameSeconds;

    /// <summary>Mel magnitude spectrogram of <paramref name="audio"/> (any rate, any channels).</summary>
    public static MelSpectrogram Compute(AudioBuffer audio) =>
        Compute(Resampler.Resample(audio.ToMono(), audio.SampleRate, SampleRate));

    /// <summary>Mel magnitude spectrogram of mono samples already at <see cref="SampleRate"/>.</summary>
    public static MelSpectrogram Compute(float[] mono)
    {
        // As the prototype: NFft zeros appended, frames at t * Hop that fit entirely.
        int frames = mono.Length / Hop + 1;
        int bins = NFft / 2 + 1;
        var fb = Filterbank.Value;
        var mel = new float[Bands * frames];
        double scale = 1.0 / Window.Sum();
        var fft = Fft.ForSize(NFft);

        Parallel.For(0, frames, () => (Re: new double[NFft], Im: new double[NFft], Mag: new double[bins]), (t, _, buffers) =>
        {
            var (re, im, mag) = buffers;
            int origin = t * Hop;
            for (int i = 0; i < NFft; i++)
            {
                int s = origin + i;
                re[i] = s < mono.Length ? mono[s] * Window[i] : 0;
                im[i] = 0;
            }
            fft.Forward(re, im);
            for (int k = 0; k < bins; k++)
                mag[k] = Math.Sqrt(re[k] * re[k] + im[k] * im[k]) * scale;
            for (int b = 0; b < Bands; b++)
            {
                double sum = 0;
                int row = b * bins;
                for (int k = 0; k < bins; k++)
                    sum += fb[row + k] * mag[k];
                mel[b * frames + t] = (float)sum;
            }
            return buffers;
        }, _ => { });
        return new MelSpectrogram(frames, mel);
    }

    private static float[] BuildFilterbank()
    {
        static double HzToMel(double f) => 2595.0 * Math.Log10(1.0 + f / 700.0);
        static double MelToHz(double m) => 700.0 * (Math.Pow(10, m / 2595.0) - 1.0);

        int bins = NFft / 2 + 1;
        double lowMel = HzToMel(30), highMel = HzToMel(10500);
        var edges = Enumerable.Range(0, Bands + 2).Select(i => MelToHz(lowMel + (highMel - lowMel) * i / (Bands + 1))).ToArray();
        var fb = new float[Bands * bins];
        for (int b = 0; b < Bands; b++)
        {
            double lo = edges[b], centre = edges[b + 1], hi = edges[b + 2];
            double sum = 0;
            var row = new double[bins];
            for (int k = 0; k < bins; k++)
            {
                double f = (double)k * SampleRate / 2 / (bins - 1);
                double up = (f - lo) / Math.Max(centre - lo, 1e-9);
                double down = (hi - f) / Math.Max(hi - centre, 1e-9);
                row[k] = Math.Max(0, Math.Min(up, down));
                sum += row[k];
            }
            for (int k = 0; k < bins; k++)
                fb[b * bins + k] = (float)(row[k] / Math.Max(sum, 1e-9));
        }
        return fb;
    }
}

/// <summary>A mel magnitude spectrogram, band-major <c>[band * Frames + frame]</c>.</summary>
public sealed record MelSpectrogram(int Frames, float[] Data)
{
    public int Bands => MelFeatures.Bands;
    public float this[int band, int frame] => Data[band * Frames + frame];
}
