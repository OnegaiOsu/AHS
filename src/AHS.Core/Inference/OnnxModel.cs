using Microsoft.ML.OnnxRuntime;

namespace AHS.Core.Inference;

/// <summary>A float32 tensor in row-major order.</summary>
public sealed record Tensor(float[] Data, long[] Shape)
{
    public static Tensor Of(float[] data, params long[] shape)
    {
        long count = shape.Aggregate(1L, (a, b) => a * b);
        if (count != data.Length)
            throw new ArgumentException($"Shape [{string.Join(", ", shape)}] needs {count} values, got {data.Length}.");
        return new Tensor(data, shape);
    }
}

/// <summary>A float32 output of a model, read in the memory the model wrote it to.</summary>
public readonly struct TensorView(OrtValue value)
{
    public ReadOnlySpan<float> Data => value.GetTensorDataAsSpan<float>();
    public long[] Shape => value.GetTensorTypeAndShape().Shape;
}

/// <summary>
/// Thin wrapper over an ONNX Runtime session that takes and returns plain float arrays,
/// so model classes deal with shapes and meaning rather than runtime plumbing.
/// </summary>
public sealed class OnnxModel : IDisposable
{
    private readonly InferenceSession _session;
    private readonly string? _shrinkArenaAfterRun;

    public OnnxModel(OnnxSessionFactory factory, string path)
    {
        Path = path;
        _session = factory.Create(path);
        // Give the GPU memory a run used back after the run. Several large models stay loaded
        // (one per pipeline stage); without this each keeps its peak working memory reserved,
        // and together they overflowed the 16 GB card into much slower shared system memory.
        if (factory.Device == InferenceDevice.Cuda && factory.ReleaseMemoryAfterRun)
            _shrinkArenaAfterRun = $"gpu:{factory.GpuId}";
    }

    public string Path { get; }
    public IReadOnlyDictionary<string, string> Metadata => _session.ModelMetadata.CustomMetadataMap;
    public IReadOnlyDictionary<string, NodeMetadata> Inputs => _session.InputMetadata;
    public IReadOnlyDictionary<string, NodeMetadata> Outputs => _session.OutputMetadata;

    public IReadOnlyDictionary<string, Tensor> Run(IReadOnlyDictionary<string, Tensor> inputs, params string[] outputNames) =>
        Run(inputs, outputNames, outputs => outputs.ToDictionary(o => o.Key, o => new Tensor(o.Value.Data.ToArray(), o.Value.Shape)));

    /// <summary>Runs the model and hands its outputs to <paramref name="read"/> where they lie, without a copy.
    /// They are gone once <paramref name="read"/> returns.</summary>
    public TResult Run<TResult>(IReadOnlyDictionary<string, Tensor> inputs, string[] outputNames, Func<IReadOnlyDictionary<string, TensorView>, TResult> read)
    {
        var inputValues = new List<OrtValue>(inputs.Count);
        try
        {
            foreach (var tensor in inputs.Values)
                inputValues.Add(OrtValue.CreateTensorValueFromMemory(tensor.Data, tensor.Shape));

            using var runOptions = new RunOptions();
            if (_shrinkArenaAfterRun is not null)
                runOptions.AddRunConfigEntry("memory.enable_memory_arena_shrinkage", _shrinkArenaAfterRun);
            using var results = _session.Run(runOptions, inputs.Keys.ToArray(), inputValues, outputNames);

            var outputs = new Dictionary<string, TensorView>(outputNames.Length);
            for (int i = 0; i < outputNames.Length; i++)
                outputs[outputNames[i]] = new TensorView(results[i]);
            return read(outputs);
        }
        finally
        {
            foreach (var value in inputValues)
                value.Dispose();
        }
    }

    public void Dispose() => _session.Dispose();
}
