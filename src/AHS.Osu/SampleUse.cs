using System.Globalization;
using System.Text.RegularExpressions;
using HSAssist.Core.IO;
using Mapping_Tools.Core.BeatmapHelper;
using MtGameMode = Mapping_Tools.Core.BeatmapHelper.Enums.GameMode;
using MtSampleSet = Mapping_Tools.Core.BeatmapHelper.Enums.SampleSet;

namespace HSAssist.Osu;

/// <summary>
/// Which sample files the difficulties of a mapset play: the sounds of their objects, slider ends, bodies and ticks, looked
/// up by Mapping Tools as its Mapset Cleaner does, and the files a storyboard or an object names. A difficulty it cannot look
/// up (another mode, a file it cannot read) counts by number: every set and sound of each custom index it asks for. So it
/// rather counts one too many.
/// </summary>
internal sealed partial class SampleUse
{
    /// <summary>The use of one .osu or .osb file, kept until it changes.</summary>
    public static readonly FileCache<SampleUse> Files = new(path => { var use = new SampleUse(); use.Add(File.ReadAllLines(path)); return use; }, keep: 64);

    /// <summary>A sound that hits and sliders look up by its name, unlike a skin's others ("combobreak").</summary>
    [GeneratedRegex(@"^(normal|soft|drum)-(hit(normal|whistle|finish|clap)|slider(tick|slide|whistle))\d*\.\w+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    public static partial Regex ForHits { get; }

    private static readonly char[] Between = [',', ':', '"', '/', '\\', '|', '=', ' ', '\t'];
    private readonly HashSet<int> _indices = [];
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Reads a .osu or .osb file's lines.</summary>
    public void Add(IReadOnlyCollection<string> lines)
    {
        if (!AddPlayed(lines)) OsuFiles.AddCustomIndices(lines, _indices);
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

    /// <summary>The names an osu!standard difficulty's objects look up. False: it could not be worked out.</summary>
    private bool AddPlayed(IReadOnlyCollection<string> lines)
    {
        if (!lines.Any(l => l.Trim() == "[HitObjects]")) return false;
        var (map, _, _) = OsuFiles.Decode(string.Join('\n', lines));
        if (map is null || ModeOf(map) != 0) return false;
        try
        {
            _names.UnionWith(Played(map));
            return true;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return false; }      // an object it has no answer for
    }

    /// <summary>How Mapping Tools names a sound whose object and line have no sample set, and how loud it leaves a slider end it mutes.</summary>
    private const string NoSet = "none-";
    private const double MutedVolume = 5;

    /// <summary>
    /// The sample files a difficulty's objects look up, without their extensions; the skin's own (index 0) are left out. A sound
    /// with no sample set is the difficulty's own set's. A muted slider end (no set, 5 %) asks for none: a file only for it could not be heard.
    /// </summary>
    internal static HashSet<string> Played(Beatmap map)
    {
        double ticks = map.Difficulty.TryGetValue("SliderTickRate", out var rate) ? rate.DoubleValue : 1;
        var names = map.HitObjects.SelectMany(o => o.GetPlayingBodyFilenames(map.BeatmapTiming, ticks, false))
            .Concat(map.GetTimeline().TimelineObjects.SelectMany(o => o.GetPlayingFilenames(MtGameMode.Standard, false)))
            .Select(name => Path.GetFileNameWithoutExtension(name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var without = names.Where(n => n.StartsWith(NoSet, StringComparison.OrdinalIgnoreCase)).ToList();
        if (without.Count == 0) return names;
        string own = SilentSlides.SetOf(map) + "-";
        var heard = map.BeatmapTiming.TimingPoints.Where(p => p.SampleSet == MtSampleSet.None && p.Volume > MutedVolume).Select(p => p.SampleIndex)
            .Concat(map.HitObjects.Select(o => o.CustomIndex)).ToHashSet();
        names.ExceptWith(without);
        names.UnionWith(without.Where(n => heard.Contains(SchemaFile.IndexOf(n))).Select(n => own + n[NoSet.Length..]));
        return names;
    }

    /// <summary>0 is osu!standard.</summary>
    internal static int ModeOf(Beatmap map) =>
        map.General.TryGetValue("Mode", out var mode) && int.TryParse(mode.Value, CultureInfo.InvariantCulture, out int number) ? number : 0;

    /// <param name="file">A sample's file name, with or without its extension.</param>
    public bool Uses(string file)
    {
        string stem = Path.GetFileNameWithoutExtension(file);
        return _indices.Contains(SchemaFile.IndexOf(stem)) || _names.Contains(file) || _names.Contains(stem);
    }

    /// <summary>The use of a whole mapset as it will be: some of its files with other lines (null: gone), and new ones.</summary>
    public static SampleUse Of(string mapset, IReadOnlyDictionary<string, string?> changed) => Of(Maps(mapset, changed, ".osu", ".osb"));

    /// <summary>The use of some .osu and .osb files together.</summary>
    public static SampleUse Of(IEnumerable<string> maps)
    {
        var use = new SampleUse();
        foreach (string path in maps) use.Add(File.ReadAllLines(path));
        return use;
    }

    /// <summary>This one, with what another says too.</summary>
    public SampleUse And(SampleUse other)
    {
        _indices.UnionWith(other._indices);
        _names.UnionWith(other._names);
        return this;
    }

    /// <summary>The files of a mapset with these extensions as they will be: where each one's text is now.</summary>
    internal static IEnumerable<string> Maps(string mapset, IReadOnlyDictionary<string, string?> changed, params string[] extensions) =>
        Directory.EnumerateFiles(mapset).Where(f => extensions.Contains(Path.GetExtension(f).ToLowerInvariant()) && !changed.ContainsKey(Path.GetFileName(f)))
            .Concat(changed.Where(c => extensions.Contains(Path.GetExtension(c.Key).ToLowerInvariant())).Select(c => c.Value).OfType<string>());
}
