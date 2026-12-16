using System.Globalization;
using System.Text.Json;
using Mapping_Tools.Core.BeatmapHelper;
using Mapping_Tools.Core.BeatmapHelper.BeatDivisors;
using Mapping_Tools.Core.HitsoundStuff;
using Mapping_Tools.Core.Tools.HitsoundCopier;
using Mapping_Tools.Core.Tools.HitsoundCopier.Models;
using MtSampleSet = Mapping_Tools.Core.BeatmapHelper.Enums.SampleSet;

namespace HSAssist.Osu;

/// <summary>How the Copier treats a difficulty's own hitsounds.</summary>
public enum CopyMode
{
    /// <summary>Only objects that get a hitsound change; the rest keep what they had (Mapping Tools' "overwrite only defined").</summary>
    Smart,
    /// <summary>Every object's hitsounds are cleared first, then the matched ones are set.</summary>
    OverwriteEverything,
}

/// <summary>Settings for applying the hitsounds to a mapset.</summary>
public sealed record ApplyOptions
{
    /// <summary>The mapset folder (in osu!'s Songs folder) the files are written into.</summary>
    public required string MapsetFolder { get; init; }

    /// <summary>File names of the difficulties that receive the hitsounds.</summary>
    public required IReadOnlyList<string> Difficulties { get; init; }

    /// <summary>The project's own osu folder: staging, the saved sample schema and the backups.</summary>
    public required string WorkFolder { get; init; }

    /// <summary>The difficulty whose red lines and metadata the hitsound difficulty is built on. Default: the first ticked one.</summary>
    public string? BaseDifficulty { get; init; }

    public CopyMode Mode { get; init; } = CopyMode.Smart;

    /// <summary>Hits that land on no object sound through slider ticks and slider bodies (smart mode only). Off: they are dropped.</summary>
    public bool HitsOnNoObject { get; init; }

    /// <summary>
    /// Also write the preview difficulty (one object per sound, with its own hsa- sample files) into
    /// the mapset. Off: the mapset gets only what its maps play, and a preview difficulty and hsa-
    /// files an earlier export left there are removed (backed up).
    /// </summary>
    public bool PreviewDifficulty { get; init; }

    /// <summary>How far a hit may be from an object and still land on it.</summary>
    public double LeniencyMs { get; init; } = 5;

    /// <summary>
    /// Sections whose objects and moments without a hitnormal play a picked sample instead of the
    /// skin's. A section left out keeps the skin's hitnormal.
    /// </summary>
    public IReadOnlyList<SectionHitnormal> Hitnormals { get; init; } = [];

    /// <summary>See <see cref="StandardExportOptions.VolumeTolerance"/>.</summary>
    public double VolumeTolerance { get; init; }

    /// <summary>See <see cref="StandardExportOptions.TrimLatePeaks"/>.</summary>
    public bool TrimLatePeaks { get; init; } = true;

    /// <summary>Slider ends that get no hit are muted (5 % volume, Mapping Tools' slider-end muting).</summary>
    public bool MuteSliderEnds { get; init; }
}

/// <summary>A section's default hitnormal: from <see cref="StartMs"/> (inclusive) to <see cref="EndMs"/>, the sample in <see cref="SamplePath"/>.</summary>
public sealed record SectionHitnormal(string Section, double StartMs, double EndMs, string SamplePath);

/// <summary>What applying does to one difficulty.</summary>
public sealed record DifficultyPlan(
    string FileName,
    string Version,
    string? Error,
    IReadOnlyList<string> Notes,
    int SourceHits,
    int Matched,
    int Unmatched,
    int ObjectsChanged,
    int ObjectsCleared,
    int ObjectsWithOwnHitsoundsChanged,
    bool TimingSafe,
    IReadOnlyDictionary<string, int[]> ChangedLines,
    IReadOnlyList<string> DiffPreview)
{
    /// <summary>Written only when it can be read, its timing survives, and something changes.</summary>
    public bool WillWrite => Error is null && TimingSafe && ChangedLines.Count > 0;
}

/// <summary>One file the write step creates, replaces or removes in the mapset folder.</summary>
/// <param name="Name">File name in the mapset folder.</param>
/// <param name="Action">"new", "replace" or "remove".</param>
/// <param name="Kind">"difficulty", "sample", "tick sample" or "preview".</param>
/// <param name="Source">The staged file that is copied in (null for a removal).</param>
public sealed record PlannedFile(string Name, string Action, string Kind, string? Source);

/// <summary>A warning shown before writing. Code names the feature it comes from (H1 to H5, F1, F2).</summary>
public sealed record ApplyWarning(string Code, string Text);

/// <summary>Everything a write would do, worked out on copies. Nothing in the mapset has changed yet.</summary>
public sealed record ApplyPlan(
    ApplyOptions Options,
    string StagingFolder,
    StandardExportResult Export,
    ExportCheckResult Check,
    PreviewExportResult? Preview,
    IReadOnlyList<DifficultyPlan> Difficulties,
    IReadOnlyList<PlannedFile> Files,
    IReadOnlyList<ApplyWarning> Warnings,
    int TickSamples);

/// <summary>A finished write, and where its backup is.</summary>
public sealed record WriteResult(string BackupFolder, int Created, int Replaced, int Removed);

/// <summary>A backup of one write: restoring it puts the mapset back as it was before.</summary>
public sealed record BackupManifest(
    string MapsetFolder,
    DateTime Time,
    List<string> Created,
    List<string> Replaced,
    List<string> Removed,
    bool Complete,
    bool Restored);

/// <summary>
/// Applies HSAssist's hitsounds to a mapset in two steps. <see cref="Plan"/> runs everything on
/// copies in the project's staging folder: the packed export, the Copier on each ticked
/// difficulty, the preview difficulty, and the checks. <see cref="Write"/> then backs up every
/// file it is about to replace or remove and copies the staged files in. <see cref="Restore"/>
/// undoes a write from its backup.
/// </summary>
public static class MapsetApply
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static ApplyPlan Plan(IReadOnlyList<OsuLayer> layers, ApplyOptions options)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(options);
        if (!Directory.Exists(options.MapsetFolder))
            throw new DirectoryNotFoundException($"Mapset folder not found: {options.MapsetFolder}");
        if (options.Difficulties.Count == 0)
            throw new ArgumentException("Tick at least one difficulty.", nameof(options));
        if (options.HitsOnNoObject && options.Mode != CopyMode.Smart)
            throw new ArgumentException("Hits on no object sound through slider ticks and bodies only in smart mode (a Mapping Tools rule).", nameof(options));

        string staging = Path.Combine(options.WorkFolder, "staging");
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        string hitsoundFolder = Path.Combine(staging, "hitsounds");
        string difficultyFolder = Path.Combine(staging, "difficulties");
        string tickFolder = Path.Combine(staging, "ticks");
        string previewFolder = Path.Combine(staging, "preview");
        foreach (string folder in new[] { hitsoundFolder, difficultyFolder, tickFolder, previewFolder })
            Directory.CreateDirectory(folder);

        // The saved schema keeps index numbers stable; the staged copy is saved back only on write.
        string savedSchema = Path.Combine(options.WorkFolder, "sample-schema.json");
        string stagedSchema = Path.Combine(staging, "sample-schema.json");
        if (File.Exists(savedSchema)) File.Copy(savedSchema, stagedSchema);

        string baseName = options.BaseDifficulty ?? options.Difficulties[0];
        string basePath = Path.Combine(options.MapsetFolder, baseName);
        layers = [.. layers, .. DefaultHitnormals(layers, options)];
        var export = StandardExport.Run(layers, new StandardExportOptions
        {
            BaseBeatmapPath = basePath,
            OutputFolder = hitsoundFolder,
            SchemaPath = stagedSchema,
            VolumeTolerance = options.VolumeTolerance,
            TrimLatePeaks = options.TrimLatePeaks,
        });
        var check = ExportCheck.Run(export, layers);

        var firstSamples = OsuFiles.FirstSamples(options.MapsetFolder);
        var sourceSamples = OsuFiles.FirstSamples(hitsoundFolder);
        var tickSchema = new SampleSchema();
        var copier = new HitsoundCopierEngineOptions
        {
            CopyMode = options.Mode == CopyMode.Smart ? HitsoundCopierCopyMode.OverwriteOnlyDefined : HitsoundCopierCopyMode.OverwriteEverything,
            TemporalLeniency = options.LeniencyMs,
            CopyToSliderTicks = options.HitsOnNoObject,
            CopyToSliderSlides = options.HitsOnNoObject,
            // Every slider end without a hit, on any snap and of any length (Mapping Tools' muting
            // otherwise spares ends on whole beats and short sliders).
            MuteSliderends = options.MuteSliderEnds,
            MutedDivisors = [new RationalBeatDivisor(1), new RationalBeatDivisor(4), new RationalBeatDivisor(3), new RationalBeatDivisor(8),
                             new RationalBeatDivisor(6), new RationalBeatDivisor(16), new RationalBeatDivisor(12)],
            MinLength = 0,
        };

        var difficulties = new List<DifficultyPlan>();
        foreach (string name in options.Difficulties.Distinct(StringComparer.OrdinalIgnoreCase))
            difficulties.Add(PlanDifficulty(name, options, export.BeatmapPath, copier, firstSamples, hitsoundFolder,
                sourceSamples, tickSchema, difficultyFolder));

        var warnings = new List<string>();
        var tickFiles = SampleWriter.WriteSchema(tickSchema, tickFolder, new SampleGeneratingArgsComparer(), warnings);
        var preview = options.PreviewDifficulty ? PreviewExport.Run(layers, basePath, previewFolder) : null;

        var files = PlanFiles(options.MapsetFolder, difficulties, difficultyFolder, export, hitsoundFolder, tickFiles, tickFolder, preview, previewFolder);
        var allWarnings = Warn(options, layers, export, check, difficulties, files, warnings,
            hitsoundFolder, tickFolder, previewFolder);
        return new ApplyPlan(options, staging, export, check, preview, difficulties, files, allWarnings, tickFiles.Count);
    }

    /// <summary>
    /// The sections' picked hitnormals as layers: at every object of the ticked difficulties (and
    /// every moment of the lanes) in the section that has no hitnormal of its own. Slider ends are
    /// left out when they are muted. Filed under the hitnormal lanes' sample set, else soft.
    /// </summary>
    internal static List<OsuLayer> DefaultHitnormals(IReadOnlyList<OsuLayer> layers, ApplyOptions options)
    {
        var picked = options.Hitnormals.Where(h => File.Exists(h.SamplePath)).ToList();
        if (picked.Count == 0) return [];
        var normals = layers.Where(l => l.Hitsound == OsuHitsound.Normal).SelectMany(l => l.TimesMs).Order().ToList();
        var set = layers.FirstOrDefault(l => l.Hitsound == OsuHitsound.Normal)?.SampleSet ?? OsuSampleSet.Soft;
        var times = new SortedSet<double>(layers.SelectMany(l => l.TimesMs).Select(t => Math.Round(t)));
        foreach (string name in options.Difficulties.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string path = Path.Combine(options.MapsetFolder, name);
            if (!File.Exists(path) || OsuFiles.Decode(File.ReadAllText(path)).Beatmap is not { } map) continue;
            foreach (var item in map.GetTimeline().TimelineObjects)
            {
                if (options.MuteSliderEnds && (item.IsSliderEnd || item.IsSpinnerEnd)) continue;
                times.Add(Math.Round(item.Time));
            }
        }
        bool HasNormal(double t)
        {
            int i = normals.BinarySearch(t);
            if (i < 0) i = ~i;
            return (i < normals.Count && Math.Abs(normals[i] - t) <= 15) || (i > 0 && Math.Abs(normals[i - 1] - t) <= 15);
        }
        var result = new List<OsuLayer>();
        foreach (var section in picked)
        {
            var at = times.Where(t => t >= section.StartMs && t < section.EndMs && !HasNormal(t)).ToList();
            if (at.Count > 0)
                result.Add(new OsuLayer($"hitnormal {section.Section}", set, OsuHitsound.Normal, section.SamplePath, at) { Priority = int.MaxValue - 1 });
        }
        return result;
    }

    private static DifficultyPlan PlanDifficulty(string name, ApplyOptions options, string sourcePath,
        HitsoundCopierEngineOptions copier, Dictionary<string, string> firstSamples, string hitsoundFolder,
        Dictionary<string, string> sourceSamples, SampleSchema tickSchema, string difficultyFolder)
    {
        string path = Path.Combine(options.MapsetFolder, name);
        if (!File.Exists(path))
            return Failed(name, "File not found in the mapset");
        string original = File.ReadAllText(path);
        var (target, error, notes) = OsuFiles.Decode(original);
        if (target is null)
            return Failed(name, error!);
        string version = target.Metadata.TryGetValue("Version", out var v) ? v.Value : name;

        var before = Snapshot(target);
        var (source, sourceError, _) = OsuFiles.Decode(File.ReadAllText(sourcePath));   // a fresh copy: the Copier marks it
        if (source is null) throw new InvalidDataException($"The hitsound difficulty cannot be read back: {sourceError}");

        HitsoundSampleAssignment? Assign(HitsoundSampleAssignmentRequest request)
        {
            var sources = new List<SampleGeneratingArgs>();
            foreach (string filename in request.SourceFilenames)
            {
                string file = Path.IsPathRooted(filename) ? filename : Path.Combine(hitsoundFolder, filename);
                string key = Path.Combine(Path.GetDirectoryName(file) ?? hitsoundFolder, Path.GetFileNameWithoutExtension(file));
                if (sourceSamples.TryGetValue(key, out string? canonical)) sources.Add(new SampleGeneratingArgs(canonical));
                else if (File.Exists(file)) sources.Add(new SampleGeneratingArgs(file));
            }
            if (sources.Count == 0) return null;
            var existing = tickSchema.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool added = tickSchema.AddHitsound(sources, request.Role, request.SampleSet, out int index, out var set, request.StartIndex);
            var addedSchema = new SampleSchema();
            if (added)
                foreach (string key in tickSchema.Keys.Where(k => !existing.Contains(k)))
                    addedSchema.Add(key, tickSchema[key]);
            return new HitsoundSampleAssignment(index, set, addedSchema);
        }

        var result = HitsoundCopierEngine.Apply(target, source, copier, options.MapsetFolder, firstSamples,
            hitsoundFolder, sourceSamples, Assign, tickSchema);
        string written = OsuFiles.Encode(target);

        // Judge the file as osu! will read it: decode what would be written.
        var (reread, rereadError, _) = OsuFiles.Decode(written);
        if (reread is null)
            return Failed(name, $"The changed file could not be read back ({rereadError}); it will not be written");
        var after = Snapshot(reread);

        int changed = 0, cleared = 0, ownChanged = 0;
        for (int i = 0; i < Math.Min(before.Objects.Count, after.Objects.Count); i++)
        {
            if (before.Objects[i] == after.Objects[i]) continue;
            changed++;
            if (before.Objects[i].HasOwn)
            {
                ownChanged++;
                if (!after.Objects[i].HasOwn) cleared++;
            }
        }
        bool timingSafe = before.Objects.Count == after.Objects.Count
                          && before.Redlines.SequenceEqual(after.Redlines)
                          && before.Velocities.SequenceEqual(after.Velocities);

        var (_, removed, added) = OsuRoundTrip.Compare(original, written);
        var bySection = removed.Select(l => (l.Section, Removed: 1, Added: 0))
            .Concat(added.Select(l => (l.Section, Removed: 0, Added: 1)))
            .GroupBy(x => x.Section)
            .ToDictionary(g => g.Key, g => new[] { g.Sum(x => x.Removed), g.Sum(x => x.Added) });
        var preview = removed.Take(6).Select(l => $"- {l.Section} {l.Text}")
            .Concat(added.Take(6).Select(l => $"+ {l.Section} {l.Text}")).ToList();

        if (bySection.Count > 0 && timingSafe)
            File.WriteAllText(Path.Combine(difficultyFolder, name), written);

        int sourceHits = source.HitObjects.Count;
        return new DifficultyPlan(name, version, null, notes, sourceHits, result.MatchedHitsoundCount,
            Math.Max(0, sourceHits - result.MatchedHitsoundCount), changed, cleared, ownChanged, timingSafe, bySection, preview);
    }

    private static DifficultyPlan Failed(string name, string error) =>
        new(name, name, error, [], 0, 0, 0, 0, 0, 0, false, new Dictionary<string, int[]>(), []);

    private sealed record ObjectState(string Key, bool HasOwn);

    private sealed record MapState(List<ObjectState> Objects, List<string> Redlines, List<string> Velocities);

    /// <summary>What decides each object's sound, the red lines, and the slider velocity at each object.</summary>
    private static MapState Snapshot(Beatmap map)
    {
        var objects = new List<ObjectState>();
        var velocities = new List<string>();
        foreach (var o in map.HitObjects.OrderBy(o => o.Time))
        {
            bool own = o.Hitsounds != 0 || o.SampleSet != MtSampleSet.None || o.AdditionSet != MtSampleSet.None
                       || o.CustomIndex != 0 || o.SampleVolume != 0 || !string.IsNullOrEmpty(o.Filename)
                       || o.EdgeHitsounds.Any(h => h != 0)
                       || o.EdgeSampleSets.Any(s => s != MtSampleSet.None) || o.EdgeAdditionSets.Any(s => s != MtSampleSet.None);
            var point = map.BeatmapTiming.GetTimingPointAtTime(o.Time + 5);
            string key = string.Join('|', o.Time.ToString(CultureInfo.InvariantCulture), o.Hitsounds, o.SampleSet, o.AdditionSet,
                o.CustomIndex, o.SampleVolume.ToString(CultureInfo.InvariantCulture), o.Filename,
                string.Join(',', o.EdgeHitsounds), string.Join(',', o.EdgeSampleSets), string.Join(',', o.EdgeAdditionSets),
                point.SampleSet, point.SampleIndex, point.Volume.ToString(CultureInfo.InvariantCulture));
            objects.Add(new ObjectState(key, own));
            velocities.Add(o.IsSlider ? Math.Round(o.SliderVelocity, 6).ToString(CultureInfo.InvariantCulture) : "-");
        }
        var redlines = map.BeatmapTiming.Redlines
            .Select(p => string.Join('|', p.Offset.ToString(CultureInfo.InvariantCulture), p.MpB.ToString("R", CultureInfo.InvariantCulture), p.Meter.TempoNumerator))
            .ToList();
        return new MapState(objects, redlines, velocities);
    }

    private static List<PlannedFile> PlanFiles(string mapset, IReadOnlyList<DifficultyPlan> difficulties, string difficultyFolder,
        StandardExportResult export, string hitsoundFolder, IReadOnlyList<string> tickFiles, string tickFolder,
        PreviewExportResult? preview, string previewFolder)
    {
        var files = new List<PlannedFile>();
        foreach (var d in difficulties.Where(d => d.WillWrite))
            files.Add(new PlannedFile(d.FileName, "replace", "difficulty", Path.Combine(difficultyFolder, d.FileName)));

        void AddSamples(IEnumerable<string> names, string folder, string kind)
        {
            foreach (string name in names)
            {
                string target = Path.Combine(mapset, name);
                files.Add(new PlannedFile(name, File.Exists(target) ? "replace" : "new", kind, Path.Combine(folder, name)));
                // The same name in another format would compete with the new file: it is backed up and removed.
                foreach (string extension in OsuFiles.SampleFormats)
                {
                    string other = Path.GetFileNameWithoutExtension(name) + extension;
                    if (!other.Equals(name, StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(mapset, other)))
                        files.Add(new PlannedFile(other, "remove", kind, null));
                }
            }
        }

        AddSamples(export.SampleFiles, hitsoundFolder, "sample");
        AddSamples(tickFiles, tickFolder, "tick sample");
        if (preview is not null)
        {
            string name = Path.GetFileName(preview.BeatmapPath);
            files.Add(new PlannedFile(name, File.Exists(Path.Combine(mapset, name)) ? "replace" : "new", "preview", preview.BeatmapPath));
            AddSamples(preview.SampleFiles, previewFolder, "preview");
        }
        else
        {
            // What an earlier export's preview left in the mapset: its difficulty and its hsa- files.
            foreach (string path in Directory.EnumerateFiles(mapset))
            {
                string name = Path.GetFileName(path);
                bool previewMap = name.EndsWith($"[{PreviewExport.DefaultDifficultyName}].osu", StringComparison.OrdinalIgnoreCase);
                bool previewSample = name.StartsWith(PreviewExport.SamplePrefix, StringComparison.OrdinalIgnoreCase)
                                     && OsuFiles.SampleFormats.Contains(Path.GetExtension(name).ToLowerInvariant());
                if (previewMap || previewSample) files.Add(new PlannedFile(name, "remove", "preview", null));
            }
        }
        return files;
    }

    private static List<ApplyWarning> Warn(ApplyOptions options, IReadOnlyList<OsuLayer> layers, StandardExportResult export,
        ExportCheckResult check, IReadOnlyList<DifficultyPlan> difficulties, IReadOnlyList<PlannedFile> files,
        List<string> tickWarnings, string hitsoundFolder, string tickFolder, string previewFolder)
    {
        var warnings = new List<ApplyWarning>();

        foreach (string w in export.Warnings.Concat(tickWarnings))
            warnings.Add(new("H2", w));
        foreach (var file in files.Where(f => f.Source is not null && f.Action != "remove"
                     && (f.Kind is "sample" or "tick sample" || f.Kind == "preview" && f.Name.StartsWith(PreviewExport.SamplePrefix, StringComparison.OrdinalIgnoreCase))))
            foreach (string problem in SampleChecks.Check(file.Source!))
                warnings.Add(new("H2", $"{file.Name}: {problem}"));

        if (check.LowVolumeObjects > 0)
            warnings.Add(new("H3", $"{check.LowVolumeObjects} hitsound objects have a green-line volume of 5 % or less, which osu! barely plays"));

        foreach (var d in difficulties)
        {
            if (d.Error is not null) { warnings.Add(new("F1", $"{d.FileName}: {d.Error}")); continue; }
            foreach (string note in d.Notes) warnings.Add(new("F1", $"{d.Version}: {note}"));
            if (!d.TimingSafe)
                warnings.Add(new("F2", $"{d.Version}: red lines or slider velocity would change, so this difficulty will not be written"));
            if (d.ObjectsWithOwnHitsoundsChanged > 0)
                warnings.Add(new("H4", $"{d.Version}: {d.ObjectsWithOwnHitsoundsChanged} objects that already had hitsounds change, " +
                                       $"{d.ObjectsCleared} of them lose all their own hitsounds"));
            if (d.Unmatched > 0 && !options.HitsOnNoObject)
                warnings.Add(new("E7", $"{d.Version}: {d.Unmatched} of {d.SourceHits} hitsound moments land on no object and are dropped"));
        }

        if (check.MaxIndex >= 90)
            warnings.Add(new("H5", $"Custom indices reach {check.MaxIndex}; Mapping Tools starts slider tick and slide samples at 100"));
        return warnings;
    }

    /// <summary>
    /// Writes a plan into its mapset. Every file that is replaced or removed is copied into a new
    /// backup folder first, and the manifest is saved before anything in the mapset changes.
    /// </summary>
    public static WriteResult Write(ApplyPlan plan)
    {
        string mapset = plan.Options.MapsetFolder;
        if (!Directory.Exists(mapset)) throw new DirectoryNotFoundException(mapset);
        foreach (var file in plan.Files.Where(f => f.Source is not null && !File.Exists(f.Source)))
            throw new FileNotFoundException("A staged file is missing; run the dry run again.", file.Source);
        if (plan.Files.Count == 0) throw new InvalidOperationException("Nothing to write.");

        string backup = Path.Combine(plan.Options.WorkFolder, "backups", DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        string saved = Path.Combine(backup, "files");
        Directory.CreateDirectory(saved);
        var manifest = new BackupManifest(mapset, DateTime.Now, [], [], [], Complete: false, Restored: false);

        foreach (var file in plan.Files)
        {
            string target = Path.Combine(mapset, file.Name);
            bool exists = File.Exists(target);
            if (exists) File.Copy(target, Path.Combine(saved, file.Name), overwrite: true);
            if (file.Action == "remove") { if (exists) manifest.Removed.Add(file.Name); }
            else if (exists) manifest.Replaced.Add(file.Name);
            else manifest.Created.Add(file.Name);
        }
        SaveManifest(backup, manifest);

        foreach (var file in plan.Files)
        {
            string target = Path.Combine(mapset, file.Name);
            if (file.Action == "remove") File.Delete(target);
            else File.Copy(file.Source!, target, overwrite: true);
        }
        SaveManifest(backup, manifest with { Complete = true });

        string stagedSchema = Path.Combine(plan.StagingFolder, "sample-schema.json");
        if (File.Exists(stagedSchema))
            File.Copy(stagedSchema, Path.Combine(plan.Options.WorkFolder, "sample-schema.json"), overwrite: true);
        return new WriteResult(backup, manifest.Created.Count, manifest.Replaced.Count, manifest.Removed.Count);
    }

    /// <summary>Puts the mapset back as it was before the write that made <paramref name="backupFolder"/>.</summary>
    public static BackupManifest Restore(string backupFolder)
    {
        var manifest = ReadManifest(backupFolder);
        if (manifest.Restored) throw new InvalidOperationException("This backup has already been restored.");
        foreach (string name in manifest.Created)
            File.Delete(Path.Combine(manifest.MapsetFolder, name));
        foreach (string name in manifest.Replaced.Concat(manifest.Removed))
            File.Copy(Path.Combine(backupFolder, "files", name), Path.Combine(manifest.MapsetFolder, name), overwrite: true);
        var restored = manifest with { Restored = true };
        SaveManifest(backupFolder, restored);
        return restored;
    }

    /// <summary>The backups of a project, newest first.</summary>
    public static IReadOnlyList<(string Folder, BackupManifest Manifest)> Backups(string workFolder)
    {
        string root = Path.Combine(workFolder, "backups");
        if (!Directory.Exists(root)) return [];
        return Directory.EnumerateDirectories(root)
            .Where(d => File.Exists(Path.Combine(d, "manifest.json")))
            .Select(d => (d, ReadManifest(d)))
            .OrderByDescending(b => b.Item2.Time)
            .ToList();
    }

    private static BackupManifest ReadManifest(string folder) =>
        JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(Path.Combine(folder, "manifest.json")), Json)
        ?? throw new InvalidDataException($"Empty backup manifest in {folder}");

    private static void SaveManifest(string folder, BackupManifest manifest) =>
        File.WriteAllText(Path.Combine(folder, "manifest.json"), JsonSerializer.Serialize(manifest, Json));
}
