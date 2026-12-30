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

    /// <summary>The device sessions run on: CUDA, or the CPU once CUDA could not start (no NVIDIA GPU, or no CUDA/cuDNN).</summary>
    public InferenceDevice Device { get; private set; }

    /// <summary>Why CUDA was given up for the CPU (null while on the device asked for).</summary>
    public string? FallbackReason { get; private set; }
    /// <summary>How many sessions were created (a model was run, rather than saved stems reused).</summary>
    public int SessionsCreated => Volatile.Read(ref _created);
    private int _created;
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

        Interlocked.Increment(ref _created);
        // The full graph optimiser runs out of memory loading the larger models on the CPU ("bad allocation").
        if (Device == InferenceDevice.Cpu) { options.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_BASIC; options.EnableCpuMemArena = false; options.EnableMemoryPattern = false; }
        try
        {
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
            return new InferenceSession(modelPath, options);
        }
        catch (Exception ex) when (Device == InferenceDevice.Cuda && ex is OnnxRuntimeException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            // No NVIDIA GPU, or no CUDA 13 / cuDNN 9 (or the provider itself is not there): the same models
            // run on the CPU (slower), from now on.
            Device = InferenceDevice.Cpu;
            FallbackReason = ex.Message;
            return Create(modelPath);
        }
    }
}
