using System.Security.Cryptography;

namespace HSAssist.Core.Packs;

public enum PackState { Installed, Missing, Partial, Unavailable }

/// <summary>What is on disk for one pack.</summary>
/// <param name="BytesMissing">What is still to download (an archive counts whole).</param>
public sealed record PackStatus(PackInfo Pack, PackState State, long BytesMissing);

/// <summary>Where a pack's files are looked for (the folders given, in order) and which are there.</summary>
public static class PackStore
{
    /// <summary>The pack's file in the first folder that has it at the right size, else null.</summary>
    public static string? Find(PackFile file, IEnumerable<string> roots) =>
        roots.Select(r => System.IO.Path.Combine(r, file.Path.Replace('/', System.IO.Path.DirectorySeparatorChar)))
             .FirstOrDefault(p => File.Exists(p) && new FileInfo(p).Length == file.Size);

    /// <summary>Installed (every file there), Missing (none), Partial, or Unavailable when it has no source yet and is not installed.</summary>
    public static PackStatus Status(PackInfo pack, IEnumerable<string> roots)
    {
        var rootList = roots.ToList();
        var absent = pack.Files.Where(f => Find(f, rootList) is null).ToList();
        long missing = pack.DownloadBytes(absent);
        if (absent.Count == 0) return new(pack, PackState.Installed, 0);
        if (pack.Disabled is not null) return new(pack, PackState.Unavailable, missing);
        return new(pack, absent.Count == pack.Files.Count ? PackState.Missing : PackState.Partial, missing);
    }

    public static string Sha256Of(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>The folders a pack kind is looked for in, from the app's paths.</summary>
    public static IReadOnlyList<string> RootsOf(PackInfo pack, Platform.AppPaths paths) =>
        pack.Kind == PackInfo.Gpu ? paths.GpuDirs : paths.ModelDirs;

    /// <summary>The folder a pack kind is downloaded to.</summary>
    public static string TargetOf(PackInfo pack, Platform.AppPaths paths) =>
        pack.Kind == PackInfo.Gpu ? paths.DownloadedGpuDir : paths.DownloadedModelsDir;
}
