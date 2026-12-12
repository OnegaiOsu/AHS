using System.Text.Json;

namespace HSAssist.Plugins;

/// <summary>One .vst3 module on disk and what the scan found in it.</summary>
public sealed record ScannedModule(string Path, long Size, DateTime Modified, List<PluginClass> Classes, string? Error, DateTime Scanned);

/// <summary>The scan cache, %LocalAppData%\HSAssist\plugins.json.</summary>
public sealed record PluginCache(int Version, List<string> Folders, List<ScannedModule> Modules);

public sealed record ScanProgress(int Done, int Total, string? Current, int Reused, int Failed);

/// <summary>
/// Finds VST3 modules in the given folders and asks the host what each holds, one module at a time.
/// A module that is unchanged since the last scan (same size and time) is not loaded again. A module
/// that crashes or hangs the host is listed with the error and skipped; the scan goes on in a fresh
/// host, so one bad plug-in never stops the rest.
/// </summary>
public static class PluginScanner
{
    public const int CacheVersion = 1;
    public static readonly TimeSpan ModuleTimeout = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static string DefaultCachePath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HSAssist", "plugins.json");

    public static PluginCache Load(string cachePath)
    {
        try
        {
            if (!File.Exists(cachePath)) return new(CacheVersion, [], []);
            var cache = JsonSerializer.Deserialize<PluginCache>(File.ReadAllText(cachePath), Json);
            return cache is { Version: CacheVersion } ? cache : new(CacheVersion, [], []);
        }
        catch (JsonException) { return new(CacheVersion, [], []); }
    }

    public static void Save(string cachePath, PluginCache cache)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(cachePath)!);
        string temp = cachePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(cache, Json));
        File.Move(temp, cachePath, overwrite: true);
    }

    /// <summary>
    /// Every .vst3 module under the folders: a bundle folder (Name.vst3\Contents\x86_64-win\Name.vst3)
    /// counts once, by its bundle path; a plain .vst3 file is a module too.
    /// </summary>
    public static List<string> FindModules(IEnumerable<string> folders)
    {
        var found = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string folder in folders.Where(Directory.Exists)) Walk(folder, found, 0);
        return [.. found];
    }

    private static void Walk(string folder, SortedSet<string> found, int depth)
    {
        if (depth > 8) return;
        IEnumerable<string> entries;
        try { entries = Directory.EnumerateFileSystemEntries(folder).ToList(); }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { return; }
        foreach (string entry in entries)
        {
            bool isDir = Directory.Exists(entry);
            if (entry.EndsWith(".vst3", StringComparison.OrdinalIgnoreCase))
            {
                if (!isDir || File.Exists(Binary(entry))) found.Add(entry);
            }
            else if (isDir) Walk(entry, found, depth + 1);
        }
    }

    /// <summary>The 64-bit Windows binary of a bundle, or the path itself for a plain file.</summary>
    public static string Binary(string module)
    {
        if (!Directory.Exists(module)) return module;
        string folder = System.IO.Path.Combine(module, "Contents", "x86_64-win");
        string named = System.IO.Path.Combine(folder, System.IO.Path.GetFileName(module));
        if (File.Exists(named)) return named;
        try { return Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.vst3").FirstOrDefault() ?? named : named; }
        catch (IOException) { return named; }
    }

    /// <summary>
    /// Scans the folders, reusing the cache for unchanged modules (all of them again when
    /// <paramref name="full"/>), saves the cache and returns it.
    /// </summary>
    public static async Task<PluginCache> ScanAsync(PluginHostClient host, IReadOnlyList<string> folders, string cachePath,
                                                    bool full, IProgress<ScanProgress>? progress, CancellationToken cancel = default)
    {
        var previous = Load(cachePath).Modules.ToDictionary(m => m.Path, StringComparer.OrdinalIgnoreCase);
        var modules = FindModules(folders);
        var result = new List<ScannedModule>();
        int reused = 0, failed = 0;
        for (int i = 0; i < modules.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            string path = modules[i];
            var info = new FileInfo(Binary(path));
            long size = info.Exists ? info.Length : 0;
            var modified = info.Exists ? info.LastWriteTimeUtc : DateTime.MinValue;
            progress?.Report(new(i, modules.Count, path, reused, failed));
            if (!full && previous.TryGetValue(path, out var known) && known.Size == size && known.Modified == modified)
            {
                result.Add(known);
                reused++;
                continue;
            }
            try
            {
                var classes = await host.CallAsync<List<PluginClass>>(Ops.Scan, new ScanArgs(path), ModuleTimeout, cancel);
                result.Add(new(path, size, modified, classes, null, DateTime.UtcNow));
            }
            catch (Exception e) when (e is PluginHostException or PluginHostCrashedException)
            {
                failed++;
                result.Add(new(path, size, modified, [], e.Message, DateTime.UtcNow));
            }
        }
        var cache = new PluginCache(CacheVersion, [.. folders], result);
        Save(cachePath, cache);
        progress?.Report(new(modules.Count, modules.Count, null, reused, failed));
        return cache;
    }
}
