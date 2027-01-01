using System.Text.Json;
using AHS.Core.Dsp;
using AHS.Core.Inference;

namespace AHS.Core.Separation;

/// <summary>
/// A spectrogram-in, spectrogram-out network following unblend's ONNX contract (used for the
/// RoFormer exports): the STFT runs here, the network only predicts masked spectrograms.
/// Inputs <c>spec_real/spec_imag [1, C, F, T]</c>, outputs <c>out_spec_real/out_spec_imag [1, S, C, F, T]</c>.
/// All STFT settings are read from the model's own metadata, so they cannot drift out of sync.
/// </summary>
public sealed class SpectrogramSegmentModel : ISegmentModel
{
    private readonly OnnxModel _onnx;
    private readonly Stft _stft;
    private readonly int[] _kept;
    private readonly bool _outputComplement;

    /// <param name="keepStems">Stems to work out; null: all the model makes. The others cost no time or memory outside the network.</param>
    public SpectrogramSegmentModel(OnnxSessionFactory factory, string path, IReadOnlyList<string>? keepStems = null)
    {
        _onnx = new OnnxModel(factory, path);
        var meta = _onnx.Metadata;

        string family = Required(meta, "model_family");
        if (family != "roformer")
            throw new NotSupportedException($"Expected a roformer export, got '{family}'.");

        SampleRate = int.Parse(Required(meta, "sample_rate"));
        Channels = int.Parse(Required(meta, "audio_channels"));
        SegmentLength = int.Parse(Required(meta, "segment_samples"));
        var sources = JsonSerializer.Deserialize<string[]>(Required(meta, "sources"))!;
        int graphStems = meta.TryGetValue("num_stems", out var n) ? int.Parse(n) : sources.Length;
        _outputComplement = meta.TryGetValue("output_complement", out var oc) && oc == "true";
        string[] all = [.. sources.Take(_outputComplement ? 2 : graphStems)];
        // With a complement the network makes the first stem only, and the second is what is left of the mix.
        _kept = _outputComplement ? [0] : KeptOf(all, keepStems);
        Stems = _outputComplement ? all : [.. _kept.Select(i => all[i])];

        string window = meta.TryGetValue("stft_window", out var w) ? w : "hann";
        if (window != "hann")
            throw new NotSupportedException($"STFT window '{window}' is not supported.");
        _stft = new Stft(new StftSettings(
            NFft: int.Parse(Required(meta, "stft_n_fft")),
            HopLength: int.Parse(Required(meta, "stft_hop_length")),
            WinLength: int.Parse(Required(meta, "stft_win_length")),
            Center: true,
            PadMode: PadMode.Reflect,
            Normalized: Required(meta, "stft_normalized") == "true"));
    }

    public int SampleRate { get; }
    public int Channels { get; }
    public int SegmentLength { get; }
    public IReadOnlyList<string> Stems { get; }
    public IReadOnlyDictionary<string, string> Metadata => _onnx.Metadata;

    public float[][][] Run(float[][] segment)
    {
        int bins = _stft.Settings.Bins, frames = _stft.FrameCount(SegmentLength), plane = bins * frames;
        var real = new float[Channels * plane];
        var imag = new float[Channels * plane];
        Parallel.For(0, Channels, c => _stft.Forward(segment[c], real.AsMemory(c * plane, plane), imag.AsMemory(c * plane, plane), bins));

        var result = Stems.Select(_ => new float[Channels][]).ToArray();
        _onnx.Run(new Dictionary<string, Tensor>
        {
            ["spec_real"] = Tensor.Of(real, 1, Channels, bins, frames),
            ["spec_imag"] = Tensor.Of(imag, 1, Channels, bins, frames),
        }, ["out_spec_real", "out_spec_imag"], outputs =>
        {
            // The inverse transforms are independent, so they run in parallel.
            TensorView outReal = outputs["out_spec_real"], outImag = outputs["out_spec_imag"];
            Parallel.For(0, _kept.Length * Channels, job =>
            {
                int stem = job / Channels, c = job % Channels, at = (_kept[stem] * Channels + c) * plane;
                result[stem][c] = _stft.Inverse(outReal.Data.Slice(at, plane), outImag.Data.Slice(at, plane), bins, frames, SegmentLength);
            });
            return true;
        });
        if (_outputComplement)
        {
            for (int c = 0; c < Channels; c++)
            {
                float[] mix = segment[c], stem = result[0][c], rest = result[1][c] = new float[stem.Length];
                for (int i = 0; i < rest.Length; i++) rest[i] = mix[i] - stem[i];
            }
        }
        return result;
    }

    public void Dispose() => _onnx.Dispose();

    /// <summary>Where the stems to keep lie among all of them, in the order asked for.</summary>
    internal static int[] KeptOf(string[] all, IReadOnlyList<string>? keep)
    {
        int[] kept = keep is null ? [.. Enumerable.Range(0, all.Length)] : [.. keep.Select(k => Array.FindIndex(all, a => a.Equals(k, StringComparison.OrdinalIgnoreCase)))];
        return kept.Contains(-1) ? throw new ArgumentException($"Requested stems must be among: {string.Join(", ", all)}.", nameof(keep)) : kept;
    }

    private static string Required(IReadOnlyDictionary<string, string> meta, string key) =>
        meta.TryGetValue(key, out var value) ? value
            : throw new InvalidDataException($"Model metadata is missing '{key}'.");
}
