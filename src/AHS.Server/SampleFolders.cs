namespace HSAssist.Server;

/// <summary>A folder of the sample browser: its folders first, then its samples, as File Explorer has them.</summary>
public sealed class SampleFolder(string path, string name)
{
    public string Path { get; } = path;
    public string Name { get; } = name;
    public List<SampleFolder> Folders { get; } = [];
    public List<SampleEntry> Samples { get; } = [];
    /// <summary>The samples in it and in every folder below.</summary>
    public int Count => Samples.Count + Folders.Sum(f => f.Count);
}

/// <summary>One row of the browser: a folder, a sample, or a line of text; and how deep it sits.</summary>
public sealed record BrowserRow(int Depth, SampleFolder? Folder = null, SampleEntry? Sample = null, string? Note = null)
{
    /// <summary>The file or folder it stands for (null: a line of text).</summary>
    public string? Path => Folder?.Path ?? Sample?.Path;
}

/// <summary>The sample library as folders that open, for a list that shows one row for each.</summary>
public static class SampleFolders
{
    /// <summary>
    /// The folders of some samples below their roots. One root alone is left out itself: its folders are the first rows.
    /// </summary>
    /// <param name="roots">Each root folder with the name it goes by (null: the folder's own).</param>
    /// <param name="samples">The samples under them, in the order they are to be listed.</param>
    public static List<BrowserRow> Top(IReadOnlyList<(string Path, string? Name)> roots, IEnumerable<SampleEntry> samples)
    {
        var tops = new List<SampleFolder>();
        var known = new Dictionary<string, SampleFolder>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, name) in roots)
        {
            string full = Full(path);
            if (known.ContainsKey(full)) continue;
            known[full] = new SampleFolder(full, name ?? NameOf(full));
            tops.Add(known[full]);
        }
        foreach (var sample in samples) FolderOf(Full(sample.Folder))?.Samples.Add(sample);
        tops.RemoveAll(f => f.Count == 0);
        return tops.Count == 1 ? Inside(tops[0], 0) : [.. tops.Select(f => new BrowserRow(0, f))];

        SampleFolder? FolderOf(string path)
        {
            if (known.TryGetValue(path, out var there)) return there;
            if (System.IO.Path.GetDirectoryName(path) is not { Length: > 0 } above || FolderOf(above) is not { } parent) return null;
            parent.Folders.Add(known[path] = new SampleFolder(path, NameOf(path)));
            return known[path];
        }
    }

    /// <summary>The rows right inside a folder.</summary>
    public static List<BrowserRow> Inside(SampleFolder folder, int depth) =>
        [.. folder.Folders.Select(f => new BrowserRow(depth, f)), .. folder.Samples.Select(s => new BrowserRow(depth, Sample: s))];

    /// <summary>The rows with every folder in <paramref name="open"/> opened.</summary>
    public static List<BrowserRow> Rows(IEnumerable<BrowserRow> top, IReadOnlySet<string> open)
    {
        var rows = new List<BrowserRow>();
        void Add(IEnumerable<BrowserRow> some)
        {
            foreach (var row in some)
            {
                rows.Add(row);
                if (row.Folder is { } folder && open.Contains(folder.Path)) Add(Inside(folder, row.Depth + 1));
            }
        }
        Add(top);
        return rows;
    }

    private static string Full(string path) => System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
    private static string NameOf(string path) => System.IO.Path.GetFileName(path) is { Length: > 0 } name ? name : path;
}
