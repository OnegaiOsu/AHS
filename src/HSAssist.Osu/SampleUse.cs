using System.Globalization;

namespace HSAssist.Osu;

/// <summary>
/// Which sample files the difficulties of a mapset may play: by number (every set and sound of a custom index some line or
/// object asks for: osu! finds those by their names, and files without a number are index 1), and by name (a storyboard's or
/// an object's own file). It rather counts one too many.
/// </summary>
internal sealed class SampleUse
{
    private static readonly char[] Between = [',', ':', '"', '/', '\\', '|', '=', ' ', '\t'];
    private readonly HashSet<int> _indices = [];
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Reads a .osu or .osb file's lines.</summary>
    public void Add(IReadOnlyCollection<string> lines)
    {
        OsuFiles.AddCustomIndices(lines, _indices);
        // A storyboard may write a part of a name as a variable: "$kick=drum-hitnormal2".
        var variables = new List<(string Name, string Value)>();
        string section = "";
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.StartsWith('[')) { section = line; continue; }
            if (section == "[Variables]" && line.StartsWith('$') && line.IndexOf('=') is > 0 and var at) variables.Add((line[..at], line[(at + 1)..]));
            if (line.Contains('$')) foreach (var (name, value) in variables.OrderByDescending(v => v.Name.Length)) line = line.Replace(name, value, StringComparison.Ordinal);
            if (!line.Contains("hit", StringComparison.OrdinalIgnoreCase) && !line.Contains("slider", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (string part in line.Split(Between, StringSplitOptions.RemoveEmptyEntries)) { _names.Add(part); _names.Add(Path.GetFileNameWithoutExtension(part)); }
        }
    }

    public bool Uses(string file)
    {
        string stem = Path.GetFileNameWithoutExtension(file);
        return _indices.Contains(SchemaFile.IndexOf(stem)) || _names.Contains(file) || _names.Contains(stem);
    }

    /// <summary>The use of a whole mapset as it will be: some of its files with other lines (null: gone), and new ones.</summary>
    public static SampleUse Of(string mapset, IReadOnlyDictionary<string, string?> changed)
    {
        var use = new SampleUse();
        foreach (string path in Directory.EnumerateFiles(mapset).Where(f => Path.GetExtension(f).ToLowerInvariant() is ".osu" or ".osb"))
            if (!changed.ContainsKey(Path.GetFileName(path))) use.Add(File.ReadAllLines(path));
        foreach (string? source in changed.Values) if (source is not null) use.Add(File.ReadAllLines(source));
        return use;
    }
}
