using Microsoft.ML.OnnxRuntime;

namespace HSAssist.Core.Inference;

public enum InferenceDevice
{
    /// <summary>NVIDIA GPU through the CUDA execution provider (needs CUDA 13 and cuDNN 9 DLLs).</summary>
    Cuda,
    Cpu,
}

/// <summary>
/// Creates ONNX Runtime sessions for one device. Every model goes through here, so
/// the device choice and session settings are made in exactly one place.
/// </summary>
public sealed class OnnxSessionFactory
{
    private static readonly Lazy<OrtEnv> Environment = new(() =>
    {
        // Created once per process, before any session. Warnings such as ScatterND's
        // "only correct if indices are not duplicated" (always true for these models) are noise here.
        var options = new EnvironmentCreationOptions { logId = "HSAssist", logLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
        return OrtEnv.CreateInstanceWithOptions(ref options);
    });

    /// <param name="exhaustiveConvSearch">Benchmark every cuDNN convolution kernel per input shape
    /// instead of picking by heuristic. Same maths; kept only for A/B checks.</param>
    /// <param name="releaseMemoryAfterRun">Return a run's GPU working memory after the run.</param>
    public OnnxSessionFactory(InferenceDevice device, int gpuId = 0, bool exhaustiveConvSearch = false, bool releaseMemoryAfterRun = true)
    {
        _ = Environment.Value;
        ExhaustiveConvSearch = exhaustiveConvSearch;
        ReleaseMemoryAfterRun = releaseMemoryAfterRun;
        Device = device;
        GpuId = gpuId;
    }

    public InferenceDevice Device { get; }
    public int GpuId { get; }
    public bool ExhaustiveConvSearch { get; }
    public bool ReleaseMemoryAfterRun { get; }

    public InferenceSession Create(string modelPath)
    {
        if (!File.Exists(modelPath))
            throw new FileNotFoundException($"Model file not found: {modelPath}", modelPath);

        // ONNX Runtime copies the options into the session, so they can be released afterwards.
        using var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
        };

        if (Device == InferenceDevice.Cuda)
        {
            using var cuda = new OrtCUDAProviderOptions();
            cuda.UpdateOptions(new Dictionary<string, string>
            {
                ["device_id"] = GpuId.ToString(),
                // Heuristic kernel choice: exhaustive search re-benchmarks every new input shape, which
                // made the variable-length beat tracker 5x slower in testing.
                ["cudnn_conv_algo_search"] = ExhaustiveConvSearch ? "EXHAUSTIVE" : "HEURISTIC",
                ["arena_extend_strategy"] = "kSameAsRequested",
            });
            options.AppendExecutionProvider_CUDA(cuda);
        }

        try
        {
            return new InferenceSession(modelPath, options);
        }
        catch (OnnxRuntimeException ex) when (Device == InferenceDevice.Cuda)
        {
            throw new InvalidOperationException(
                "Could not start the CUDA execution provider. Check that the CUDA 13 and cuDNN 9 " +
                "DLL folders are on the search path (see NativeLibrarySetup).", ex);
        }
    }
}
