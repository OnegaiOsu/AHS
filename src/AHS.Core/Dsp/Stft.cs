namespace HSAssist.Core.Dsp;

public enum PadMode
{
    Reflect,
    Constant,
}

public enum WindowShape
{
    /// <summary>torch.hann_window default: 0.5 - 0.5 cos(2 pi n / N).</summary>
    PeriodicHann,
    /// <summary>numpy.hanning: 0.5 - 0.5 cos(2 pi n / (N - 1)).</summary>
    SymmetricHann,
}

/// <summary>Parameters spelled the way <c>torch.stft</c> spells them, so model contracts map one to one.</summary>
public sealed record StftSettings(
    int NFft,
    int HopLength,
    int? WinLength = null,
    bool Center = true,
    PadMode PadMode = PadMode.Reflect,
    bool Normalized = false,
    WindowShape Window = WindowShape.PeriodicHann)
{
    public int WindowLength => WinLength ?? NFft;
    public int Bins => NFft / 2 + 1;
}

/// <summary>
/// A one-sided complex spectrogram for one channel. Values are stored bin-major,
/// <c>[bin * Frames + frame]</c>, which is the memory layout of a <c>[F, T]</c> tensor.
/// </summary>
public sealed class Spectrogram
{
    public Spectrogram(int bins, int frames)
    {
        Bins = bins;
        Frames = frames;
        Real = new float[bins * frames];
        Imag = new float[bins * frames];
    }

    public Spectrogram(int bins, int frames, float[] real, float[] imag)
    {
        if (real.Length != bins * frames || imag.Length != bins * frames)
            throw new ArgumentException("Spectrogram data does not match its shape.");
        Bins = bins;
        Frames = frames;
        Real = real;
        Imag = imag;
    }

    public int Bins { get; }
    public int Frames { get; }
    public float[] Real { get; }
    public float[] Imag { get; }
}

/// <summary>
/// Short-time Fourier transform matching <c>torch.stft</c> / <c>torch.istft</c>
/// (and librosa.stft, given the matching window and padding).
/// </summary>
public sealed class Stft
{
    private readonly double[] _window;   // length NFft, zero-padded and centred like torch
    private readonly Fft _fft;

    public Stft(StftSettings settings)
    {
        Settings = settings;
        _fft = Fft.ForSize(settings.NFft);
        _window = new double[settings.NFft];
        int win = settings.WindowLength;
        int offset = (settings.NFft - win) / 2;
        int period = settings.Window == WindowShape.SymmetricHann ? win - 1 : win;
        for (int i = 0; i < win; i++)
            _window[offset + i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / period);
    }

    public StftSettings Settings { get; }

    public int FrameCount(int signalLength)
    {
        int padded = Settings.Center ? signalLength + Settings.NFft : signalLength;
        return 1 + (padded - Settings.NFft) / Settings.HopLength;
    }

    public Spectrogram Forward(ReadOnlySpan<float> signal)
    {
        int nFft = Settings.NFft, hop = Settings.HopLength;
        int pad = Settings.Center ? nFft / 2 : 0;
        int frames = FrameCount(signal.Length);
        var spec = new Spectrogram(Settings.Bins, frames);
        double norm = Settings.Normalized ? 1.0 / Math.Sqrt(nFft) : 1.0;

        var re = new double[nFft];
        var im = new double[nFft];
        for (int t = 0; t < frames; t++)
        {
            int origin = t * hop - pad;
            for (int i = 0; i < nFft; i++)
            {
                re[i] = SampleAt(signal, origin + i) * _window[i];
                im[i] = 0;
            }
            _fft.Forward(re, im);
            for (int k = 0; k < Settings.Bins; k++)
            {
                spec.Real[k * frames + t] = (float)(re[k] * norm);
                spec.Imag[k * frames + t] = (float)(im[k] * norm);
            }
        }
        return spec;
    }

    /// <summary>Inverse STFT by windowed overlap-add, trimmed or zero-padded to <paramref name="length"/>.</summary>
    public float[] Inverse(Spectrogram spec, int length)
    {
        int nFft = Settings.NFft, hop = Settings.HopLength;
        if (spec.Bins != Settings.Bins)
            throw new ArgumentException($"Expected {Settings.Bins} bins, got {spec.Bins}.");

        int frames = spec.Frames;
        int fullLength = nFft + hop * (frames - 1);
        var sum = new double[fullLength];
        var envelope = new double[fullLength];
        double norm = Settings.Normalized ? Math.Sqrt(nFft) : 1.0;

        var re = new double[nFft];
        var im = new double[nFft];
        for (int t = 0; t < frames; t++)
        {
            for (int k = 0; k < Settings.Bins; k++)
            {
                re[k] = spec.Real[k * frames + t] * norm;
                im[k] = spec.Imag[k * frames + t] * norm;
            }
            for (int k = Settings.Bins; k < nFft; k++)   // Hermitian mirror for a real signal
            {
                re[k] = re[nFft - k];
                im[k] = -im[nFft - k];
            }
            _fft.Inverse(re, im);
            int origin = t * hop;
            for (int i = 0; i < nFft; i++)
            {
                sum[origin + i] += re[i] * _window[i];
                envelope[origin + i] += _window[i] * _window[i];
            }
        }

        int start = Settings.Center ? nFft / 2 : 0;
        var output = new float[length];
        for (int i = 0; i < length; i++)
        {
            int j = start + i;
            if (j >= fullLength) break;
            output[i] = envelope[j] > 1e-11 ? (float)(sum[j] / envelope[j]) : 0f;
        }
        return output;
    }

    private float SampleAt(ReadOnlySpan<float> signal, int index)
    {
        if ((uint)index < (uint)signal.Length)
            return signal[index];
        if (Settings.PadMode == PadMode.Constant)
            return 0;
        return signal[Reflect(index, signal.Length)];
    }

    /// <summary>Reflect padding without repeating the edge sample, as numpy/torch "reflect".</summary>
    internal static int Reflect(int index, int length)
    {
        if (length == 1) return 0;
        int period = 2 * (length - 1);
        int m = index % period;
        if (m < 0) m += period;
        return m < length ? m : period - m;
    }
}
