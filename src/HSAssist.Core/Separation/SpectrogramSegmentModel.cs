using System.Text.Json;
using HSAssist.Core.Dsp;
using HSAssist.Core.Inference;

namespace HSAssist.Core.Separation;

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
    private readonly int _graphStems;
    private readonly bool _outputComplement;

    public SpectrogramSegmentModel(OnnxSessionFactory factory, string path)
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
        _graphStems = meta.TryGetValue("num_stems", out var n) ? int.Parse(n) : sources.Length;
        _outputComplement = meta.TryGetValue("output_complement", out var oc) && oc == "true";
        Stems = _outputComplement ? sources.Take(2).ToArray() : sources.Take(_graphStems).ToArray();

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
        var specs = segment.Select(channel => _stft.Forward(channel)).ToArray();
        int bins = specs[0].Bins, frames = specs[0].Frames, plane = bins * frames;

        var real = new float[Channels * plane];
        var imag = new float[Channels * plane];
        for (int c = 0; c < Channels; c++)
        {
            Array.Copy(specs[c].Real, 0, real, c * plane, plane);
            Array.Copy(specs[c].Imag, 0, imag, c * plane, plane);
        }

        var outputs = _onnx.Run(new Dictionary<string, Tensor>
        {
            ["spec_real"] = Tensor.Of(real, 1, Channels, bins, frames),
            ["spec_imag"] = Tensor.Of(imag, 1, Channels, bins, frames),
        }, "out_spec_real", "out_spec_imag");
        var outReal = outputs["out_spec_real"].Data;
        var outImag = outputs["out_spec_imag"].Data;

        var result = new float[Stems.Count][][];
        for (int s = 0; s < _graphStems; s++)
        {
            result[s] = new float[Channels][];
            for (int c = 0; c < Channels; c++)
            {
                long at = ((long)s * Channels + c) * plane;
                var spec = new Spectrogram(bins, frames, outReal.AsSpan((int)at, plane).ToArray(), outImag.AsSpan((int)at, plane).ToArray());
                result[s][c] = _stft.Inverse(spec, SegmentLength);
            }
        }
        if (_outputComplement)
        {
            result[1] = new float[Channels][];
            for (int c = 0; c < Channels; c++)
                result[1][c] = segment[c].Zip(result[0][c], (mix, stem) => mix - stem).ToArray();
        }
        return result;
    }

    public void Dispose() => _onnx.Dispose();

    private static string Required(IReadOnlyDictionary<string, string> meta, string key) =>
        meta.TryGetValue(key, out var value) ? value
            : throw new InvalidDataException($"Model metadata is missing '{key}'.");
}
