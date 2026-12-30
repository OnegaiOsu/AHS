using HSAssist.Core.Audio;
using HSAssist.Core.Sounds;
using HSAssist.Osu;

namespace HSAssist.Server;

public sealed record SampleEntry(string Path, string Name, string Folder, string[] Tags);

/// <summary>
/// The user's one-shots (<see cref="SampleFiles"/>), indexed once (read-only: files are never written or moved). Tags are
/// guessed from file and folder names, so "kick" finds kicks without the user tagging anything.
/// </summary>
public sealed class SampleLibrary
{
    private static readonly (string Tag, string[] Words)[] TagWords =
    [
        ("kick", ["kick", "kik", "bd", "bassdrum", "808"]),
        ("snare", ["snare", "snr", "sd", "rim"]),
        ("clap", ["clap", "clp", "hitclap"]),               // osu! hitsounds: soft-hitclap, drum-hitclap, ...

        ("hat", ["hat", "hh", "hihat", "hi"]),
        ("openhat", ["open", "ohh", "oh"]),
        ("tom", ["tom"]),
        ("crash", ["crash", "cymbal", "finish", "hitfinish"]),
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

    public IReadOnlyList<SampleEntry> Entries { get { lock (_roots) return _entries ??= Index(); } }

    /// <summary>Every file, copies in other folders included: a folder is shown with all that is in it.</summary>
    public IReadOnlyList<SampleEntry> Files { get { lock (_roots) { _entries ??= Index(); return _files; } } }
    private List<SampleEntry> _files = [];

    /// <summary>Copies of a sample found again in another folder (same bytes), left out of the list.</summary>
    public int Duplicates { get; private set; }

    /// <summary>How long listing the library took (folders, names and the duplicate check).</summary>
    public double IndexSeconds { get; private set; }

    /// <summary>
    /// All samples whose name, folder or tags contain every word of the query, in the library's own order, then those of the
    /// extra folders.
    /// </summary>
    public IEnumerable<SampleEntry> Search(string? query, IEnumerable<string>? extraFolders = null) =>
        Matching(Entries.Concat((extraFolders ?? []).SelectMany(In)), query)
            .DistinctBy(e => e.Path, StringComparer.OrdinalIgnoreCase);      // a sample is listed once

    /// <summary>The samples a query finds among some, in their order.</summary>
    public static IEnumerable<SampleEntry> Matching(IEnumerable<SampleEntry> samples, string? query)
    {
        var words = (query ?? "").ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return samples.Where(e => words.All(w => e.Name.Contains(w, StringComparison.OrdinalIgnoreCase)
                                              || e.Folder.Contains(w, StringComparison.OrdinalIgnoreCase)
                                              || e.Tags.Contains(w)));
    }

    /// <summary>
    /// The samples right in a folder that is not one of the library's (a mapset, or where a sample was picked), in File
    /// Explorer's order (none when it is not there). Songs may lie beside them: those are left out.
    /// </summary>
    public static List<SampleEntry> In(string folder)
    {
        try
        {
            var songs = OsuFiles.Songs(folder);
            string[] files = [.. new DirectoryInfo(folder).EnumerateFiles().Where(f => SampleFiles.Is(f.Name) && !songs.Contains(f.Name) && !IsSong(f)).Select(f => f.FullName)];
            Array.Sort(files, ExplorerNameOrder.Instance);
            return [.. files.Select(ToEntry)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>A compressed file of half a minute and more (only a large one can be one, so few are looked into).</summary>
    private static bool IsSong(FileInfo file) =>
        !file.Extension.Equals(".wav", StringComparison.OrdinalIgnoreCase) && file.Length > 200_000 && SoundHeader.Of(file.FullName)?.Seconds >= 30;

    /// <summary>True when the folder is one of the library's roots or inside one.</summary>
    public bool Contains(string folder)
    {
        string full = Path.GetFullPath(folder).TrimEnd('\\') + "\\";
        return _roots.Any(root => full.StartsWith(Path.GetFullPath(root).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Every sample under the roots in File Explorer's order, each sample once: a file whose bytes match
    /// one listed earlier (the same sample in two packs or folders) is left out. Only files of equal
    /// size are compared, so this reads very little.
    /// </summary>
    private List<SampleEntry> Index()
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var files = _roots.SelectMany(InExplorerOrder).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var sizes = files.ToDictionary(f => f, f => { try { return new FileInfo(f).Length; } catch (IOException) { return -1L; } },
                                       StringComparer.OrdinalIgnoreCase);
        var shared = sizes.GroupBy(kv => kv.Value).Where(g => g.Key >= 0 && g.Count() > 1).SelectMany(g => g.Select(kv => kv.Key))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>();
        var kept = new List<string>(files.Count);
        foreach (string file in files)
        {
            if (shared.Contains(file) && Fingerprint(file, sizes[file]) is { } print && !seen.Add(print)) continue;
            kept.Add(file);
        }
        Duplicates = files.Count - kept.Count;
        _files = [.. files.Select(ToEntry)];
        var left = kept.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var entries = _files.Where(e => left.Contains(e.Path)).ToList();
        IndexSeconds = timer.Elapsed.TotalSeconds;
        return entries;
    }

    private static string? Fingerprint(string file, long size)
    {
        try
        {
            using var stream = File.OpenRead(file);
            return $"{size}:{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream))}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// The samples under a folder in the order File Explorer shows them: each folder's subfolders first, then
    /// its files, both by Explorer's own name order ("kick 2" before "kick 10").
    /// </summary>
    private static IEnumerable<string> InExplorerOrder(string folder)
    {
        string[] subfolders, files;
        try
        {
            subfolders = Directory.GetDirectories(folder);
            files = [.. Directory.EnumerateFiles(folder).Where(SampleFiles.Is)];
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

    /// <summary>A word and its singular forms: "kicks" is "kick", "crashes" is "crash", "claps-snares" gives both.</summary>
    private static IEnumerable<string> Singular(string word)
    {
        // osu! numbers its variants (normal-hitclap2, soft-hitfinish3): the digits do not change the sound.
        string bare = word.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
        if (bare.Length > 0 && bare != word) yield return bare.TrimEnd('s');
        yield return word.TrimEnd('s');
        if (word.EndsWith("es", StringComparison.Ordinal) && word.Length > 3) yield return word[..^2];
    }


    private static SampleEntry ToEntry(string path)
    {
        string name = System.IO.Path.GetFileNameWithoutExtension(path);
        string folder = System.IO.Path.GetDirectoryName(path) ?? "";
        // Tags come from whole words of the name and the last two folders ("hat" must not match "that").
        var words = string.Join(' ', folder.Split(Separators).TakeLast(2).Append(name))
            .ToLowerInvariant()
            .Split(WordBreaks, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => new string(w.Where(char.IsLetterOrDigit).ToArray()))
            .SelectMany(Singular)
            .ToHashSet();
        var tags = TagWords.Where(t => t.Words.Any(word => words.Contains(word.TrimEnd('s')))).Select(t => t.Tag).ToArray();
        return new SampleEntry(path, SampleFiles.NameOf(path), folder, tags);
    }
}
