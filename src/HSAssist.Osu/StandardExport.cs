using System.Globalization;
using Mapping_Tools.Core.BeatmapHelper;
using Mapping_Tools.Core.HitsoundStuff;
using Mapping_Tools.Core.Tools.HitsoundStudio;
using MtHitsound = Mapping_Tools.Core.BeatmapHelper.Enums.Hitsound;
using MtSampleSet = Mapping_Tools.Core.BeatmapHelper.Enums.SampleSet;

namespace HSAssist.Osu;

/// <summary>Settings for one packed standard export.</summary>
public sealed record StandardExportOptions
{
    /// <summary>A difficulty of the mapset: its red lines, metadata and file header are kept.</summary>
    public required string BaseBeatmapPath { get; init; }

    /// <summary>Where the hitsound difficulty and the sample files go. Never a live Songs folder.</summary>
    public required string OutputFolder { get; init; }

    /// <summary>The difficulty name of the exported map.</summary>
    public string DifficultyName { get; init; } = "Hitsounds";

    /// <summary>Events closer than this (from the first event of a moment) become one moment.</summary>
    public double GroupingLeniencyMs { get; init; } = 15;

    /// <summary>The first custom index handed out. 1 gives the files without a number.</summary>
    public int FirstCustomIndex { get; init; } = 1;

    /// <summary>
    /// The saved file plan. Read when it exists, so index numbers stay put between exports (new
    /// mixes get new numbers), and written back after the export.
    /// </summary>
    public string? SchemaPath { get; init; }

    /// <summary>Effects on every mixed hitsound file (the limiter seam). None by default.</summary>
    public IReadOnlyList<ISampleEffect> SlotEffects { get; init; } = [];
}

/// <summary>What one export wrote.</summary>
/// <param name="BeatmapPath">The hitsound difficulty.</param>
/// <param name="SampleFiles">Sample file names written to the output folder, sorted.</param>
/// <param name="Moments">Hit objects in the difficulty (one per moment).</param>
/// <param name="CustomIndices">Custom indices the schema uses.</param>
/// <param name="IndexChanges">How often the index changes along the map.</param>
/// <param name="Warnings">Things that were skipped or changed, in plain words.</param>
public sealed record StandardExportResult(
    string BeatmapPath,
    IReadOnlyList<string> SampleFiles,
    int Moments,
    int CustomIndices,
    int IndexChanges,
    IReadOnlyList<string> Warnings);

/// <summary>
/// The packed standard export of Mapping Tools' Hitsound Studio, run on HSAssist layers: moments
/// grouped, volumes moved onto green lines, custom indices allocated, a hitsound-only difficulty
/// (one circle per moment) and one mixed sample file per used slot. Mirrors
/// HitsoundStudioService.ExportStandardAsync, with HSAssist's own audio code for the files.
/// </summary>
public static class StandardExport
{
    /// <summary>Runs the export and writes into <see cref="StandardExportOptions.OutputFolder"/>.</summary>
    public static StandardExportResult Run(IReadOnlyList<OsuLayer> layers, StandardExportOptions options)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(options);
        if (layers.Count == 0)
            throw new ArgumentException("There are no layers to export.", nameof(layers));
        if (!File.Exists(options.BaseBeatmapPath))
            throw new FileNotFoundException("Base beatmap not found.", options.BaseBeatmapPath);

        var warnings = new List<string>();
        var studioLayers = layers.Select(layer => ToStudioLayer(layer, warnings)).ToList();
        var comparer = new SampleGeneratingArgsComparer();
        var engine = new HitsoundStudioEngine();

        // Moments with no hitnormal layer get this: no file, so osu! plays the skin's hitnormal.
        var defaultSample = new Sample(MtSampleSet.None, MtHitsound.Normal, new SampleGeneratingArgs(), int.MaxValue, 1);
        var packages = engine.ZipLayers(studioLayers, defaultSample, options.GroupingLeniencyMs).ToList();
        engine.BalanceVolumes(packages, roughness: 0, alwaysFullVolume: false);

        SampleSchema? previous = options.SchemaPath is { } schemaPath && File.Exists(schemaPath)
            ? SchemaFile.Read(schemaPath)
            : null;
        var standard = engine.BuildStandard(packages, previous, allowGrowth: true, options.FirstCustomIndex,
            IsValidSource, comparer);

        Directory.CreateDirectory(options.OutputFolder);
        string beatmapPath = WriteBeatmap(engine, options, standard.Events);
        var files = SampleWriter.WriteSchema(standard.Schema, options.OutputFolder, comparer, warnings, options.SlotEffects);
        if (options.SchemaPath is not null)
            SchemaFile.Write(options.SchemaPath, standard.Schema);

        return new StandardExportResult(
            beatmapPath,
            files,
            standard.Events.Count,
            standard.Schema.GetCustomIndices(comparer).Count,
            CountIndexChanges(standard.Events),
            warnings);
    }

    internal static HitsoundLayer ToStudioLayer(OsuLayer layer, List<string> warnings, bool checkFile = true)
    {
        if (checkFile && !File.Exists(layer.SamplePath))
            warnings.Add($"{layer.Name}: sample file not found, its {layer.TimesMs.Count} hits fall back to the skin sound ({layer.SamplePath})");
        if (layer.Volume is < 0 or > 1 || double.IsNaN(layer.Volume))
            throw new ArgumentOutOfRangeException(nameof(layer), $"{layer.Name}: volume {layer.Volume} is outside 0 to 1.");

        // osu! stores object times in whole milliseconds; rounding here also puts the green lines
        // on the same millisecond as their objects instead of a fraction after them.
        var args = new SampleGeneratingArgs(layer.SamplePath) { Volume = layer.Volume };
        return new HitsoundLayer(layer.Name, ToStudio(layer.SampleSet), ToStudio(layer.Hitsound), layer.Priority,
            new LayerImportArgs(), args, [.. layer.TimesMs.Select(t => Math.Round(t, MidpointRounding.AwayFromZero))]);
    }

    private static bool IsValidSource(SampleGeneratingArgs sample) =>
        !string.IsNullOrWhiteSpace(sample.Path) && File.Exists(sample.Path);

    /// <summary>Same steps as Hitsound Studio's ApplyExport for the standard mode.</summary>
    private static string WriteBeatmap(HitsoundStudioEngine engine, StandardExportOptions options,
        IReadOnlyList<HitsoundEvent> events)
    {
        var (beatmap, error, _) = OsuFiles.Decode(File.ReadAllText(options.BaseBeatmapPath));
        if (beatmap is null) throw new InvalidDataException($"{Path.GetFileName(options.BaseBeatmapPath)}: {error}");
        var timingPoints = engine.BuildStandardTimingPoints(beatmap.BeatmapTiming, events).ToList();

        beatmap.HitObjects.Clear();
        foreach (var item in events)
        {
            // Index and volume live in the green lines, so the objects carry 0 (inherit).
            beatmap.HitObjects.Add(new HitObject(item.Pos, item.Time, 5, item.GetHitsounds(),
                item.SampleSet, item.Additions, 0, 0, item.Filename));
        }
        beatmap.BeatmapTiming.SetTimingPoints(timingPoints);

        beatmap.General["StackLeniency"] = new StringValue("0.0");
        beatmap.General["Mode"] = new StringValue("0");
        beatmap.Metadata["Version"] = new StringValue(options.DifficultyName);
        beatmap.Difficulty["CircleSize"] = new StringValue(4.ToString(CultureInfo.InvariantCulture));

        string path = Path.Combine(options.OutputFolder, beatmap.GetFileName());
        File.WriteAllText(path, OsuFiles.Encode(beatmap));
        return path;
    }

    private static int CountIndexChanges(IReadOnlyList<HitsoundEvent> events)
    {
        int count = 0, last = -1;
        foreach (var item in events)
        {
            if (item.CustomIndex == last) continue;
            last = item.CustomIndex;
            count++;
        }
        return count;
    }

    /// <summary>
    /// What an export of these layers would need, without writing or rendering anything: the same
    /// grouping, balancing and index allocation as <see cref="Run"/> (every non-empty sample path
    /// counts as present). This is the budget meter's count.
    /// </summary>
    public static (int Moments, int CustomIndices, int SampleFiles) Estimate(IReadOnlyList<OsuLayer> layers,
        double groupingLeniencyMs = 15, int firstCustomIndex = 1)
    {
        if (layers.Count == 0) return (0, 0, 0);
        var warnings = new List<string>();
        var comparer = new SampleGeneratingArgsComparer(false);
        var engine = new HitsoundStudioEngine();
        var defaultSample = new Sample(MtSampleSet.None, MtHitsound.Normal, new SampleGeneratingArgs(), int.MaxValue, 1);
        var packages = engine.ZipLayers(layers.Select(l => ToStudioLayer(l, warnings, checkFile: false)), defaultSample, groupingLeniencyMs).ToList();
        engine.BalanceVolumes(packages, 0, false);
        var standard = engine.BuildStandard(packages, null, true, firstCustomIndex, s => !string.IsNullOrWhiteSpace(s.Path), comparer);
        int files = standard.Schema.Count(entry => entry.Value.Any(s => !string.IsNullOrWhiteSpace(s.Path)));
        return (standard.Events.Count, standard.Schema.GetCustomIndices(comparer).Count, files);
    }

    internal static MtSampleSet ToStudio(OsuSampleSet set) => set switch
    {
        OsuSampleSet.Normal => MtSampleSet.Normal,
        OsuSampleSet.Soft => MtSampleSet.Soft,
        OsuSampleSet.Drum => MtSampleSet.Drum,
        _ => throw new ArgumentOutOfRangeException(nameof(set)),
    };

    internal static MtHitsound ToStudio(OsuHitsound hitsound) => hitsound switch
    {
        OsuHitsound.Normal => MtHitsound.Normal,
        OsuHitsound.Whistle => MtHitsound.Whistle,
        OsuHitsound.Finish => MtHitsound.Finish,
        OsuHitsound.Clap => MtHitsound.Clap,
        _ => throw new ArgumentOutOfRangeException(nameof(hitsound)),
    };
}
