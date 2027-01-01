using System.Buffers;
using System.Numerics;

namespace AHS.Core.Dsp;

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

    public Spectrogram Forward(ReadOnlyMemory<float> signal)
    {
        var spec = new Spectrogram(Settings.Bins, FrameCount(signal.Length));
        Forward(signal, spec.Real, spec.Imag, Settings.Bins);
        return spec;
    }

    /// <summary>Forward transform of the lowest <paramref name="bins"/> bins, written to <c>[bin * frames + frame]</c>.</summary>
    public void Forward(ReadOnlyMemory<float> signal, Memory<float> real, Memory<float> imag, int bins)
    {
        int nFft = Settings.NFft, hop = Settings.HopLength;
        int pad = Settings.Center ? nFft / 2 : 0;
        int frames = FrameCount(signal.Length);
        double norm = Settings.Normalized ? 1.0 / Math.Sqrt(nFft) : 1.0;

        // The frames don't depend on each other. Several are worked out before they are written, because
        // neighbouring frames lie side by side and the bins of one frame far apart.
        Parallel.For(0, (frames + Together - 1) / Together, () => new Work(nFft, bins), (block, _, work) =>
        {
            var samples = signal.Span;
            int first = block * Together, count = Math.Min(Together, frames - first);
            for (int t = 0; t < count; t++)
            {
                Windowed(samples, (first + t) * hop - pad, work.Re);
                Array.Clear(work.Im);
                _fft.Forward(work.Re, work.Im);
                int at = t * bins;
                for (int k = 0; k < bins; k++)
                {
                    work.Real[at + k] = (float)(work.Re[k] * norm);
                    work.Imag[at + k] = (float)(work.Im[k] * norm);
                }
            }
            Span<float> toReal = real.Span, toImag = imag.Span;
            for (int k = 0; k < bins; k++)
            {
                var r = toReal.Slice(k * frames + first, count);
                var i = toImag.Slice(k * frames + first, count);
                for (int t = 0; t < count; t++)
                {
                    r[t] = work.Real[t * bins + k];
                    i[t] = work.Imag[t * bins + k];
                }
            }
            return work;
        }, _ => { });
    }

    /// <summary>Inverse STFT by windowed overlap-add, trimmed or zero-padded to <paramref name="length"/>.</summary>
    public float[] Inverse(Spectrogram spec, int length)
    {
        if (spec.Bins != Settings.Bins)
            throw new ArgumentException($"Expected {Settings.Bins} bins, got {spec.Bins}.");
        return Inverse(spec.Real, spec.Imag, spec.Bins, spec.Frames, length);
    }

    /// <summary>The same from the lowest <paramref name="bins"/> bins; those above are zero.</summary>
    public float[] Inverse(ReadOnlySpan<float> real, ReadOnlySpan<float> imag, int bins, int frames, int length)
    {
        int nFft = Settings.NFft, hop = Settings.HopLength;
        if (bins > Settings.Bins || real.Length != bins * frames || imag.Length != bins * frames)
            throw new ArgumentException("Spectrogram data does not match its shape.");

        int fullLength = nFft + hop * (frames - 1);
        double norm = Settings.Normalized ? Math.Sqrt(nFft) : 1.0;
        double[] envelope = EnvelopeOf(frames);
        double[] sum = ArrayPool<double>.Shared.Rent(fullLength);
        try
        {
            Array.Clear(sum, 0, fullLength);
            var work = new Work(nFft, bins);
            double[] re = work.Re, im = work.Im;
            for (int first = 0; first < frames; first += Together)
            {
                int count = Math.Min(Together, frames - first);
                for (int k = 0; k < bins; k++)
                {
                    var r = real.Slice(k * frames + first, count);
                    var i = imag.Slice(k * frames + first, count);
                    for (int t = 0; t < count; t++)
                    {
                        work.Real[t * bins + k] = r[t];
                        work.Imag[t * bins + k] = i[t];
                    }
                }
                for (int t = 0; t < count; t++)
                {
                    int at = t * bins;
                    for (int k = 0; k < bins; k++)
                    {
                        re[k] = work.Real[at + k] * norm;
                        im[k] = work.Imag[at + k] * norm;
                    }
                    Array.Clear(re, bins, Settings.Bins - bins);
                    Array.Clear(im, bins, Settings.Bins - bins);
                    for (int k = Settings.Bins; k < nFft; k++)   // Hermitian mirror for a real signal
                    {
                        re[k] = re[nFft - k];
                        im[k] = -im[nFft - k];
                    }
                    _fft.Inverse(re, im);
                    AddWindowed(sum.AsSpan((first + t) * hop, nFft), re);
                }
            }

            int start = Settings.Center ? nFft / 2 : 0;
            var output = new float[length];
            int end = Math.Min(length, fullLength - start);
            for (int i = 0; i < end; i++)
                output[i] = envelope[start + i] > 1e-11 ? (float)(sum[start + i] / envelope[start + i]) : 0f;
            return output;
        }
        finally { ArrayPool<double>.Shared.Return(sum); }
    }

    /// <summary>How many frames are read or written at once: a cache line of them.</summary>
    private const int Together = 16;

    /// <summary>What one thread needs for <see cref="Together"/> frames.</summary>
    private sealed class Work(int nFft, int bins)
    {
        public readonly double[] Re = new double[nFft], Im = new double[nFft];
        public readonly float[] Real = new float[Together * bins], Imag = new float[Together * bins];
    }

    private void Windowed(ReadOnlySpan<float> signal, int origin, double[] to)
    {
        if (origin >= 0 && origin + to.Length <= signal.Length)
        {
            var from = signal.Slice(origin, to.Length);
            for (int i = 0; i < to.Length; i++)
                to[i] = from[i] * _window[i];
            return;
        }
        for (int i = 0; i < to.Length; i++)
            to[i] = SampleAt(signal, origin + i) * _window[i];
    }

    private void AddWindowed(Span<double> sum, double[] frame)
    {
        int i = 0, wide = Vector<double>.Count;
        for (; i + wide <= frame.Length; i += wide)
            (new Vector<double>(sum[i..]) + new Vector<double>(frame, i) * new Vector<double>(_window, i)).CopyTo(sum[i..]);
        for (; i < frame.Length; i++)
            sum[i] += frame[i] * _window[i];
    }

    /// <summary>The sum of the squared windows, kept for the next transform with as many frames.</summary>
    private double[] EnvelopeOf(int frames)
    {
        if (_envelope is { } known && known.Frames == frames) return known.Sum;
        int nFft = Settings.NFft, hop = Settings.HopLength;
        var sum = new double[nFft + hop * (frames - 1)];
        for (int t = 0; t < frames; t++)
            for (int i = 0; i < nFft; i++)
                sum[t * hop + i] += _window[i] * _window[i];
        _envelope = new Envelope(frames, sum);
        return sum;
    }

    private sealed record Envelope(int Frames, double[] Sum);

    private volatile Envelope? _envelope;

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
