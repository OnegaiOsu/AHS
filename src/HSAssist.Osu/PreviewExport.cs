using Mapping_Tools.Core.BeatmapHelper;
using Mapping_Tools.Core.HitsoundStuff;
using Mapping_Tools.Core.Tools.HitsoundStudio;
using MtHitsound = Mapping_Tools.Core.BeatmapHelper.Enums.Hitsound;
using MtSampleSet = Mapping_Tools.Core.BeatmapHelper.Enums.SampleSet;

namespace HSAssist.Osu;

/// <summary>What the preview export wrote.</summary>
/// <param name="BeatmapPath">The preview difficulty.</param>
/// <param name="SampleFiles">Its sample files (named after the sounds, prefixed so they cannot clash with hitsound files).</param>
/// <param name="Objects">One object per sound per moment.</param>
public sealed record PreviewExportResult(string BeatmapPath, IReadOnlyList<string> SampleFiles, int Objects);

/// <summary>
/// The preview difficulty (Hitsound Studio's coinciding mode): one object per sound per moment,
/// each carrying its own sample file name, so every sound can be heard in the osu! editor. Meant
/// to live in the mapset as its own difficulty and be replaced on each export.
/// </summary>
public static class PreviewExport
{
    public const string DefaultDifficultyName = "HSAssist preview";
    public const string SamplePrefix = "hsa-";

    public static PreviewExportResult Run(IReadOnlyList<OsuLayer> layers, string baseBeatmapPath, string outputFolder,
        string difficultyName = DefaultDifficultyName)
    {
        var warnings = new List<string>();
        var engine = new HitsoundStudioEngine();
        var comparer = new SampleGeneratingArgsComparer();
        var studioLayers = layers.Select(l => StandardExport.ToStudioLayer(l, warnings)).ToList();
        var defaultSample = new Sample(MtSampleSet.None, MtHitsound.Normal, new SampleGeneratingArgs(), int.MaxValue, 1);

        var packages = engine.ZipLayers(studioLayers, defaultSample, 0, needNormalSample: false).ToList();
        engine.BalanceVolumes(packages, 0, alwaysFullVolume: false, individualVolume: true);
        var named = engine.BuildNamed(packages, null, maniaPositions: false, includeRegularHitsounds: false,
            allowGrowth: true, IsValid, comparer);

        // Write one file per distinct sound under a prefixed name, then point the objects at it.
        Directory.CreateDirectory(outputFolder);
        var schema = new SampleSchema();
        foreach (var group in named.Names.Where(n => n.Value.Length > 0).GroupBy(n => n.Value, StringComparer.Ordinal))
            schema[SamplePrefix + group.Key] = group.Select(n => n.Key).ToList();
        var files = SampleWriter.WriteSchema(schema, outputFolder, comparer, warnings);
        var fileOf = files.ToDictionary(f => Path.GetFileNameWithoutExtension(f), f => f, StringComparer.OrdinalIgnoreCase);

        var (beatmap, error, _) = OsuFiles.Decode(File.ReadAllText(baseBeatmapPath));
        if (beatmap is null) throw new InvalidDataException($"{Path.GetFileName(baseBeatmapPath)}: {error}");
        var redlines = beatmap.BeatmapTiming.Redlines.Select(p => p.Copy()).ToList();
        beatmap.HitObjects.Clear();
        foreach (var item in named.Events)
        {
            string file = item.Filename.Length > 0 && fileOf.TryGetValue(SamplePrefix + item.Filename, out var f) ? f : string.Empty;
            beatmap.HitObjects.Add(new HitObject(item.Pos, Math.Round(item.Time), 5, item.GetHitsounds(), item.SampleSet,
                item.Additions, item.CustomIndex, Math.Clamp(Math.Round(item.Volume * 100), 5, 100), file));
        }
        beatmap.BeatmapTiming.SetTimingPoints(redlines);
        beatmap.General["StackLeniency"] = new StringValue("0.0");
        beatmap.General["Mode"] = new StringValue("0");
        beatmap.Metadata["Version"] = new StringValue(difficultyName);
        // Its own difficulty in the mapset: it must not claim another difficulty's online ID.
        beatmap.Metadata["BeatmapID"] = new StringValue("0");
        beatmap.Difficulty["CircleSize"] = new StringValue("4");

        string path = Path.Combine(outputFolder, beatmap.GetFileName());
        File.WriteAllText(path, OsuFiles.Encode(beatmap));
        return new PreviewExportResult(path, files, beatmap.HitObjects.Count);
    }

    private static bool IsValid(SampleGeneratingArgs sample) =>
        !string.IsNullOrWhiteSpace(sample.Path) && File.Exists(sample.Path);
}
