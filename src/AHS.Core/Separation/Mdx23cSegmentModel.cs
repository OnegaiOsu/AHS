using System.Text.Json;
using HSAssist.Core.Dsp;
using HSAssist.Core.Inference;

namespace HSAssist.Core.Separation;

/// <summary>
/// An MDX23C (TFC-TDF v3) network exported without its STFT (see tools/convert/export_drumsep_mdx23c.py).
/// Input <c>spec [1, 2C, dim_f, T]</c> holds each channel's real and imaginary parts as
/// separate planes (re0, im0, re1, im1) and only the lowest <c>dim_f</c> bins; output
/// <c>out_spec [1, S, 2C, dim_f, T]</c> is the same layout per stem. The bins above
/// <c>dim_f</c> are zero on the way back, exactly as in the original model.
/// </summary>
public sealed class Mdx23cSegmentModel : ISegmentModel
{
    private readonly OnnxModel _onnx;
    private readonly Stft _stft;
    private readonly int _dimF;

    public Mdx23cSegmentModel(OnnxSessionFactory factory, string path)
    {
        _onnx = new OnnxModel(factory, path);
        var meta = _onnx.Metadata;
        if (Required(meta, "model_family") != "mdx23c")
            throw new NotSupportedException("Expected an mdx23c export.");

        SampleRate = int.Parse(Required(meta, "sample_rate"));
        Channels = int.Parse(Required(meta, "audio_channels"));
        SegmentLength = int.Parse(Required(meta, "segment_samples"));
        Stems = JsonSerializer.Deserialize<string[]>(Required(meta, "sources"))!;
        _dimF = int.Parse(Required(meta, "dim_f"));
        _stft = new Stft(new StftSettings(
            NFft: int.Parse(Required(meta, "stft_n_fft")),
            HopLength: int.Parse(Required(meta, "stft_hop_length")),
            Center: true,
            PadMode: PadMode.Reflect));
    }

    public int SampleRate { get; }
    public int Channels { get; }
    public int SegmentLength { get; }
    public IReadOnlyList<string> Stems { get; }

    public float[][][] Run(float[][] segment)
    {
        var specs = new Spectrogram[Channels];
        Parallel.For(0, Channels, c => specs[c] = _stft.Forward(segment[c]));
        int frames = specs[0].Frames, plane = _dimF * frames;

        // Bin-major spectrogram planes share the [F, T] layout, so the lowest dim_f bins are a prefix.
        var input = new float[2 * Channels * plane];
        for (int c = 0; c < Channels; c++)
        {
            Array.Copy(specs[c].Real, 0, input, (2 * c) * plane, plane);
            Array.Copy(specs[c].Imag, 0, input, (2 * c + 1) * plane, plane);
        }

        var output = _onnx.Run(new Dictionary<string, Tensor>
        {
            ["spec"] = Tensor.Of(input, 1, 2 * Channels, _dimF, frames),
        }, "out_spec")["out_spec"].Data;

        int bins = _stft.Settings.Bins;
        // The inverse transforms are independent, so they run in parallel (this stage is CPU-bound).
        var result = Enumerable.Range(0, Stems.Count).Select(_ => new float[Channels][]).ToArray();
        Parallel.For(0, Stems.Count * Channels, job =>
        {
            int s = job / Channels, c = job % Channels;
            var spec = new Spectrogram(bins, frames);
            long at = ((long)s * 2 * Channels + 2 * c) * plane;
            Array.Copy(output, at, spec.Real, 0, plane);
            Array.Copy(output, at + plane, spec.Imag, 0, plane);
            result[s][c] = _stft.Inverse(spec, SegmentLength);
        });
        return result;
    }

    public void Dispose() => _onnx.Dispose();

    private static string Required(IReadOnlyDictionary<string, string> meta, string key) =>
        meta.TryGetValue(key, out var value) ? value
            : throw new InvalidDataException($"Model metadata is missing '{key}'.");
}
