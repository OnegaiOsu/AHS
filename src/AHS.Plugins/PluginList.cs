namespace HSAssist.Plugins;

/// <summary>
/// The plug-ins installed on this computer: what the scan found in the user's plug-in folders (<see cref="PluginScanner"/>). A plug-in a
/// project names is looked up in it by its file, then by its class (a project from another computer has it elsewhere), and what is loaded
/// is always the file of the list.
/// </summary>
/// <param name="file">The scan's file.</param>
public sealed class PluginList(string file)
{
    /// <summary>This computer's. The plug-in host is told where the app's is (--plugins).</summary>
    public static PluginList Installed { get; set; } = new(PluginScanner.DefaultCachePath);

    private sealed record Modules(DateTime Modified, long Size, Dictionary<string, ScannedModule> ByFile, Dictionary<string, List<ScannedModule>> ByClass)
    {
        public static Modules None { get; } = new(default, -1, [], []);
    }

    /// <summary>How long the list is taken for the current one without a look at its file.</summary>
    private const int FreshMs = 250;
    private readonly object _gate = new();
    private volatile Modules _known = Modules.None;
    private long _looked = long.MinValue / 2;
    private int _version;

    public string File => file;
    /// <summary>Goes up with every other list.</summary>
    public int Version { get { Look(atOnce: false); return Volatile.Read(ref _version); } }
    /// <summary>For the tests, whose stand-ins no scan has found: files that count as installed.</summary>
    internal Func<string, bool>? Also { get; set; }

    /// <summary>The file to load for a plug-in that a project has at <paramref name="path"/>. Null: it is not installed.</summary>
    public string? FileOf(string path, string classId)
    {
        if (Also?.Invoke(path) == true) return There(path) ? path : null;
        // It may have been found this very moment.
        return Find(Look(atOnce: false), path, classId) ?? (Look(atOnce: true) is var now ? Find(now, path, classId) : null);
    }

    /// <summary>Whether this very file is in the list, and there.</summary>
    public bool Has(string path)
    {
        if (Also?.Invoke(path) == true) return There(path);
        return Holds(Look(atOnce: false)) || Holds(Look(atOnce: true));
        bool Holds(Modules all) => all.ByFile.TryGetValue(Named(path), out var module) && There(module.Path);
    }

    private static string? Find(Modules all, string path, string classId)
    {
        // The disk is asked for files of the list only, never for one that just a project names.
        var own = all.ByFile.TryGetValue(Named(path), out var at) && There(at.Path) ? at : null;
        // One the scan could not look into is tried as it is.
        if (own is not null && (own.Classes.Count == 0 || own.Classes.Any(c => Same(c.ClassId, classId)))) return own.Path;
        if (classId.Length > 0 && all.ByClass.TryGetValue(classId, out var others))
        {
            string name = NameOf(path);
            if (others.Where(m => There(m.Path)).OrderByDescending(m => Same(NameOf(m.Path), name)).FirstOrDefault() is { } other) return other.Path;
        }
        return own?.Path;
    }

    private static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
    private static string Named(string path) => path.Replace('/', '\\');
    private static string NameOf(string path) => Named(path) is var p ? p[(p.LastIndexOf('\\') + 1)..] : "";
    private static bool There(string path) => System.IO.File.Exists(path) || Directory.Exists(path);

    /// <summary>The list as it is now, read again only when its file changed.</summary>
    private Modules Look(bool atOnce)
    {
        if (!atOnce && Environment.TickCount64 - Volatile.Read(ref _looked) < FreshMs) return _known;
        lock (_gate)
        {
            var info = new FileInfo(file);
            var (modified, size) = info.Exists ? (info.LastWriteTimeUtc, info.Length) : (default, 0);
            if (modified != _known.Modified || size != _known.Size)
                try
                {
                    var modules = PluginScanner.Load(file).Modules ?? [];
                    var byFile = new Dictionary<string, ScannedModule>(StringComparer.OrdinalIgnoreCase);
                    var byClass = new Dictionary<string, List<ScannedModule>>(StringComparer.OrdinalIgnoreCase);
                    foreach (var module in modules)
                    {
                        byFile[Named(module.Path)] = module;
                        foreach (var c in module.Classes) (byClass.TryGetValue(c.ClassId, out var same) ? same : byClass[c.ClassId] = []).Add(module);
                    }
                    _known = new(modified, size, byFile, byClass);
                    _version++;
                }
                // Being replaced: the one from before until the next look.
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            Volatile.Write(ref _looked, Environment.TickCount64);
            return _known;
        }
    }
}
