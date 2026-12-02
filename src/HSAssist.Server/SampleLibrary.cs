namespace HSAssist.Server;

public sealed record SampleEntry(string Path, string Name, string Folder, string[] Tags);

/// <summary>
/// The user's WAV one-shots, indexed once (read-only: files are never written or moved). Tags are
/// guessed from file and folder names, so "kick" finds kicks without the user tagging anything.
/// </summary>
public sealed class SampleLibrary
{
    private static readonly (string Tag, string[] Words)[] TagWords =
    [
        ("kick", ["kick", "kik", "bd", "bassdrum", "808"]),
        ("snare", ["snare", "snr", "sd", "rim"]),
        ("clap", ["clap", "clp"]),
        ("hat", ["hat", "hh", "hihat", "hi"]),
        ("openhat", ["open", "ohh", "oh"]),
        ("tom", ["tom"]),
        ("crash", ["crash"]),
        ("ride", ["ride"]),
        ("perc", ["perc", "shaker", "tamb", "conga", "bongo"]),
        ("loop", ["loop", "bpm"]),
    ];

    private static readonly char[] Separators = ['\\', '/'];
    private static readonly char[] WordBreaks = [' ', '_', '-', '.', '(', ')', '[', ']', '&', '\\', '/'];

    private readonly List<string> _roots;
    private List<SampleEntry>? _entries;

    public SampleLibrary(IEnumerable<string> roots) => _roots = roots.Where(Directory.Exists).ToList();

    public IReadOnlyList<string> Roots => _roots;

    public IReadOnlyList<SampleEntry> Entries => _entries ??= Index();

    /// <summary>Samples whose name, folder or tags contain every word of the query, in the library's own order.</summary>
    public IEnumerable<SampleEntry> Search(string? query, IEnumerable<string>? extraFolders = null, int limit = 300)
    {
        var words = (query ?? "").ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var extra = (extraFolders ?? []).Where(Directory.Exists)
            .SelectMany(f => Directory.EnumerateFiles(f, "*.wav")).Select(ToEntry);
        return extra.Concat(Entries)
            .DistinctBy(e => e.Path, StringComparer.OrdinalIgnoreCase)       // a sample is listed once
            .Where(e => words.All(w => e.Name.Contains(w, StringComparison.OrdinalIgnoreCase)
                                    || e.Folder.Contains(w, StringComparison.OrdinalIgnoreCase)
                                    || e.Tags.Contains(w)))
            .Take(limit);     // in the library's own pack and folder order, never re-sorted
    }

    /// <summary>True when the folder is one of the library's roots or inside one.</summary>
    public bool Contains(string folder)
    {
        string full = Path.GetFullPath(folder).TrimEnd('\\') + "\\";
        return _roots.Any(root => full.StartsWith(Path.GetFullPath(root).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>True when the path is a WAV inside the library or one of the allowed extra folders.</summary>
    public bool IsAllowed(string path, IEnumerable<string> extraFolders)
    {
        string full = Path.GetFullPath(path);
        return full.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)
               && _roots.Concat(extraFolders).Any(root => full.StartsWith(Path.GetFullPath(root).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
    }

    private List<SampleEntry> Index() => _roots.SelectMany(InExplorerOrder).Select(ToEntry).ToList();

    /// <summary>
    /// WAVs under a folder in the order File Explorer shows them: each folder's subfolders first, then
    /// its files, both by Explorer's own name order ("kick 2" before "kick 10").
    /// </summary>
    private static IEnumerable<string> InExplorerOrder(string folder)
    {
        string[] subfolders, files;
        try
        {
            subfolders = Directory.GetDirectories(folder);
            files = Directory.GetFiles(folder, "*.wav");
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { yield break; }
        Array.Sort(subfolders, ExplorerNameOrder.Instance);
        Array.Sort(files, ExplorerNameOrder.Instance);
        foreach (string sub in subfolders)
            foreach (string file in InExplorerOrder(sub))
                yield return file;
        foreach (string file in files) yield return file;
    }

    private sealed class ExplorerNameOrder : IComparer<string>
    {
        public static readonly ExplorerNameOrder Instance = new();

        [System.Runtime.InteropServices.DllImport("shlwapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int StrCmpLogicalW(string a, string b);

        public int Compare(string? a, string? b) => StrCmpLogicalW(Path.GetFileName(a ?? ""), Path.GetFileName(b ?? ""));
    }

    private static SampleEntry ToEntry(string path)
    {
        string name = System.IO.Path.GetFileNameWithoutExtension(path);
        string folder = System.IO.Path.GetDirectoryName(path) ?? "";
        // Tags come from whole words of the name and the last two folders ("hat" must not match "that").
        var words = string.Join(' ', folder.Split(Separators).TakeLast(2).Append(name))
            .ToLowerInvariant()
            .Split(WordBreaks, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => new string(w.Where(char.IsLetterOrDigit).ToArray()).TrimEnd('s'))
            .ToHashSet();
        var tags = TagWords.Where(t => t.Words.Any(word => words.Contains(word.TrimEnd('s')))).Select(t => t.Tag).ToArray();
        return new SampleEntry(path, name, folder, tags);
    }
}
