using HSAssist.Core.Inference;

namespace HSAssist.Core.Separation;

/// <summary>
/// An HTDemucs export that contains its own STFT, so it maps waveform to waveforms directly
/// (StemSplitio's htdemucs_ft exports): input <c>mix [1, 2, L]</c>, output <c>stems [1, S, 2, L]</c>.
/// </summary>
public sealed class HtDemucsSegmentModel : ISegmentModel
{
    private const string InputName = "mix";
    private const string OutputName = "stems";

    private readonly OnnxModel _onnx;
    private readonly string[] _allStems;
    private readonly int[] _keptIndices;

    /// <param name="allStems">Stem order of the graph's output.</param>
    /// <param name="keepStems">Stems to expose. A fine-tuned specialist only predicts its own stem
    /// well, so the others should not be offered to callers.</param>
    public HtDemucsSegmentModel(OnnxSessionFactory factory, string path, IReadOnlyList<string> allStems, IReadOnlyList<string> keepStems)
    {
        _onnx = new OnnxModel(factory, path);
        _allStems = allStems.ToArray();
        _keptIndices = keepStems.Select(s => Array.FindIndex(_allStems, a => a.Equals(s, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (_keptIndices.Any(i => i < 0))
            throw new ArgumentException($"Requested stems must be among: {string.Join(", ", _allStems)}.", nameof(keepStems));
        Stems = keepStems.ToArray();

        int[] dims = _onnx.Inputs[InputName].Dimensions;
        Channels = dims[1];
        SegmentLength = dims[2];
    }

    public int SampleRate => 44100;
    public int Channels { get; }
    public int SegmentLength { get; }
    public IReadOnlyList<string> Stems { get; }

    public float[][][] Run(float[][] segment)
    {
        int length = SegmentLength;
        var input = new float[Channels * length];
        for (int c = 0; c < Channels; c++)
            Array.Copy(segment[c], 0, input, c * length, length);

        var output = _onnx.Run(new Dictionary<string, Tensor> { [InputName] = Tensor.Of(input, 1, Channels, length) }, OutputName)[OutputName];

        var result = new float[_keptIndices.Length][][];
        for (int k = 0; k < _keptIndices.Length; k++)
        {
            result[k] = new float[Channels][];
            for (int c = 0; c < Channels; c++)
            {
                result[k][c] = new float[length];
                Array.Copy(output.Data, ((long)_keptIndices[k] * Channels + c) * length, result[k][c], 0, length);
            }
        }
        return result;
    }

    public void Dispose() => _onnx.Dispose();
}
