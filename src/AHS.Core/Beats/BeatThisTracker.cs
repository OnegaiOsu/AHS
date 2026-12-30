using HSAssist.Core.Audio;
using HSAssist.Core.Dsp;
using HSAssist.Core.Inference;
using HSAssist.Core.Models;

namespace HSAssist.Core.Beats;

/// <summary>Frame-wise beat and downbeat logits (sigmoid gives probabilities).</summary>
public sealed record BeatActivations(double FramesPerSecond, float[] Beat, float[] Downbeat);

/// <summary>Audio in, beat and downbeat activations out.</summary>
public interface IBeatTracker : IModel
{
    BeatActivations Analyze(AudioBuffer audio, CancellationToken cancellationToken = default);
}

/// <summary>
/// Beat This! (Foscarin, Schlüter, Widmer, ISMIR 2024), an ONNX export of the network only.
/// The log-mel front end and the chunking below reproduce the reference implementation
/// (<c>beat_this.inference</c>: <c>LogMelSpect</c>, <c>split_piece</c>, <c>aggregate_prediction</c>)
/// as documented in the export's config: 22.05 kHz mean-downmixed mono, n_fft 1024, hop 441
/// (50 fps), periodic Hann, centred reflect padding, magnitude / sqrt(n_fft), mel projection,
/// then log1p(1000 x). Chunks of 1500 frames overlap by a 6-frame border; earlier chunks win.
/// </summary>
public sealed class BeatThisTracker : IBeatTracker
{
    public const int SampleRate = 22050;
    private const int NFft = 1024;
    private const int Hop = 441;
    private const int MelBins = 128;
    private const int ChunkSize = 1500;
    private const int Border = 6;

    private readonly OnnxModel _onnx;
    private readonly string _inputName;
    private readonly float[] _melFilterbank;   // [NFft/2 + 1, MelBins], row-major
    private readonly Stft _stft = new(new StftSettings(NFft, Hop, Center: true, PadMode: PadMode.Reflect, Normalized: true));

    public BeatThisTracker(OnnxSessionFactory factory, string modelPath, string melFilterbankPath)
    {
        _onnx = new OnnxModel(factory, modelPath);
        _inputName = _onnx.Inputs.Keys.Single();
        _melFilterbank = ReadFloats(melFilterbankPath, (NFft / 2 + 1) * MelBins);
        Info = new ModelInfo("beat_this_final0", "Beat This! (final0)", "MIT", "https://github.com/CPJKU/beat_this");
    }

    public ModelInfo Info { get; }

    public BeatActivations Analyze(AudioBuffer audio, CancellationToken cancellationToken = default)
    {
        var mono = Resampler.Resample(audio.ToMono(), audio.SampleRate, SampleRate);
        var spect = LogMelSpectrogram(mono);
        int frames = spect.Length / MelBins;

        var beat = Enumerable.Repeat(-1000f, frames).ToArray();
        var downbeat = Enumerable.Repeat(-1000f, frames).ToArray();

        // Process chunks last to first so that earlier chunks overwrite the overlap ("keep_first").
        var starts = ChunkStarts(frames);
        for (int c = starts.Count - 1; c >= 0; c--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int start = starts[c];
            int from = Math.Max(start, 0), to = Math.Min(start + ChunkSize, frames);
            int padLeft = Math.Max(0, -start);
            int padRight = Math.Max(0, Math.Min(Border, start + ChunkSize - frames));
            int length = padLeft + (to - from) + padRight;

            var input = new float[length * MelBins];
            Array.Copy(spect, (long)from * MelBins, input, (long)padLeft * MelBins, (long)(to - from) * MelBins);
            var output = _onnx.Run(new Dictionary<string, Tensor> { [_inputName] = Tensor.Of(input, 1, length, MelBins) }, "beat", "downbeat");

            // Drop the border on both sides of the chunk's prediction, then place it.
            for (int i = Border; i < length - Border; i++)
            {
                int frame = start + i;
                if (frame < 0 || frame >= frames) continue;
                beat[frame] = output["beat"].Data[i];
                downbeat[frame] = output["downbeat"].Data[i];
            }
        }
        return new BeatActivations((double)SampleRate / Hop, beat, downbeat);
    }

    public void Dispose() => _onnx.Dispose();

    /// <summary><c>split_piece</c> with <c>avoid_short_end</c>.</summary>
    private static List<int> ChunkStarts(int frames)
    {
        var starts = new List<int>();
        for (int s = -Border; s < frames - Border; s += ChunkSize - 2 * Border)
            starts.Add(s);
        if (frames > ChunkSize - 2 * Border)
            starts[^1] = frames - (ChunkSize - Border);
        return starts;
    }

    /// <summary>Log-mel spectrogram, frame-major <c>[frame * MelBins + mel]</c>.</summary>
    private float[] LogMelSpectrogram(float[] mono)
    {
        var spec = _stft.Forward(mono);
        int frames = spec.Frames, bins = spec.Bins;
        var mel = new float[frames * MelBins];
        Parallel.For(0, frames, t =>
        {
            Span<double> acc = stackalloc double[MelBins];
            for (int k = 0; k < bins; k++)
            {
                double re = spec.Real[k * frames + t], im = spec.Imag[k * frames + t];
                double magnitude = Math.Sqrt(re * re + im * im);
                if (magnitude == 0) continue;
                int row = k * MelBins;
                for (int m = 0; m < MelBins; m++)
                    acc[m] += magnitude * _melFilterbank[row + m];
            }
            for (int m = 0; m < MelBins; m++)
                mel[t * MelBins + m] = (float)Math.Log(1 + 1000 * acc[m]);
        });
        return mel;
    }

    private static float[] ReadFloats(string path, int count)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length != count * sizeof(float))
            throw new InvalidDataException($"{path} should hold {count} float32 values, found {bytes.Length} bytes.");
        var values = new float[count];
        Buffer.BlockCopy(bytes, 0, values, 0, bytes.Length);
        return values;
    }
}
