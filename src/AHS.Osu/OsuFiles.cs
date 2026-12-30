using System.Text.RegularExpressions;
using Mapping_Tools.Core.BeatmapHelper;
using Mapping_Tools.Core.BeatmapHelper.Serialization;

namespace HSAssist.Osu;

/// <summary>One difficulty of a mapset, as listed for the export screen.</summary>
/// <param name="FileName">The .osu file name in the mapset folder.</param>
/// <param name="Version">The difficulty name.</param>
/// <param name="Mode">0 standard, 1 taiko, 2 catch, 3 mania (-1 when unreadable).</param>
/// <param name="Objects">Hit objects.</param>
/// <param name="Error">Why Mapping Tools cannot read it; such a file is never written.</param>
/// <param name="Notes">Things HSAssist corrects when it writes the file back.</param>
public sealed record OsuDifficulty(string FileName, string Version, int Mode, int Objects, string? Error, IReadOnlyList<string> Notes);

/// <summary>Reading .osu files and sample folders the way the export needs them.</summary>
public static class OsuFiles
{
    /// <summary>Formats osu! plays for hitsound samples, in the order HSAssist prefers them.</summary>
    public static readonly string[] SampleFormats = [".wav", ".ogg", ".mp3"];

    private static readonly Regex ApproachRateLine = new(@"^\s*ApproachRate\s*:", RegexOptions.Multiline | RegexOptions.CultureInvariant);

    /// <summary>
    /// Decodes a .osu text with Mapping Tools, keeping what its codec would otherwise change in
    /// play: a file without an ApproachRate line (format v7 and older) plays at AR = OD, but the
    /// codec fills in AR 5, so HSAssist writes AR = OD back explicitly.
    /// </summary>
    public static (Beatmap? Beatmap, string? Error, IReadOnlyList<string> Notes) Decode(string text)
    {
        Beatmap beatmap;
        try
        {
            beatmap = new BeatmapDecoder().Decode(text);
        }
        catch (Exception ex)
        {
            return (null, $"Mapping Tools can't read this file ({ex.GetType().Name}: {ex.Message})", []);
        }

        var notes = new List<string>();
        if (!ApproachRateLine.IsMatch(text) && beatmap.Difficulty.TryGetValue("OverallDifficulty", out var od))
        {
            beatmap.Difficulty["ApproachRate"] = new StringValue(od.Value);
            notes.Add($"No ApproachRate line, so ApproachRate:{od.Value} is written. Play stays the same");
        }
        return (beatmap, null, notes);
    }

    /// <summary>Encodes a beatmap as Mapping Tools writes it.</summary>
    public static string Encode(Beatmap beatmap) => new BeatmapEncoder().Encode(beatmap);

    /// <summary>A difficulty's name as its file has it: "Insane" of "artist - title (mapper) [Insane].osu".</summary>
    public static string VersionOf(string fileName)
    {
        string name = Path.GetFileNameWithoutExtension(fileName);
        // The name may have brackets itself, and a title too.
        int at = name.EndsWith(']') ? name.IndexOf(") [", StringComparison.Ordinal) : -1;
        return at < 0 ? name : name[(at + 3)..^1];
    }

    /// <summary>The mapset listed last: each difficulty with the time and size its file had. The export window lists them at every click.</summary>
    private static Dictionary<string, (DateTime Time, long Length, OsuDifficulty Found)> _listed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The difficulties in a mapset folder, sorted by name. Only a file that changed since the last time is read again.</summary>
    public static IReadOnlyList<OsuDifficulty> ListDifficulties(string mapsetFolder)
    {
        var before = _listed;
        var now = new Dictionary<string, (DateTime Time, long Length, OsuDifficulty Found)>(StringComparer.OrdinalIgnoreCase);
        var list = new List<OsuDifficulty>();
        foreach (var file in new DirectoryInfo(mapsetFolder).EnumerateFiles("*.osu").OrderBy(f => f.FullName, StringComparer.OrdinalIgnoreCase))
        {
            // Its time and size from before it is read: one that is saved meanwhile is read again the next time.
            var (time, length) = (file.LastWriteTimeUtc, file.Length);
            var found = before.TryGetValue(file.FullName, out var known) && known.Time == time && known.Length == length ? known.Found : ReadDifficulty(file.FullName);
            now[file.FullName] = (time, length, found);
            list.Add(found);
        }
        _listed = now;
        return list;
    }

    private static OsuDifficulty ReadDifficulty(string path)
    {
        string name = Path.GetFileName(path);
        var (beatmap, error, notes) = Decode(File.ReadAllText(path));
        if (beatmap is null) return new OsuDifficulty(name, name, -1, 0, error, notes);
        int mode = beatmap.General.TryGetValue("Mode", out var m) && int.TryParse(m.Value, out int parsed) ? parsed : 0;
        string version = beatmap.Metadata.TryGetValue("Version", out var v) ? v.Value : name;
        return new OsuDifficulty(name, version, mode, beatmap.HitObjects.Count, null, notes);
    }

    /// <summary>The songs a mapset's difficulties play, by their file names (none: the folder is no mapset).</summary>
    public static HashSet<string> Songs(string mapsetFolder)
    {
        var songs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in Directory.EnumerateFiles(mapsetFolder, "*.osu"))
            foreach (string line in File.ReadLines(path))
            {
                // In its first section, before the long ones.
                if (line.StartsWith("[Events]", StringComparison.Ordinal) || line.StartsWith("[HitObjects]", StringComparison.Ordinal)) break;
                if (!line.StartsWith("AudioFilename", StringComparison.Ordinal) || line.IndexOf(':') is not (> 0 and var colon)) continue;
                songs.Add(line[(colon + 1)..].Trim());
                break;
            }
        return songs;
    }

    /// <summary>
    /// The custom sample numbers the difficulties of a mapset ask for (green and red lines, and objects with a number of
    /// their own), read as plain text so a file Mapping Tools cannot decode counts too.
    /// </summary>
    public static HashSet<int> CustomIndices(string mapsetFolder)
    {
        var used = new HashSet<int>();
        foreach (string path in Directory.EnumerateFiles(mapsetFolder, "*.osu")) AddCustomIndices(File.ReadLines(path), used);
        return used;
    }

    /// <summary>The custom sample numbers the lines of one .osu file ask for.</summary>
    internal static void AddCustomIndices(IEnumerable<string> lines, HashSet<int> used)
    {
        void Add(string[] parts, int at)
        {
            if (parts.Length > at && int.TryParse(parts[at], System.Globalization.CultureInfo.InvariantCulture, out int index) && index > 0) used.Add(index);
        }
        string section = "";
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.StartsWith('[')) { section = line; continue; }
            if (line.Length == 0) continue;
            if (section == "[TimingPoints]") Add(line.Split(','), 4);
            else if (section == "[HitObjects]")
            {
                string[] fields = line.Split(',');
                // set:additions:number:volume:file, after the end time in a mania hold (type 128).
                bool hold = fields.Length > 3 && int.TryParse(fields[3], out int type) && (type & 128) != 0;
                if (fields.Length > 5) Add(fields[^1].Split(':'), hold ? 3 : 2);
            }
        }
    }

    /// <summary>
    /// Sound files in a folder keyed by full path without extension, mapped to the file osu! would
    /// play for that name (the first of wav, ogg, mp3 present). This is what Mapping Tools'
    /// Copier calls the "first samples" of a folder; HSAssist does not merge identical files.
    /// </summary>
    public static Dictionary<string, string> FirstSamples(string folder)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(folder)) return map;
        foreach (string extension in SampleFormats)
            foreach (string file in Directory.EnumerateFiles(folder, "*" + extension))
            {
                string key = Path.Combine(folder, Path.GetFileNameWithoutExtension(file));
                map.TryAdd(key, file);
            }
        return map;
    }
}
