namespace HSAssist.Core.Inference;

/// <summary>
/// Makes the CUDA and cuDNN DLLs findable by ONNX Runtime's CUDA provider.
/// The provider loads them with the normal Windows DLL search, which includes PATH,
/// so the folders are prepended to this process's PATH (nothing system-wide changes).
/// </summary>
public static class NativeLibrarySetup
{
    /// <param name="cudnnBinDirectory">Folder holding <c>cudnn64_9.dll</c>; when null, the
    /// <c>CUDNN_PATH</c> environment variable and a <c>.deps/cudnn</c> folder above the app are tried.</param>
    /// <returns>The folders that were added, for logging.</returns>
    /// <param name="gpuPackFolders">Folders the GPU pack (or a development checkout) carries the CUDA and cuDNN DLLs in; searched first.</param>
    public static IReadOnlyList<string> AddGpuLibraryFolders(string? cudnnBinDirectory = null, IEnumerable<string>? gpuPackFolders = null)
    {
        var folders = new List<string>();

        foreach (string pack in gpuPackFolders ?? [])
            foreach (string marker in GpuMarkers)
                if (FolderContaining(pack, marker) is { } found && !folders.Contains(found, StringComparer.OrdinalIgnoreCase))
                    folders.Add(found);

        string? cudaPath = Environment.GetEnvironmentVariable("CUDA_PATH");
        if (cudaPath is not null)
        {
            // CUDA 13 keeps its runtime DLLs in bin\x64; older toolkits use bin.
            folders.AddRange(new[] { Path.Combine(cudaPath, "bin", "x64"), Path.Combine(cudaPath, "bin") }
                .Where(Directory.Exists));
        }

        string? cudnn = cudnnBinDirectory ?? FindCudnn();
        if (cudnn is not null)
            folders.Add(cudnn);

        string path = Environment.GetEnvironmentVariable("PATH") ?? "", with = WithFirst(path, folders);
        if (with != path) Environment.SetEnvironmentVariable("PATH", with);
        return folders;
    }

    /// <summary>A PATH with those folders first, in their order. One that begins with them stays as it is: there is only so much room in it, and with a full one Windows starts no program any more.</summary>
    internal static string WithFirst(string path, IReadOnlyList<string> folders)
    {
        string first = string.Join(';', folders);
        return first.Length == 0 || $"{path};".StartsWith($"{first};", StringComparison.OrdinalIgnoreCase) ? path : $"{first};{path}";
    }

    private static bool _resolverSet;

    /// <summary>
    /// ONNX Runtime finds its CUDA provider next to onnxruntime.dll, and a program folder under Program Files cannot be
    /// written to. When the GPU pack carries onnxruntime.dll with the provider beside it (in one of the folders given),
    /// ONNX Runtime is loaded from there instead, so the provider is found. Returns the DLL used, or null (the program's own, CPU only).
    /// </summary>
    public static string? PreferGpuRuntime(IEnumerable<string> gpuPackFolders)
    {
        string? dll = gpuPackFolders.Where(Directory.Exists)
            .SelectMany(f => Directory.EnumerateFiles(f, "onnxruntime.dll", SearchOption.AllDirectories))
            .FirstOrDefault(f => File.Exists(Path.Combine(Path.GetDirectoryName(f)!, "onnxruntime_providers_cuda.dll")));
        if (dll is null) return null;
        lock (typeof(NativeLibrarySetup))
        {
            if (_resolverSet) return dll;
            _resolverSet = true;
            System.Runtime.InteropServices.NativeLibrary.SetDllImportResolver(typeof(Microsoft.ML.OnnxRuntime.OrtEnv).Assembly,
                (name, _, _) => name == "onnxruntime" ? System.Runtime.InteropServices.NativeLibrary.Load(dll) : IntPtr.Zero);
        }
        return dll;
    }

    /// <summary>One DLL of each family the CUDA provider needs; the folder holding it goes on PATH.</summary>
    private static readonly string[] GpuMarkers = ["cudart64_13.dll", "cudnn64_9.dll", "onnxruntime_providers_cuda.dll"];

    private static string? FindCudnn()
    {
        string? fromEnv = Environment.GetEnvironmentVariable("CUDNN_PATH");
        if (fromEnv is not null)
            return FolderContaining(fromEnv, "cudnn64_9.dll");

        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, ".deps", "cudnn");
            if (Directory.Exists(candidate))
                return FolderContaining(candidate, "cudnn64_9.dll");
        }
        return null;
    }

    private static string? FolderContaining(string root, string fileName)
    {
        if (!Directory.Exists(root))
            return null;
        string? file = Directory.EnumerateFiles(root, fileName, SearchOption.AllDirectories).FirstOrDefault();
        return file is null ? null : Path.GetDirectoryName(file);
    }
}
