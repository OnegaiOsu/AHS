using Mapping_Tools.Core.BeatmapHelper;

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
    public const string DefaultDifficultyName = "hs-preview";
    /// <summary>What the preview was called in earlier versions: replaced by the new one, or removed, on the next write.</summary>
    public const string OldDifficultyName = "HSAssist preview";
    /// <summary>
    /// The tag every preview carries. Anyone may call a difficulty of their own "hs-preview", so only one with this
    /// tag is ever replaced or removed (the osu! editor keeps tags when it saves; it drops comments).
    /// </summary>
    public const string Tag = "ahs-preview";
    /// <summary>The prefix of the preview's own sample files in earlier versions (removed from the mapset on the next write).</summary>
    public const string SamplePrefix = "hsa-";

    public static PreviewExportResult Run(StandardExportResult export, string outputFolder, string difficultyName = DefaultDifficultyName)
    {
        var (beatmap, error, _) = OsuFiles.Decode(File.ReadAllText(export.BeatmapPath));
        if (beatmap is null) throw new InvalidDataException($"{Path.GetFileName(export.BeatmapPath)}: {error}");
        beatmap.Metadata["Version"] = new StringValue(difficultyName);
        string tags = beatmap.Metadata.TryGetValue("Tags", out var own) ? own.Value : "";
        // The map it is built on may be a preview from before.
        if (!tags.Split(' ').Contains(Tag, StringComparer.OrdinalIgnoreCase)) tags = $"{tags} {Tag}".Trim();
        beatmap.Metadata["Tags"] = new StringValue(tags);
        // Its own difficulty in the mapset: it must not claim another difficulty's online ID.
        beatmap.Metadata["BeatmapID"] = new StringValue("0");
        Directory.CreateDirectory(outputFolder);
        string path = Path.Combine(outputFolder, beatmap.GetFileName());
        File.WriteAllText(path, OsuFiles.Encode(beatmap));
        return new PreviewExportResult(path, [], beatmap.HitObjects.Count);
    }

    /// <summary>Whether a mapset file is a preview this program wrote: the old name, or the new one with <see cref="Tag"/>.</summary>
    public static bool IsOurs(string path)
    {
        string name = Path.GetFileName(path);
        if (name.EndsWith($"[{OldDifficultyName}].osu", StringComparison.OrdinalIgnoreCase)) return true;
        return name.EndsWith($"[{DefaultDifficultyName}].osu", StringComparison.OrdinalIgnoreCase) && File.Exists(path)
               && File.ReadLines(path).FirstOrDefault(l => l.StartsWith("Tags:", StringComparison.OrdinalIgnoreCase)) is { } line
               && line["Tags:".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Contains(Tag, StringComparer.OrdinalIgnoreCase);
    }
}
