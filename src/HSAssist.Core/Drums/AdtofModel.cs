using System.Text.Json;
using HSAssist.Core.Audio;
using HSAssist.Core.Dsp;
using HSAssist.Core.Inference;

namespace HSAssist.Core.Drums;

/// <summary>A drum class onset found by ADTOF: time, class index and the activation peak (0..1).</summary>
public sealed record AdtofOnset(double Time, int ClassIndex, double Activation);

/// <summary>
/// ADTOF Frame_RNN (Zehren et al.), exported with its filterbank inside the graph
/// (tools/convert/export_adtof.py). Input: STFT magnitude of mono 44.1 kHz audio, numpy.hanning
/// window of 2048, hop 441 (100 fps), centred with zero padding, Nyquist bin dropped.
/// Output: per-frame probabilities for kick, snare, tom, hi-hat and cymbal. Onsets are picked
/// with ADTOF's own peak picking (madmom's NotePeakPickingProcessor settings and per-class thresholds).
/// </summary>
public sealed class AdtofModel : IDisposable
{
    public const int SampleRate = 44100;
    private const int NFft = 2048;
    private const int Hop = 441;
    private const double Fps = 100;

    private readonly OnnxModel _onnx;
    private readonly Stft _stft = new(new StftSettings(NFft, Hop, Center: true, PadMode: PadMode.Constant, Window: WindowShape.SymmetricHann));

    public AdtofModel(OnnxSessionFactory factory, string path)
    {
        _onnx = new OnnxModel(factory, path);
        Classes = JsonSerializer.Deserialize<string[]>(_onnx.Metadata["classes"])!;
        Thresholds = JsonSerializer.Deserialize<double[]>(_onnx.Metadata["thresholds"])!;
    }

    public IReadOnlyList<string> Classes { get; }
    public IReadOnlyList<double> Thresholds { get; }

    /// <summary>Frame probabilities <c>[frame][class]</c> at 100 frames per second.</summary>
    public float[][] Activations(AudioBuffer audio)
    {
        var mono = Resampler.Resample(audio.ToMono(), audio.SampleRate, SampleRate);
        var spec = _stft.Forward(mono);
        int frames = spec.Frames, bins = NFft / 2;     // Nyquist bin dropped, as in training
        var magnitude = new float[frames * bins];
        for (int k = 0; k < bins; k++)
            for (int t = 0; t < frames; t++)
            {
                float re = spec.Real[k * frames + t], im = spec.Imag[k * frames + t];
                magnitude[t * bins + k] = MathF.Sqrt(re * re + im * im);
            }

        var output = _onnx.Run(new Dictionary<string, Tensor> { ["magnitude"] = Tensor.Of(magnitude, 1, frames, bins) }, "activations")["activations"];
        int classes = Classes.Count;
        var result = new float[frames][];
        for (int t = 0; t < frames; t++)
            result[t] = output.Data.AsSpan(t * classes, classes).ToArray();
        return result;
    }

    public List<AdtofOnset> Onsets(AudioBuffer audio)
    {
        var activations = Activations(audio);
        var onsets = new List<AdtofOnset>();
        for (int c = 0; c < Classes.Count; c++)
        {
            var curve = activations.Select(frame => frame[c]).ToArray();
            foreach (int frame in PickPeaks(curve, Thresholds[c]))
                onsets.Add(new AdtofOnset(frame / Fps, c, curve[frame]));
        }
        return onsets.OrderBy(o => o.Time).ToList();
    }

    public void Dispose() => _onnx.Dispose();

    /// <summary>
    /// madmom NotePeakPickingProcessor with ADTOF's settings: subtract a moving average
    /// (100 ms before, 10 ms after), keep local maxima (20 ms before, 10 ms after) above the
    /// threshold, and merge peaks within 20 ms keeping the strongest.
    /// </summary>
    private static List<int> PickPeaks(float[] activation, double threshold)
    {
        const int preAvg = 10, postAvg = 1, preMax = 2, postMax = 1, combine = 2;
        int n = activation.Length;
        float At(int i) => activation[Math.Clamp(i, 0, n - 1)];   // edge padding

        var processed = new float[n];
        for (int t = 0; t < n; t++)
        {
            float sum = 0;
            for (int k = t - preAvg; k <= t + postAvg; k++) sum += At(k);
            processed[t] = Math.Max(0, activation[t] - sum / (preAvg + 1 + postAvg));
        }

        var peaks = new List<int>();
        for (int t = 0; t < n; t++)
        {
            if (processed[t] < threshold) continue;
            float max = 0;
            for (int k = Math.Max(0, t - preMax); k <= Math.Min(n - 1, t + postMax); k++) max = Math.Max(max, processed[k]);
            // Edge padding repeats the end values, which cannot exceed the in-range maximum.
            if (processed[t] >= max) peaks.Add(t);
        }

        var kept = new List<int>();
        for (int i = 0; i < peaks.Count;)
        {
            int j = i, best = peaks[i];
            while (j + 1 < peaks.Count && peaks[j + 1] - peaks[j] <= combine)
            {
                j++;
                if (processed[peaks[j]] > processed[best]) best = peaks[j];
            }
            kept.Add(best);
            i = j + 1;
        }
        return kept;
    }
}
