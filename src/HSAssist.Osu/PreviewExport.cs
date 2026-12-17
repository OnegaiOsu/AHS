using Mapping_Tools.Core.BeatmapHelper;
using Mapping_Tools.Core.HitsoundStuff;
using Mapping_Tools.Core.Tools.HitsoundStudio;
using MtHitsound = Mapping_Tools.Core.BeatmapHelper.Enums.Hitsound;
using MtSampleSet = Mapping_Tools.Core.BeatmapHelper.Enums.SampleSet;

namespace HSAssist.Osu;

/// <summary>What the preview export wrote.</summary>
/// <param name="BeatmapPath">The preview difficulty.</param>
/// <param name="SampleFiles">None of its own: it plays the export's hitsound files.</param>
/// <param name="Objects">One circle per moment with a hitsound.</param>
public sealed record PreviewExportResult(string BeatmapPath, IReadOnlyList<string> SampleFiles, int Objects);

/// <summary>
/// The preview difficulty: a normal difficulty with a circle at every moment that has a hitsound,
/// hitsounded exactly as the export hitsounds the real difficulties: the same sample files, sample
/// sets, additions, custom indices and green-line volumes. No files of its own go into the mapset.
/// Meant to live in the mapset as its own difficulty and be replaced on each export.
/// </summary>
public static class PreviewExport
{
    public const string DefaultDifficultyName = "HSAssist preview";
    /// <summary>The prefix of the preview's own sample files in earlier versions (removed from the mapset on the next write).</summary>
    public const string SamplePrefix = "hsa-";

    public static PreviewExportResult Run(StandardExportResult export, string outputFolder, string difficultyName = DefaultDifficultyName)
    {
        var (beatmap, error, _) = OsuFiles.Decode(File.ReadAllText(export.BeatmapPath));
        if (beatmap is null) throw new InvalidDataException($"{Path.GetFileName(export.BeatmapPath)}: {error}");
        beatmap.Metadata["Version"] = new StringValue(difficultyName);
        // Its own difficulty in the mapset: it must not claim another difficulty's online ID.
        beatmap.Metadata["BeatmapID"] = new StringValue("0");
        Directory.CreateDirectory(outputFolder);
        string path = Path.Combine(outputFolder, beatmap.GetFileName());
        File.WriteAllText(path, OsuFiles.Encode(beatmap));
        return new PreviewExportResult(path, [], beatmap.HitObjects.Count);
    }
}
