using HSAssist.Core.Audio;
using Mapping_Tools.Core.BeatmapHelper.Serialization;
using MtSampleSet = Mapping_Tools.Core.BeatmapHelper.Enums.SampleSet;

namespace HSAssist.Osu;

/// <summary>What an exported hitsound difficulty asks osu! to play, read back from disk.</summary>
/// <param name="Objects">Hit objects in the difficulty.</param>
/// <param name="HitsPlaced">Layer hits that have an object within the grouping leniency.</param>
/// <param name="Hits">All layer hits.</param>
/// <param name="Lookups">Sample files osu! looks up (one hitnormal per object plus one per addition).</param>
/// <param name="LookupsFound">Of those, files present in the folder.</param>
/// <param name="MissingFiles">Distinct file names looked up but absent (osu! plays the skin's sound).</param>
/// <param name="UnusedFiles">Exported sample files no object asks for.</param>
/// <param name="MinVolume">Lowest green-line volume at an object, in percent.</param>
/// <param name="MaxIndex">Highest custom index at an object.</param>
/// <param name="LowVolumeObjects">Objects on a green line under osu!'s quietest (<see cref="OsuVolume.Floor"/>).</param>
/// <param name="RoundTrip">The exported file decoded and encoded again by Mapping Tools.</param>
public sealed record ExportCheckResult(
    int Objects,
    int HitsPlaced,
    int Hits,
    int Lookups,
    int LookupsFound,
    IReadOnlyList<string> MissingFiles,
    IReadOnlyList<string> UnusedFiles,
    double MinVolume,
    int MaxIndex,
    int LowVolumeObjects,
    RoundTripResult RoundTrip);

/// <summary>
/// Reads an export back the way osu! stable resolves hitsounds: the green line in effect 5 ms
/// after the object gives the index, volume and (for "auto") the sample set; an addition set of
/// "auto" follows the object's sample set; index 1 has no number in the file name, and index 0
/// means the skin. Used to sanity-check exports, not as the full resolver.
/// </summary>
public static class ExportCheck
{
    private static readonly string[] OsuFormats = [".wav", ".ogg", ".mp3"];

    public static ExportCheckResult Run(StandardExportResult export, IReadOnlyList<OsuLayer> layers, double leniencyMs = 15)
    {
        string folder = Path.GetDirectoryName(export.BeatmapPath)!;
        var beatmap = new BeatmapDecoder().Decode(File.ReadAllText(export.BeatmapPath));
        var objects = beatmap.HitObjects;

        var times = objects.Select(o => o.Time).OrderBy(t => t).ToArray();
        int hits = 0, placed = 0;
        foreach (double t in layers.SelectMany(l => l.TimesMs))
        {
            hits++;
            if (NearestDistance(times, t) <= leniencyMs + 0.5)   // object times are whole milliseconds
                placed++;
        }

        int lookups = 0, found = 0, maxIndex = 0, lowVolume = 0;
        double minVolume = double.MaxValue;
        var missing = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var o in objects)
        {
            var point = beatmap.BeatmapTiming.GetTimingPointAtTime(o.Time + 5);
            int index = o.CustomIndex != 0 ? o.CustomIndex : point.SampleIndex;
            double volume = o.SampleVolume != 0 ? o.SampleVolume : point.Volume;
            minVolume = Math.Min(minVolume, volume);
            if (volume < OsuVolume.Floor * 100 - 1e-6) lowVolume++;
            maxIndex = Math.Max(maxIndex, index);

            var normalSet = o.SampleSet != MtSampleSet.None ? o.SampleSet : point.SampleSet;
            var additionSet = o.AdditionSet != MtSampleSet.None ? o.AdditionSet : normalSet;
            var names = new List<string> { Name(normalSet, "normal", index) };
            if (o.Whistle) names.Add(Name(additionSet, "whistle", index));
            if (o.Finish) names.Add(Name(additionSet, "finish", index));
            if (o.Clap) names.Add(Name(additionSet, "clap", index));

            foreach (string name in names)
            {
                lookups++;
                if (index == 0) { missing.Add($"{name} (index 0 = skin)"); continue; }
                string? file = OsuFormats.Select(ext => name + ext).FirstOrDefault(f => File.Exists(Path.Combine(folder, f)));
                if (file is null) { missing.Add(name); continue; }
                found++;
                used.Add(file);
            }
        }

        var unused = export.SampleFiles.Where(f => !used.Contains(f)).ToList();
        return new ExportCheckResult(objects.Count, placed, hits, lookups, found, [.. missing], unused,
            objects.Count == 0 ? 0 : minVolume, maxIndex, lowVolume, OsuRoundTrip.Check(export.BeatmapPath));
    }

    private static string Name(MtSampleSet set, string sound, int index)
    {
        string bank = set switch
        {
            MtSampleSet.Soft => "soft",
            MtSampleSet.Drum => "drum",
            _ => "normal",
        };
        return index <= 1 ? $"{bank}-hit{sound}" : $"{bank}-hit{sound}{index}";
    }

    private static double NearestDistance(double[] sorted, double t)
    {
        int i = Array.BinarySearch(sorted, t);
        if (i >= 0) return 0;
        i = ~i;
        double best = double.MaxValue;
        if (i < sorted.Length) best = sorted[i] - t;
        if (i > 0) best = Math.Min(best, t - sorted[i - 1]);
        return best;
    }
}
