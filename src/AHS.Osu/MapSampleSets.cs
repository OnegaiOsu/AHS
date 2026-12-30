using HSAssist.Core.IO;
using Mapping_Tools.Core.BeatmapHelper;
using MtSampleSet = Mapping_Tools.Core.BeatmapHelper.Enums.SampleSet;

namespace HSAssist.Osu;

/// <summary>The sample set a beatmap is set to along the song: what an object plays that names none of its own.</summary>
public sealed class MapSampleSets
{
    private static readonly FileCache<MapSampleSets> Files = new(path => OsuFiles.Decode(File.ReadAllText(path)).Beatmap is { } map ? new(map) : new());

    private readonly double[] _times;
    private readonly MtSampleSet[] _sets;
    private readonly MtSampleSet _whole = MtSampleSet.Normal;

    private MapSampleSets() => (_times, _sets) = ([], []);

    internal MapSampleSets(Beatmap map)
    {
        if (map.General.TryGetValue("SampleSet", out var text) && Enum.TryParse(text.Value.Trim(), ignoreCase: true, out MtSampleSet set) && set is MtSampleSet.Soft or MtSampleSet.Drum) _whole = set;
        // A green line on a red one's time counts.
        var lines = map.BeatmapTiming.TimingPoints.OrderBy(l => l.Offset).ThenByDescending(l => l.Uninherited).ToList();
        _times = [.. lines.Select(l => l.Offset)];
        _sets = [.. lines.Select(l => l.SampleSet)];
    }

    /// <summary>A .osu file's, read again only when it changed; the usual Normal throughout when it cannot be read.</summary>
    public static MapSampleSets Of(string path) => Files.Get(path);

    /// <summary>The set at a time in milliseconds, by its name in the files' names.</summary>
    public string NameAt(double time) => At(time) switch { MtSampleSet.Soft => "soft", MtSampleSet.Drum => "drum", _ => "normal" };

    /// <summary>The set at a time in milliseconds. osu! takes the line in effect 5 ms later; a line that leaves it open follows the whole map.</summary>
    internal MtSampleSet At(double time)
    {
        if (_times.Length == 0) return _whole;
        int after = Array.BinarySearch(_times, time + 5);
        // Several lines on one time: the last one.
        int line = after >= 0 ? Array.LastIndexOf(_times, time + 5) : Math.Max(0, ~after - 1);
        return _sets[line] == MtSampleSet.None ? _whole : _sets[line];
    }
}
