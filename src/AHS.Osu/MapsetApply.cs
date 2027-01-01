using System.Globalization;
using System.Text.Json;
using AHS.Core.Audio;
using AHS.Core.IO;
using Mapping_Tools.Core.BeatmapHelper;
using Mapping_Tools.Core.BeatmapHelper.BeatDivisors;
using Mapping_Tools.Core.HitsoundStuff;
using Mapping_Tools.Core.Tools.HitsoundCopier;
using Mapping_Tools.Core.Tools.HitsoundCopier.Models;
using MtSampleSet = Mapping_Tools.Core.BeatmapHelper.Enums.SampleSet;

namespace AHS.Osu;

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

    /// <summary>File names of the difficulties that receive the hitsounds (none: only the preview is written).</summary>
    public required IReadOnlyList<string> Difficulties { get; init; }

    /// <summary>The project's own osu folder: staging, the saved sample schema and the backups.</summary>
    public required string WorkFolder { get; init; }

    /// <summary>The difficulty whose red lines and metadata the hitsound difficulty is built on. Default: the first ticked one, else <see cref="MapsetApply.BaseOf"/>.</summary>
    public string? BaseDifficulty { get; init; }

    public CopyMode Mode { get; init; } = CopyMode.Smart;

    /// <summary>
    /// Hits that land on no object play on a slider tick at that moment, a bit quieter (<see cref="SliderSounds.TickDb"/>; smart
    /// mode only). Off, or without a tick there: they are dropped.
    /// </summary>
    public bool HitsOnNoObject { get; init; }

    /// <summary>
    /// Also write the preview difficulty (hs-preview: a circle at every hitsound moment) into the
    /// mapset. Off: the mapset gets only what its maps play, and a preview difficulty and hsa-
    /// files an earlier export left there are removed (backed up).
    /// </summary>
    public bool PreviewDifficulty { get; init; }

    /// <summary>How far a hit may be from an object and still land on it.</summary>
    public double LeniencyMs { get; init; } = 5;

    /// <summary>See <see cref="StandardExportOptions.Format"/>.</summary>
    public SampleFormat Format { get; init; } = SampleFormat.Default;

    /// <summary>See <see cref="StandardExportOptions.StrictHitnormals"/>.</summary>
    public bool StrictHitnormals { get; init; } = true;

    /// <summary>See <see cref="StandardExportOptions.DefaultHitnormal"/>.</summary>
    public DefaultHitnormal? DefaultHitnormal { get; init; }

    /// <summary>See <see cref="StandardExportOptions.LevelStepDb"/>.</summary>
    public double LevelStepDb { get; init; }

    /// <summary>See <see cref="StandardExportOptions.TrimLatePeaks"/>.</summary>
    public bool TrimLatePeaks { get; init; } = true;

    /// <summary>Slider ends that get no hit are muted (5 % volume, Mapping Tools' slider-end muting).</summary>
    public bool MuteSliderEnds { get; init; }

    /// <summary>
    /// Sliders make no slide sound: an empty sliderslide file for every sample set and custom index of the ticked difficulties
    /// and the preview that a slider of the mapset plays. Off: the ones earlier exports wrote are removed.
    /// </summary>
    public bool MuteSliderSlides { get; init; }
}


/// <summary>What applying does to one difficulty.</summary>
/// <param name="Unmatched">Hits that land on no object.</param>
/// <param name="OnTicks">Those of them that play on a slider tick.</param>
public sealed record DifficultyPlan(
    string FileName,
    string Version,
    string? Error,
    IReadOnlyList<string> Notes,
    int SourceHits,
    int Matched,
    int Unmatched,
    int OnTicks,
    int ObjectsChanged,
    int ObjectsCleared,
    int ObjectsWithOwnHitsoundsChanged,
    bool TimingSafe,
    IReadOnlyDictionary<string, int[]> ChangedLines,
    IReadOnlyList<string> DiffPreview)
{
    /// <summary>Hits that are not heard in it.</summary>
    public int Dropped => Unmatched - OnTicks;

    /// <summary>When something in it has to be clicked, in osu! milliseconds: circles, slider heads and the heads of held notes.</summary>
    public IReadOnlyList<double> Clicks { get; init; } = [];

    /// <summary>Those of them no hit lands on: they keep the sound the map has there.</summary>
    public IReadOnlyList<double> SilentClicks { get; init; } = [];

    /// <summary>Those of them with nothing but synths, which osu!'s ranking criteria do not count as a click's sound (in osu! and osu!catch).</summary>
    public IReadOnlyList<double> SynthClicks { get; init; } = [];

    /// <summary>Written only when it can be read, its timing survives, and something changes.</summary>
    public bool WillWrite => Error is null && TimingSafe && ChangedLines.Count > 0;
}

/// <summary>One file the write step creates, replaces or removes in the mapset folder.</summary>
/// <param name="Name">File name in the mapset folder.</param>
/// <param name="Action">"new", "replace" or "remove".</param>
/// <param name="Kind">"difficulty", "sample", "tick sample", "silent slide", "preview" or "old sample" (one of an earlier export that nothing plays any more).</param>
/// <param name="Source">The staged file that is copied in (null for a removal).</param>
public sealed record PlannedFile(string Name, string Action, string Kind, string? Source);

/// <summary>A warning shown before writing.</summary>
/// <param name="Code">Names the feature it comes from (H1 to H7, F1, F2).</param>
/// <param name="Note">It costs the user nothing: no sound is lost, late or changed, and nothing stays unwritten.</param>
public sealed record ApplyWarning(string Code, string Text, bool Note = false);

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
    int TickSamples)
{
    /// <summary>What the mapset takes of osu!'s limit once this is written (null: some file of it could not be read).</summary>
    public MapsetSize? Size { get; init; }

    /// <summary>The hitsound files it writes, with the tracks that are in each.</summary>
    public IReadOnlyList<ExportedSound> Sounds { get; init; } = [];

    /// <summary>The difficulties and storyboards of the mapset as they were read for this (<see cref="MapsetApply.MapsOf"/>).</summary>
    internal IReadOnlyDictionary<string, (long Bytes, DateTime Time)>? Maps { get; init; }
}

/// <summary>A finished write, and where its backup is.</summary>
public sealed record WriteResult(string BackupFolder, int Created, int Replaced, int Removed);

/// <summary>
/// A backup of one write: restoring it puts the mapset back as it was before. The three lists after its first ones are what
/// <see cref="ExportLedger"/> reads (null: written before they were kept).
/// </summary>
/// <param name="Known">What the app last wrote under each name still in the mapset after this write, as hashes.</param>
/// <param name="Made">The files in the mapset after this write that the app made there.</param>
/// <param name="Ours">The backed up files whose content the app itself had written.</param>
/// <param name="Schema">Whether the mapset's sounds had numbers before, which are in the backup then (null: written before they were kept).</param>
public sealed record BackupManifest(
    string MapsetFolder,
    DateTime Time,
    List<string> Created,
    List<string> Replaced,
    List<string> Removed,
    bool Complete,
    bool Restored,
    Dictionary<string, string>? Known = null,
    List<string>? Made = null,
    List<string>? Ours = null,
    bool? Schema = null);

/// <summary>
/// Applies AHS's hitsounds to a mapset in two steps. <see cref="Plan"/> runs everything on
/// copies in the project's staging folder: the packed export, the Copier on each ticked
/// difficulty, the preview difficulty, and the checks. <see cref="Write"/> then backs up every
/// file it is about to replace or remove and copies the staged files in. <see cref="Restore"/>
/// undoes a write from its backup.
/// </summary>
public static class MapsetApply
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <param name="layers">What sounds when.</param>
    /// <param name="options">The mapset, its difficulties and how to export.</param>
    /// <param name="progress">Told of the stages it comes to, and of each hitsound file.</param>
    /// <param name="cancel">Stops between two files, and the staged ones go; the mapset is not touched either way.</param>
    public static ApplyPlan Plan(IReadOnlyList<OsuLayer> layers, ApplyOptions options, ExportProgress? progress = null, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(options);
        cancel.ThrowIfCancellationRequested();
        try { return Stage(layers, options, progress, cancel); }
        catch (OperationCanceledException)
        {
            string half = Path.Combine(options.WorkFolder, "staging");
            try { if (Directory.Exists(half)) AtomicFile.DeleteFolder(half); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* the next dry run clears it */ }
            throw;
        }
    }

    private static ApplyPlan Stage(IReadOnlyList<OsuLayer> layers, ApplyOptions options, ExportProgress? progress, CancellationToken cancel)
    {
        if (!Directory.Exists(options.MapsetFolder))
            throw new DirectoryNotFoundException($"Mapset folder not found: {options.MapsetFolder}");
        if (options.Difficulties.Count == 0 && !options.PreviewDifficulty)
            throw new ArgumentException("Tick at least one difficulty.", nameof(options));
        if (options.HitsOnNoObject && options.Mode != CopyMode.Smart)
            throw new ArgumentException("Slider ticks work only in smart mode.", nameof(options));

        var read = MapsOf(options.MapsetFolder);
        string staging = Path.Combine(options.WorkFolder, "staging");
        if (Directory.Exists(staging)) AtomicFile.DeleteFolder(staging);
        string hitsoundFolder = Path.Combine(staging, "hitsounds");
        string difficultyFolder = Path.Combine(staging, "difficulties");
        string tickFolder = Path.Combine(staging, "ticks");
        string previewFolder = Path.Combine(staging, "preview");
        string slideFolder = Path.Combine(staging, "slides");
        foreach (string folder in new[] { hitsoundFolder, difficultyFolder, tickFolder, previewFolder, slideFolder })
            Directory.CreateDirectory(folder);

        // The saved schema keeps index numbers stable; the staged copy is saved back only on write.
        string stagedSchema = Path.Combine(staging, SchemaName);
        if (SchemaFor(options.WorkFolder, options.MapsetFolder) is { } savedSchema) AtomicFile.Copy(savedSchema, stagedSchema);

        string baseName = options.BaseDifficulty ?? options.Difficulties.FirstOrDefault() ?? BaseOf(options.MapsetFolder)
            ?? throw new InvalidOperationException("The mapset has no difficulty to take the timing from.");
        string basePath = Path.Combine(options.MapsetFolder, baseName);
        var export = StandardExport.Run(layers, new StandardExportOptions
        {
            BaseBeatmapPath = basePath,
            OutputFolder = hitsoundFolder,
            SchemaPath = stagedSchema,
            IndicesInUse = OsuFiles.CustomIndices(options.MapsetFolder),
            LevelStepDb = options.LevelStepDb,
            TrimLatePeaks = options.TrimLatePeaks,
            RenderFolder = Path.Combine(options.WorkFolder, SampleBouncer.Folder),
            StrictHitnormals = options.StrictHitnormals,
            DefaultHitnormal = options.DefaultHitnormal,
            Format = options.Format,
        }, progress, cancel);
        progress?.Begin(ExportStage.Checking);
        var check = ExportCheck.Run(export, layers);

        var firstSamples = OsuFiles.FirstSamples(options.MapsetFolder);
        var sourceSamples = OsuFiles.FirstSamples(hitsoundFolder);
        var tickSchema = new SampleSchema();
        var oldSounds = SliderSounds.Old(ExportLedger.Of(options.WorkFolder, options.MapsetFolder), options.MapsetFolder);
        var copier = new HitsoundCopierEngineOptions
        {
            CopyMode = options.Mode == CopyMode.Smart ? HitsoundCopierCopyMode.OverwriteOnlyDefined : HitsoundCopierCopyMode.OverwriteEverything,
            TemporalLeniency = options.LeniencyMs,
            CopyToSliderTicks = options.HitsOnNoObject,
            StartIndex = SliderSounds.FirstFree(options.MapsetFolder, check.MaxIndex, SliderSounds.Unused(oldSounds, options.MapsetFolder, options.Difficulties)),
            // Every slider end without a hit, on any snap and of any length (Mapping Tools' muting
            // otherwise spares ends on whole beats and short sliders).
            MuteSliderends = options.MuteSliderEnds,
            MutedDivisors = [new RationalBeatDivisor(1), new RationalBeatDivisor(4), new RationalBeatDivisor(3), new RationalBeatDivisor(8),
                             new RationalBeatDivisor(6), new RationalBeatDivisor(16), new RationalBeatDivisor(12)],
            MinLength = 0,
        };

        var difficulties = new List<DifficultyPlan>();
        foreach (string name in options.Difficulties.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancel.ThrowIfCancellationRequested();
            difficulties.Add(PlanDifficulty(name, options, export, copier, firstSamples, hitsoundFolder,
                sourceSamples, tickSchema, difficultyFolder, oldSounds));
        }

        var warnings = new List<string>();
        var (limited, limitedTicks) = (export.Limited.ToList(), new List<LimitedFile>());
        var tickFiles = SampleWriter.WriteSchema(tickSchema, tickFolder, new SampleGeneratingArgsComparer(), warnings, format: options.Format, limited: limitedTicks, cancel: cancel);
        var preview = options.PreviewDifficulty ? PreviewExport.Run(export, previewFolder) : null;

        // The written maps as they will be say which of the sounds are written.
        var (maps, previews) = PlanMaps(options.MapsetFolder, difficulties, difficultyFolder, preview);
        var changed = ChangedMaps([.. maps, .. previews]);
        List<string> writtenMaps = [.. difficulties.Where(d => d.Error is null && d.TimingSafe).Select(d => changed.GetValueOrDefault(d.FileName) ?? Path.Combine(options.MapsetFolder, d.FileName)),
            .. previews.Select(f => f.Source).OfType<string>()];
        var played = SampleUse.Of(writtenMaps);
        var use = SampleUse.Of(SampleUse.Maps(options.MapsetFolder, changed, ".osu", ".osb").Except(writtenMaps, StringComparer.OrdinalIgnoreCase)).And(played);
        export = export with { SampleFiles = OnlyPlayed(played, use, export.SampleFiles, hitsoundFolder, stagedSchema, options, warnings, limited, cancel) };
        tickFiles = Keep(played, tickFiles, tickFolder);
        List<PlannedFile> files = [.. maps, .. PlanSamples(options.MapsetFolder, export.SampleFiles, hitsoundFolder, "sample"), .. PlanSamples(options.MapsetFolder, tickFiles, tickFolder, "tick sample")];
        if (options.MuteSliderSlides) files.AddRange(PlanSlides(options, writtenMaps, changed, files, slideFolder, Gone(options, difficulties, oldSounds), warnings));
        files.AddRange(previews);
        files.AddRange(OldSamples(options, files, difficulties).Select(name => new PlannedFile(name, "remove", "old sample", null)));
        var allWarnings = Warn(options, export, check, difficulties, files, warnings, preview is not null && PreviewNameTaken(options.MapsetFolder, preview));
        cancel.ThrowIfCancellationRequested();
        MapsetSize? size = null;
        try { size = MapsetSize.Of(options.MapsetFolder, files); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* not worth failing for: the window says nothing of it */ }
        return new ApplyPlan(options, staging, export, check, preview, difficulties, files, allWarnings, tickFiles.Count)
        {
            Size = size, Sounds = SoundsIn(files, stagedSchema, tickSchema, layers, Path.Combine(options.WorkFolder, SampleBouncer.Folder), limited, limitedTicks), Maps = read,
        };
    }

    /// <summary>The hitsound files, and whose sounds are in each.</summary>
    private static List<ExportedSound> SoundsIn(IReadOnlyList<PlannedFile> files, string schemaPath, SampleSchema ticks, IReadOnlyList<OsuLayer> layers, string renderFolder,
        IEnumerable<LimitedFile> limited, IEnumerable<LimitedFile> limitedTicks)
    {
        var held = limited.Select(l => (Kind: "sample", l.Key, l.Db)).Concat(limitedTicks.Select(l => (Kind: "tick sample", l.Key, l.Db))).ToLookup(l => (l.Kind, l.Key.ToLowerInvariant()), l => l.Db);
        var headers = new Dictionary<string, SoundHeader?>(StringComparer.OrdinalIgnoreCase);
        SoundHeader? Header(string path) => headers.TryGetValue(path, out var known) ? known : headers[path] = SoundHeader.Of(path);
        double Length(string path) => Header(path)?.Seconds ?? 0;
        var parts = layers.GroupBy(l => l.SamplePath, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g =>
            (List<SoundPart>)[.. g.DistinctBy(l => string.Join('|', l.Tracks), StringComparer.OrdinalIgnoreCase).Select(l => new SoundPart(l.Tracks, Length(l.Uncut ?? l.SamplePath), Length(l.SamplePath)))], StringComparer.OrdinalIgnoreCase);
        var uncut = layers.Where(l => l.Uncut is not null).DistinctBy(l => l.SamplePath, StringComparer.OrdinalIgnoreCase).ToDictionary(l => l.SamplePath, l => l.Uncut!, StringComparer.OrdinalIgnoreCase);
        // One of an earlier export that some difficulty still plays belongs to no track of now: it stays as it is.
        List<SoundPart> Part(string path) => parts.GetValueOrDefault(path) ?? [new([], Length(path), Length(path))];
        var schema = SchemaFile.Read(schemaPath);
        IEnumerable<string> Sources(string key) => (schema.GetValueOrDefault(key) ?? []).Select(s => s.Path).Where(path => path != StandardExport.SkinHitnormal);
        var sounds = new List<ExportedSound>();
        foreach (var file in files.Where(f => f.Source is not null && f.Kind is "sample" or "tick sample"))
        {
            if (SoundHeader.Of(file.Source!) is not { } sound) continue;
            string key = Path.GetFileNameWithoutExtension(file.Name);
            // A tick's file is mixed from the hitsound files.
            List<string> from = file.Kind == "sample" ? [.. Sources(key)] : [.. (ticks.GetValueOrDefault(key) ?? []).SelectMany(s => Sources(Path.GetFileNameWithoutExtension(s.Path)))];
            var known = from.Select(Header).OfType<SoundHeader>().DefaultIfEmpty(sound).ToList();
            string? own = file.Kind == "sample" && schema.GetValueOrDefault(key) is [{ CanCopyPaste: true } only] ? uncut.GetValueOrDefault(only.Path, only.Path) : null;
            sounds.Add(new(sound.Seconds, known.Max(h => h.Rate), known.Max(h => h.Channels), sound.Kind == SoundKind.Ogg, new FileInfo(file.Source!).Length, MapsetSize.Packed(file.Source!, file.Name), [.. from.SelectMany(Part)])
            {
                AsItIs = own is not null && SampleWriter.AsItIs(own, renderFolder) ? MapsetSize.Packed(own, file.Name) : 0,
                LimitedDb = held[(file.Kind, key.ToLowerInvariant())].DefaultIfEmpty().Max(),
            });
        }
        return sounds;
    }

    private static DifficultyPlan PlanDifficulty(string name, ApplyOptions options, StandardExportResult export,
        HitsoundCopierEngineOptions copier, Dictionary<string, string> firstSamples, string hitsoundFolder,
        Dictionary<string, string> sourceSamples, SampleSchema tickSchema, string difficultyFolder, IReadOnlySet<string> oldSounds)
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
        SliderSounds.TakeOut(target, oldSounds);
        var (source, sourceError, _) = OsuFiles.Decode(File.ReadAllText(export.BeatmapPath));   // a fresh copy: the Copier marks it
        if (source is null) throw new InvalidDataException($"The hitsounds can't be read back: {sourceError}");

        // Asked once for each hit that finds a slider tick instead of an object.
        int onTicks = 0;
        HitsoundSampleAssignment? Assign(HitsoundSampleAssignmentRequest request)
        {
            var sources = new List<SampleGeneratingArgs>();
            foreach (string filename in request.SourceFilenames)
            {
                // A tick is not clicked: it plays the project's hit, not the hitnormal added under it.
                if (export.Defaults.Contains(Path.GetFileNameWithoutExtension(filename))) continue;
                string file = Path.IsPathRooted(filename) ? filename : Path.Combine(hitsoundFolder, filename);
                string key = Path.Combine(Path.GetDirectoryName(file) ?? hitsoundFolder, Path.GetFileNameWithoutExtension(file));
                if (sourceSamples.TryGetValue(key, out string? canonical) || File.Exists(file))
                    sources.Add(new(canonical ?? file) { Volume = SliderSounds.TickLevel(filename) });
            }
            if (sources.Count == 0) return null;
            onTicks++;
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
            return Failed(name, $"not written, it can't be read back ({rereadError})");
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
        var clicks = ClicksOf(reread);
        return new DifficultyPlan(name, version, null, notes, sourceHits, result.MatchedHitsoundCount,
            Math.Max(0, sourceHits - result.MatchedHitsoundCount), onTicks, changed, cleared, ownChanged, timingSafe, bySection, preview)
        {
            Clicks = clicks, SilentClicks = Without(clicks, source.HitObjects.Select(o => o.Time), options.LeniencyMs),
            SynthClicks = SampleUse.ModeOf(target) is 0 or 2 ? On(clicks, source.HitObjects.Select(o => o.Time), export.OnlySynths, options.LeniencyMs) : [],
        };
    }

    /// <summary>The moments something in a map has to be clicked, in osu! milliseconds (a spinner is not clicked on a beat).</summary>
    internal static List<double> ClicksOf(Beatmap map) => [.. map.HitObjects.Where(o => !o.IsSpinner).Select(o => o.Time).Distinct().Order()];

    /// <summary>The clicks of a difficulty as it is in the mapset now. Null: it is not there any more, or cannot be read.</summary>
    public static IReadOnlyList<double>? ClicksOf(string mapset, string difficulty)
    {
        try { return OsuFiles.Decode(File.ReadAllText(Path.Combine(mapset, difficulty))).Beatmap is { } map ? ClicksOf(map) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The clicks that none of the project's moments lands on (all in osu! milliseconds).</summary>
    public static List<double> Without(IEnumerable<double> clicks, IEnumerable<double> moments, double leniencyMs)
    {
        double[] sorted = [.. moments.Order()];
        return [.. clicks.Where(t => Array.BinarySearch(sorted, t - leniencyMs) is var at && (at >= 0 ? at : ~at) is var next && (next == sorted.Length || sorted[next] > t + leniencyMs))];
    }

    /// <summary>The clicks whose moment, the nearest one within reach, is one of some.</summary>
    internal static List<double> On(IEnumerable<double> clicks, IEnumerable<double> moments, IReadOnlyCollection<double> some, double leniencyMs)
    {
        if (some.Count == 0) return [];
        var all = moments.Order().ToList();
        return [.. clicks.Where(click =>
        {
            int at = all.BinarySearch(click);
            if (at < 0) at = ~at;
            var near = new[] { at - 1, at }.Where(i => i >= 0 && i < all.Count).Select(i => all[i]).Where(t => Math.Abs(t - click) <= leniencyMs).ToList();
            if (near.Count == 0) return false;
            double hit = near.MinBy(t => Math.Abs(t - click));
            return some.Any(t => Math.Abs(t - hit) < 1);        // an object's time is a whole millisecond, a moment's is not
        })];
    }

    // ---- What an export goes by: the numbers from before, and a difficulty for the timing ------------------------

    /// <summary>The file with the numbers the sounds of an export have.</summary>
    internal const string SchemaName = "sample-schema.json";

    // Whose numbers count. Every mapset has numbers of its own, or none:
    //   - before its first export it has none, and the export starts afresh, from the first number;
    //   - after an export that went through it has those of that export, and the next one goes on from them;
    //   - after a restore it has what it had before the write that was undone, also none. (Backups of 0.2.3 and earlier do not say
    //     what that was: it keeps those it has.)
    //   - after a write that was cut off it has what it had before, or those of that write if it came as far as writing them. After one
    //     that failed and was taken back it has what it had before.
    // Nothing that is done to one mapset changes which numbers another one has.
    //
    // Where they are. The file in the osu folder has those of one mapset, the last one written, for that is where every version looks.
    // Every other one has its own aside (PerMapset); an empty list there says that it has none.
    //   - Before a write has a list, each mapset but the one the file in the osu folder stays with has its own aside. So when a write to
    //     another mapset was cut off, and nobody knows whose the file in the osu folder is, those aside are right.
    //   - Those the written mapset had aside go only when its list says that the write is done.
    //   - Up to 0.2.2 the file in the osu folder was the only one, for all mapsets together. One written by such a version, with none
    //     aside, still goes by it.
    //   - A copy of a project has no backups, so every mapset has its own aside there (CopyNumbers). In one made up to 0.2.3 nobody knows
    //     whose the file in the osu folder is: a mapset's that has a sound for every entry in it.

    /// <summary>The file with the numbers the sounds of this mapset have (null: it has none).</summary>
    internal static string? SchemaFor(string workFolder, string mapset)
    {
        string shared = Path.Combine(workFolder, SchemaName), own = PerMapset.PathOf(workFolder, mapset, SchemaName);
        bool isShared = HasShared(workFolder, mapset);
        if (!isShared && new FileInfo(own) is { Exists: true } aside) return aside.Length <= None.Length ? null : own;
        return File.Exists(shared) && (isShared || Backups(workFolder).Any(b => b.Manifest.Complete && ExportLedger.SameFolder(b.Manifest.MapsetFolder, mapset, workFolder))) ? shared : null;
    }

    /// <summary>What a mapset without numbers has aside.</summary>
    private const string None = "{}";

    /// <summary>The file in the osu folder is this mapset's, not the one it has aside.</summary>
    private static bool HasShared(string workFolder, string mapset)
    {
        bool Mine(BackupManifest m) => ExportLedger.SameFolder(m.MapsetFolder, mapset, workFolder);
        bool aside = File.Exists(PerMapset.PathOf(workFolder, mapset, SchemaName));
        var lists = Backups(workFolder).Select(b => b.Manifest).ToList();
        int last = lists.FindIndex(m => m.Complete);
        // No write went through yet: the one that was cut off may have come as far as the numbers.
        if (last < 0) return !aside && (lists.Count == 0 ? HasItsSounds(Path.Combine(workFolder, SchemaName), mapset) : Mine(lists[0]));
        return Mine(lists[last]) && !(aside && lists.Take(last).Any(m => !Mine(m)));
    }

    /// <summary>The mapset has a sound under every name the file has numbers for (or there is no such file).</summary>
    private static bool HasItsSounds(string schema, string mapset) =>
        !File.Exists(schema) || SchemaFile.Read(schema).Where(entry => !SchemaFile.IsSkin(entry.Value))
            .All(entry => OsuFiles.SampleFormats.Any(extension => File.Exists(Path.Combine(mapset, entry.Key + extension))));

    /// <summary>
    /// The numbers in a copy of a project, which gets none of its backups: each mapset the project was exported to has its own aside, and
    /// any other one starts afresh.
    /// </summary>
    /// <param name="workFolder">The project's osu folder.</param>
    /// <param name="copy">The copy's, with the project's files in it.</param>
    /// <param name="moved">Where a file of the project is in the copy.</param>
    public static void CopyNumbers(string workFolder, string copy, Func<string, string> moved)
    {
        void PutIn(string from, string to)
        {
            var schema = new SampleSchema();
            try
            {
                foreach (var (key, sources) in SchemaFile.Read(from))
                    schema[key] = [.. sources.Select(s => s.Path == StandardExport.SkinHitnormal ? s : new SampleGeneratingArgs(moved(s.Path)) { Volume = s.Volume })];
            }
            // A damaged one is no reason to have no copy: it is as damaged there.
            catch (Exception e) when (e is JsonException or InvalidDataException) { if (from != to) { Directory.CreateDirectory(Path.GetDirectoryName(to)!); AtomicFile.Copy(from, to, overwrite: true); } return; }
            SchemaFile.Write(to, schema);
        }
        string shared = Path.Combine(copy, SchemaName);
        // What came along with the files. A project that is a copy itself has numbers aside of mapsets that only the first one wrote to.
        foreach (string file in Directory.Exists(copy) ? Directory.GetFiles(copy, SchemaName, SearchOption.AllDirectories) : [])
            if (new FileInfo(file).Length > None.Length) PutIn(file, file);
        var mapsets = Backups(workFolder).Select(b => b.Manifest.MapsetFolder).DistinctBy(m => PerMapset.FolderOf(m, workFolder), StringComparer.OrdinalIgnoreCase).ToList();
        foreach (string mapset in mapsets)
            if (SchemaFor(workFolder, mapset) is { } file) PutIn(file, PerMapset.PathOf(copy, mapset, SchemaName)); else PutNoneAside(copy, mapset);
        // With no backups it is a copy that was not exported yet, and keeps the file as it is there.
        if (mapsets.Count > 0) File.Delete(shared);
    }

    /// <summary>The file in the osu folder is about to become this mapset's: every other one gets what it has now aside, if it is not there yet.</summary>
    private static void PutOthersAside(string workFolder, string mapset)
    {
        string shared = Path.Combine(workFolder, SchemaName);
        foreach (string one in Backups(workFolder).Select(b => b.Manifest.MapsetFolder).Prepend(mapset).DistinctBy(m => PerMapset.FolderOf(m, workFolder), StringComparer.OrdinalIgnoreCase))
        {
            bool isShared = HasShared(workFolder, one);
            // The one that is written may keep the file. When it is not its own, that it has none is said too.
            if (isShared ? ExportLedger.SameFolder(one, mapset, workFolder) : File.Exists(PerMapset.PathOf(workFolder, one, SchemaName))) continue;
            if (SchemaFor(workFolder, one) == shared) PerMapset.PutAside(workFolder, one, SchemaName); else PutNoneAside(workFolder, one);
        }
    }

    private static void PutNoneAside(string workFolder, string mapset)
    {
        string aside = PerMapset.PathOf(workFolder, mapset, SchemaName);
        Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
        AtomicFile.WriteAllText(aside, None);
    }

    private static (string Mapset, DateTime Time, string? Base)? _base;

    /// <summary>
    /// The difficulty an export with only the preview goes by: the one with the most objects that is no preview of the app's, by
    /// its file name (null: the mapset has none that can be read). Looked for again when a file of the mapset came or went.
    /// </summary>
    public static string? BaseOf(string mapset)
    {
        if (!Directory.Exists(mapset)) return null;
        var time = Directory.GetLastWriteTimeUtc(mapset);
        if (_base is { } known && known.Time == time && known.Mapset == mapset && (known.Base is null || File.Exists(Path.Combine(mapset, known.Base)))) return known.Base;
        string? found = OsuFiles.ListDifficulties(mapset).Where(d => d.Error is null)
            .OrderBy(d => PreviewExport.IsOurs(Path.Combine(mapset, d.FileName))).ThenByDescending(d => d.Objects).FirstOrDefault()?.FileName;
        _base = (mapset, time, found);
        return found;
    }

    /// <summary>The difficulties and storyboards of a mapset, with what tells whether they changed.</summary>
    private static Dictionary<string, (long Bytes, DateTime Time)> MapsOf(string mapset) =>
        new DirectoryInfo(mapset).EnumerateFiles().Where(f => f.Extension.ToLowerInvariant() is ".osu" or ".osb").ToDictionary(f => f.Name, f => (f.Length, f.LastWriteTimeUtc), StringComparer.OrdinalIgnoreCase);

    /// <summary>The mapset's difficulties and storyboards in one text: another one once any of them was changed, added or removed.</summary>
    public static string MapsText(string mapset) => Directory.Exists(mapset) ? TextOf(MapsOf(mapset)) : "";
    private static string TextOf(IEnumerable<KeyValuePair<string, (long Bytes, DateTime Time)>> maps) =>
        string.Join('\n', maps.OrderBy(m => m.Key, StringComparer.OrdinalIgnoreCase).Select(m => FormattableString.Invariant($"{m.Key} {m.Value.Bytes} {m.Value.Time.Ticks}")));

    /// <summary>Whether the mapset's maps are others since a dry run read them: writing it would undo that.</summary>
    public static bool MapsChanged(ApplyPlan plan) => plan.Maps is { } then && MapsText(plan.Options.MapsetFolder) is { Length: > 0 } now && now != TextOf(then);

    private static DifficultyPlan Failed(string name, string error) =>
        new(name, name, error, [], 0, 0, 0, 0, 0, 0, 0, false, new Dictionary<string, int[]>(), []);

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

    /// <summary>
    /// The staged sounds the written difficulties play; the others leave the staging folder. A sound of the saved plan that an
    /// object plays which keeps an earlier export's hitsound is written too. What only another difficulty of the mapset plays is
    /// there already, and stays as it is. The plan keeps what any of them plays: a sound left in it would take a slot in every later export.
    /// </summary>
    /// <param name="played">What the written difficulties play.</param>
    /// <param name="use">What every difficulty and storyboard of the mapset plays, once they are written.</param>
    private static IReadOnlyList<string> OnlyPlayed(SampleUse played, SampleUse use, IReadOnlyList<string> written, string folder, string schemaPath, ApplyOptions options, List<string> warnings, List<LimitedFile> limited, CancellationToken cancel)
    {
        var schema = SchemaFile.Read(schemaPath);
        var there = written.Select(n => Path.GetFileNameWithoutExtension(n)!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var more = SampleWriter.WriteSchema(schema.Where(entry => !there.Contains(entry.Key) && played.Uses(entry.Key)), folder, new SampleGeneratingArgsComparer(), warnings,
            null, options.TrimLatePeaks, options.Format, Path.Combine(options.WorkFolder, SampleBouncer.Folder), limited: limited, cancel: cancel);
        // What the hitsound difficulty plays stays in the plan, also a hit that lands on no object now: it finds its number again.
        var kept = new SampleSchema();
        foreach (var (key, sources) in schema.Where(entry => there.Contains(entry.Key) || SchemaFile.IsSkin(entry.Value) || use.Uses(entry.Key))) kept[key] = sources;
        SchemaFile.Write(schemaPath, kept);
        return [.. Keep(played, written, folder).Concat(more).Order(StringComparer.OrdinalIgnoreCase)];
    }

    private static IReadOnlyList<string> Keep(SampleUse use, IReadOnlyList<string> staged, string folder)
    {
        foreach (string name in staged.Where(n => !use.Uses(n))) File.Delete(Path.Combine(folder, name));
        return [.. staged.Where(use.Uses)];
    }

    /// <summary>The difficulties and storyboards a write changes, with their new text's file (null: removed).</summary>
    private static Dictionary<string, string?> ChangedMaps(IEnumerable<PlannedFile> files) =>
        files.Where(f => Path.GetExtension(f.Name).Equals(".osu", StringComparison.OrdinalIgnoreCase)).ToDictionary(f => f.Name, f => f.Source, StringComparer.OrdinalIgnoreCase);

    private static List<PlannedFile> PlanSamples(string mapset, IReadOnlyList<string> names, string folder, string kind)
    {
        var files = new List<PlannedFile>();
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
        return files;
    }

    /// <summary>The slider sounds of earlier exports that go with this one: only the difficulties it writes played them.</summary>
    private static HashSet<string> Gone(ApplyOptions options, IReadOnlyList<DifficultyPlan> difficulties, IReadOnlySet<string> oldSounds) =>
        SliderSounds.Unused(oldSounds, options.MapsetFolder, difficulties.Where(d => d.Error is null && d.TimingSafe).Select(d => d.FileName));

    /// <summary>
    /// The empty slides of the written difficulties' sets and numbers that a slider of the mapset plays (their hitsounds may have been
    /// copied on into another difficulty) and that are not in it yet. A slide sound of the mapset's own stays (said in a warning),
    /// and one of an earlier export that another difficulty plays.
    /// </summary>
    private static List<PlannedFile> PlanSlides(ApplyOptions options, IReadOnlyList<string> writtenMaps, IReadOnlyDictionary<string, string?> changed, IReadOnlyList<PlannedFile> files, string folder, IReadOnlySet<string> gone, List<string> warnings)
    {
        var planned = files.Where(f => f.Action != "remove").Select(f => Path.GetFileNameWithoutExtension(f.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var played = SilentSlides.PlayedIn(SampleUse.Maps(options.MapsetFolder, changed, ".osu"));
        var made = ExportLedger.Of(options.WorkFolder, options.MapsetFolder).Made;
        var slides = new List<PlannedFile>();
        var own = new List<string>();
        foreach (string name in writtenMaps.SelectMany(SilentSlides.NamesFor).Distinct(StringComparer.OrdinalIgnoreCase).Where(n => played.Contains(n) && !planned.Contains(n)).Order(StringComparer.OrdinalIgnoreCase))
        {
            if (OsuFiles.SampleFormats.Select(e => Path.Combine(options.MapsetFolder, name + e)).FirstOrDefault(File.Exists) is { } there && !gone.Contains(Path.GetFileName(there)))
            {
                if (!SilentSlides.Is(there) && !made.Contains(Path.GetFileName(there))) own.Add(Path.GetFileName(there));
                continue;
            }
            string file = name + ".wav";
            SilentSlides.Write(Path.Combine(folder, file));
            slides.Add(new PlannedFile(file, File.Exists(Path.Combine(options.MapsetFolder, file)) ? "replace" : "new", "silent slide", Path.Combine(folder, file)));
        }
        if (own.Count > 0) warnings.Add($"The mapset keeps its own slide sounds: {string.Join(", ", own)}");
        return slides;
    }

    /// <summary>The difficulties a write replaces, and what it does about previews.</summary>
    private static (List<PlannedFile> Difficulties, List<PlannedFile> Previews) PlanMaps(string mapset, IReadOnlyList<DifficultyPlan> difficulties, string difficultyFolder, PreviewExportResult? preview)
    {
        List<PlannedFile> maps = [.. difficulties.Where(d => d.WillWrite).Select(d => new PlannedFile(d.FileName, "replace", "difficulty", Path.Combine(difficultyFolder, d.FileName)))];
        var files = new List<PlannedFile>();
        string? previewName = preview is null ? null : Path.GetFileName(preview.BeatmapPath);
        // A difficulty of the user's own that happens to have the preview's name is never written over (see Warn).
        if (preview is not null && !PreviewNameTaken(mapset, preview))
            files.Add(new PlannedFile(previewName!, File.Exists(Path.Combine(mapset, previewName!)) ? "replace" : "new", "preview", preview.BeatmapPath));
        // What earlier exports' previews left in the mapset: their hsa- sample files always (the preview
        // plays the export's own files now), and any preview difficulty but the one being written (so one
        // under the old name goes when the new one comes). One ticked as a difficulty of its own stays.
        foreach (string path in Directory.EnumerateFiles(mapset))
        {
            string name = Path.GetFileName(path);
            bool previewMap = !string.Equals(name, previewName, StringComparison.OrdinalIgnoreCase)
                              && !difficulties.Any(d => string.Equals(d.FileName, name, StringComparison.OrdinalIgnoreCase)) && PreviewExport.IsOurs(path);
            bool previewSample = name.StartsWith(PreviewExport.SamplePrefix, StringComparison.OrdinalIgnoreCase)
                                 && OsuFiles.SampleFormats.Contains(Path.GetExtension(name).ToLowerInvariant());
            if (previewMap || previewSample) files.Add(new PlannedFile(name, "remove", "preview", null));
        }
        return (maps, files);
    }

    /// <summary>
    /// Samples of earlier exports that nothing plays once <paramref name="files"/> are written: the app made them, they still
    /// have what it wrote, and no difficulty or storyboard of the mapset plays them. An empty slide goes when the option is off,
    /// or no slider plays it any more; a sound for sliders when no other difficulty plays it, as the
    /// written ones get theirs anew. When a file cannot be read, none.
    /// </summary>
    private static List<string> OldSamples(ApplyOptions options, IReadOnlyList<PlannedFile> files, IReadOnlyList<DifficultyPlan> difficulties)
    {
        string mapset = options.MapsetFolder, workFolder = options.WorkFolder;
        try
        {
            var ledger = ExportLedger.Of(workFolder, mapset);
            var planned = files.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var candidates = ledger.Made.Where(n => !planned.Contains(n) && OsuFiles.SampleFormats.Contains(Path.GetExtension(n).ToLowerInvariant()) && File.Exists(Path.Combine(mapset, n))).ToList();
            if (candidates.Count == 0) return [];
            var changed = ChangedMaps(files);
            var use = SampleUse.Of(mapset, changed);
            var slides = options.MuteSliderSlides ? SilentSlides.PlayedIn(SampleUse.Maps(mapset, changed, ".osu")) : [];
            bool Stays(string name) => SilentSlides.Is(Path.Combine(mapset, name)) ? slides.Contains(Path.GetFileNameWithoutExtension(name)) : use.Uses(name);
            var gone = Gone(options, difficulties, SliderSounds.Old(ledger, mapset));
            return [.. candidates.Where(n => gone.Contains(n) || !Stays(n) && ledger.IsOurs(mapset, n)).Order(StringComparer.OrdinalIgnoreCase)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>The mapset already has a difficulty under the preview's file name that is not one of ours.</summary>
    private static bool PreviewNameTaken(string mapset, PreviewExportResult preview)
    {
        string there = Path.Combine(mapset, Path.GetFileName(preview.BeatmapPath));
        return File.Exists(there) && !PreviewExport.IsOurs(there);
    }

    private static List<ApplyWarning> Warn(ApplyOptions options, StandardExportResult export,
        ExportCheckResult check, IReadOnlyList<DifficultyPlan> difficulties, IReadOnlyList<PlannedFile> files,
        List<string> slideNotes, bool previewTaken)
    {
        var warnings = new List<ApplyWarning>();

        foreach (string w in export.Warnings) warnings.Add(new("H2", w));
        foreach (string w in slideNotes) warnings.Add(new("H7", w, Note: true));
        // The written files, read back as osu! will.
        warnings.AddRange(files.Where(f => f.Source is not null && f.Action != "remove"
                     && (f.Kind is "sample" or "tick sample" || f.Kind == "preview" && f.Name.StartsWith(PreviewExport.SamplePrefix, StringComparison.OrdinalIgnoreCase)))
            .AsParallel().AsOrdered().WithDegreeOfParallelism(Math.Min(SampleWriter.Workers, 512))
            .SelectMany(file => SampleChecks.Check(file.Source!).Select(problem => new ApplyWarning("H2", $"{file.Name}: {problem}"))));

        if (previewTaken)
            warnings.Add(new("F3", $"Preview not written: the mapset has its own {PreviewExport.DefaultDifficultyName}. Rename that one"));

        if (export.Quiet > 0)
            warnings.Add(new("H3", $"{export.Quiet} {(export.Quiet == 1 ? "hit is" : "hits are")} under {OsuVolume.Floor * 100:0} %, osu!'s quietest volume, and may break the ranking criteria", Note: true));

        foreach (var d in difficulties)
        {
            if (d.Error is not null) { warnings.Add(new("F1", $"{d.FileName}: {d.Error}")); continue; }
            foreach (string note in d.Notes) warnings.Add(new("F1", $"{d.Version}: {note}", Note: true));
            if (!d.TimingSafe)
                warnings.Add(new("F2", $"{d.Version}: not written, its red lines or slider velocity would change"));
            if (d.ObjectsWithOwnHitsoundsChanged > 0)
                warnings.Add(new("H4", $"{d.Version}: {d.ObjectsWithOwnHitsoundsChanged} object{(d.ObjectsWithOwnHitsoundsChanged == 1 ? "" : "s")} with hitsounds change{(d.ObjectsWithOwnHitsoundsChanged == 1 ? "s" : "")}" +
                                       (d.ObjectsCleared == 0 ? "" : $", {d.ObjectsCleared} {(d.ObjectsCleared == 1 ? "loses all of its own" : "lose all of theirs")}"), Note: d.ObjectsCleared == 0));
            if (d.Dropped > 0)
                warnings.Add(new("E7", $"{d.Version}: {d.Dropped} of {d.SourceHits} hits dropped (no object{(options.HitsOnNoObject ? " or slider tick" : "")} there)"));
        }

        foreach (var d in difficulties.Where(d => d.SynthClicks.Count > 0))
            warnings.Add(new("H6", $"{d.Version}: {d.SynthClicks.Count} of {d.Clicks.Count} clicks {(d.SynthClicks.Count == 1 ? "has" : "have")} only a synth, which the ranking criteria don't count. "
                + $"{(options.DefaultHitnormal is null ? "Pick a default hitnormal and tick" : "Tick")} \"{DefaultHitnormal.UnderSynthsTick}\"", Note: true));

        if (check.MaxIndex >= 90)
            warnings.Add(new("H5", $"Custom indices reach {check.MaxIndex}. Stay under 100: Mapping Tools keeps the rest for slider sounds", Note: true));
        return warnings;
    }

    /// <summary>
    /// Writes a plan into its mapset. Every file that is replaced or removed is copied into a new
    /// backup folder first, and the manifest is saved before anything in the mapset changes. When it fails, everything is put
    /// back as it was and the backup goes; what cannot be put back is said, and that backup stays to restore.
    /// </summary>
    /// <param name="progress">Told of each file it backs up, then of each it writes or removes.</param>
    public static WriteResult Write(ApplyPlan plan, ExportProgress? progress = null)
    {
        string mapset = plan.Options.MapsetFolder, workFolder = plan.Options.WorkFolder;
        if (!Directory.Exists(mapset)) throw new DirectoryNotFoundException(mapset);
        foreach (var file in plan.Files.Where(f => f.Source is not null && !File.Exists(f.Source)))
            throw new FileNotFoundException("A file of the dry run is missing. Run it again.", file.Source);
        if (plan.Files.Count == 0) throw new InvalidOperationException("Nothing to write.");
        if (plan.Files.FirstOrDefault(f => !MapsetName.IsOurs(f.Name)) is { } strange) throw new InvalidDataException($"\"{strange.Name}\" can't be in a mapset. Nothing was written.");
        if (MapsChanged(plan)) throw new InvalidOperationException("The map changed since the dry run. Run it again.");
        // The old samples as they are now: one that was changed or came into use since the dry run stays.
        var ledger = ExportLedger.Of(plan.Options.WorkFolder, mapset);
        var old = OldSamples(plan.Options, [.. plan.Files.Where(f => f.Kind != "old sample")], plan.Difficulties).ToHashSet(StringComparer.OrdinalIgnoreCase);
        plan = plan with { Files = [.. plan.Files.Where(f => f.Kind != "old sample" || old.Contains(f.Name))] };

        string shared = Path.Combine(workFolder, SchemaName), stagedSchema = Path.Combine(plan.StagingFolder, SchemaName);
        string backup = NewBackupFolder(workFolder);
        BackupManifest manifest;
        Dictionary<string, byte[]?> numbers;
        try
        {
            if (File.Exists(stagedSchema)) PutOthersAside(workFolder, mapset);
            numbers = new[] { shared, PerMapset.PathOf(workFolder, mapset, SchemaName) }.ToDictionary(f => f, Content);
            manifest = BackUp(plan, mapset, backup, ledger, progress);
        }
        catch
        {
            // Nothing in the mapset has changed yet, and a backup without its list would only be in the way.
            ExportLedger.Discard(backup);
            throw;
        }

        progress?.Begin(ExportStage.Writing, plan.Files.Count);
        var written = new List<string>();
        try
        {
            DeleteHalves(mapset);
            foreach (var file in plan.Files)
            {
                string target = Path.Combine(mapset, file.Name);
                try
                {
                    if (manifest.Ours!.Contains(file.Name)) UnlockSample(target);
                    if (file.Action == "remove") Delete(target); else Put(file.Source!, target);
                }
                // Windows does not always say which file it was.
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new IOException($"{file.Name} can't be changed. {e.Message}", e); }
                written.Add(file.Name);
                progress?.Step();
            }
            if (File.Exists(stagedSchema)) Put(stagedSchema, shared);
            // Last of all: until then it is a write that did not finish.
            SaveManifest(backup, manifest with { Complete = true });
        }
        catch (Exception e)
        {
            if (!TakeBack(mapset, backup, written, numbers)) throw new IOException($"{e.Message.TrimEnd('.')}. A part of the mapset is changed already. Restore the newest backup to undo it.", e);
            ExportLedger.Discard(backup);
            throw;
        }
        try { if (File.Exists(stagedSchema)) PerMapset.TakenBack(workFolder, mapset, SchemaName); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* those in the osu folder count now */ }
        return new WriteResult(backup, manifest.Created.Count, manifest.Replaced.Count, manifest.Removed.Count);
    }

    /// <summary>Undoes what a write that failed had done so far. False: something could not be put back.</summary>
    /// <param name="written">The mapset files it had come to.</param>
    /// <param name="numbers">The files with the sounds' numbers, and what was in them (null: there was none).</param>
    private static bool TakeBack(string mapset, string backup, IEnumerable<string> written, Dictionary<string, byte[]?> numbers)
    {
        bool all = true;
        void Try(Action undo)
        {
            try { undo(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { all = false; }
        }
        // The new files first: on a full disk they make room for the old ones.
        var was = written.Distinct(StringComparer.OrdinalIgnoreCase).ToLookup(name => File.Exists(Path.Combine(backup, "files", name)));
        foreach (string name in was[false]) Try(() => Delete(Path.Combine(mapset, name)));
        foreach (string name in was[true]) Try(() => Put(Path.Combine(backup, "files", name), Path.Combine(mapset, name)));
        foreach (var (file, content) in numbers)
            Try(() =>
            {
                if (Content(file) is var now && (now is null ? content is null : content is not null && now.AsSpan().SequenceEqual(content))) return;
                if (content is null) { Delete(file); return; }
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                AtomicFile.Write(file, temp => File.WriteAllBytes(temp, content));
            });
        return all;
    }

    private static byte[]? Content(string file) => File.Exists(file) ? File.ReadAllBytes(file) : null;

    /// <summary>Copies a file to its place, whole or not at all. One that others hold for a moment (osu!, a virus scanner) is waited for.</summary>
    private static void Put(string source, string target) => AtomicFile.Write(target, temp => AtomicFile.Copy(source, temp));

    /// <summary>
    /// A sample the app itself put into the mapset: up to 0.2.3 a copy of a read-only file was read-only too, and could be neither
    /// replaced nor removed again. Any other file that is marked so stays as it is.
    /// </summary>
    private static void UnlockSample(string file)
    {
        if (OsuFiles.SampleFormats.Contains(Path.GetExtension(file).ToLowerInvariant())) AtomicFile.Unlock(file);
    }

    /// <summary>Deletes a file, if it is there; one that is held for a moment is waited for as in <see cref="Put"/>.</summary>
    private static void Delete(string file)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try { File.Delete(file); return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && clock.Elapsed < TimeSpan.FromSeconds(5) && new FileInfo(file) is { Exists: true, IsReadOnly: false })
            {
                Thread.Sleep(10);
            }
        }
    }

    /// <summary>Copies the app was making in the mapset (<see cref="Put"/>) when it was ended or the computer went off.</summary>
    private static void DeleteHalves(string mapset)
    {
        foreach (string file in Directory.GetFiles(mapset, "*.tmp"))
        {
            if (!MapsetName.IsOurs(AtomicFile.NameOfTemp(file))) continue;
            try { AtomicFile.Unlock(file); File.Delete(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* the next write */ }
        }
    }

    /// <summary>Copies what a write is about to change into the backup's folder and saves the backup's list there.</summary>
    private static BackupManifest BackUp(ApplyPlan plan, string mapset, string backup, ExportLedger ledger, ExportProgress? progress)
    {
        string saved = Path.Combine(backup, "files");
        string? numbers = SchemaFor(plan.Options.WorkFolder, mapset);
        Directory.CreateDirectory(saved);
        if (numbers is not null) File.Copy(numbers, Path.Combine(backup, SchemaName));
        var manifest = new BackupManifest(mapset, DateTime.Now, [], [], [], Complete: false, Restored: false, Ours: [], Schema: numbers is not null);
        progress?.Begin(ExportStage.BackingUp, plan.Files.Count(f => File.Exists(Path.Combine(mapset, f.Name))), later: plan.Files.Count);
        foreach (var file in plan.Files)
        {
            string target = Path.Combine(mapset, file.Name);
            bool exists = File.Exists(target);
            if (exists)
            {
                File.Copy(target, Path.Combine(saved, file.Name), overwrite: true);
                if (ledger.Known.TryGetValue(file.Name, out string? wrote) && ExportLedger.HashOf(Path.Combine(saved, file.Name)) == wrote) manifest.Ours!.Add(file.Name);
            }
            if (file.Action == "remove") { if (exists) manifest.Removed.Add(file.Name); }
            else if (exists) manifest.Replaced.Add(file.Name);
            else manifest.Created.Add(file.Name);
            if (file.Action == "remove") { ledger.Known.Remove(file.Name); ledger.Made.Remove(file.Name); }
            else
            {
                if (ExportLedger.HashOf(file.Source!) is { } hash) ledger.Known[file.Name] = hash; else ledger.Known.Remove(file.Name);
                if (!exists) ledger.Made.Add(file.Name);
            }
            if (exists) progress?.Step();
        }
        // What went from the mapset by another hand is not the app's any more.
        ledger.Made.RemoveWhere(n => !manifest.Created.Contains(n) && !File.Exists(Path.Combine(mapset, n)));
        manifest = manifest with { Known = ledger.Known, Made = [.. ledger.Made.Order(StringComparer.OrdinalIgnoreCase)] };
        SaveManifest(backup, manifest);
        return manifest;
    }

    /// <summary>
    /// After a write that went through: empties the staging folder and deletes the backups between the mapset's first one and its
    /// last two (see <see cref="ExportLedger.Prune"/>). Never fails: what cannot be deleted stays. Returns how many backups went.
    /// </summary>
    /// <param name="workFolder">The project's osu folder.</param>
    /// <param name="mapset">The mapset that was written.</param>
    /// <param name="inUse">Files the project plays: a backup that holds one stays.</param>
    public static (int Backups, long Bytes) CleanUp(string workFolder, string mapset, IReadOnlyCollection<string> inUse)
    {
        long bytes = 0;
        try
        {
            string staging = Path.Combine(workFolder, "staging");
            if (Directory.Exists(staging))
            {
                bytes = new DirectoryInfo(staging).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
                AtomicFile.DeleteFolder(staging);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { bytes = 0; /* the next dry run clears it */ }
        try { var (count, size) = ExportLedger.Prune(workFolder, mapset, inUse); return (count, bytes + size); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (0, bytes); }
    }

    /// <summary>A folder of its own for each write, also for two in one second.</summary>
    private static string NewBackupFolder(string workFolder)
    {
        string name = Path.Combine(workFolder, "backups", DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        string folder = name;
        for (int n = 2; Directory.Exists(folder); n++) folder = $"{name}-{n}";
        return folder;
    }

    /// <summary>Puts the mapset, and the numbers its sounds have, back as they were before the write that made <paramref name="backupFolder"/>.</summary>
    /// <param name="progress">Told of each file it removes or puts back.</param>
    public static BackupManifest Restore(string backupFolder, ExportProgress? progress = null)
    {
        var manifest = ReadManifest(backupFolder);
        if (manifest.Restored) throw new InvalidOperationException("This backup is already restored.");
        // All of it or nothing: what it needs is looked at before the first file changes.
        if (!PathRule.Allows(manifest.MapsetFolder, backupFolder) || !Directory.Exists(manifest.MapsetFolder)) throw new DirectoryNotFoundException($"The mapset folder is missing: {manifest.MapsetFolder}");
        if (manifest.Replaced.Concat(manifest.Removed).FirstOrDefault(n => !File.Exists(Path.Combine(backupFolder, "files", n))) is { } gone)
            throw new FileNotFoundException($"The backup lacks {gone}. Nothing was restored.");
        progress?.Begin(ExportStage.Restoring, manifest.Created.Count + manifest.Replaced.Count + manifest.Removed.Count);
        DeleteHalves(manifest.MapsetFolder);
        foreach (string name in manifest.Created.Concat(manifest.Replaced))
            if (manifest.Known?.TryGetValue(name, out string? wrote) == true && Path.Combine(manifest.MapsetFolder, name) is var file && new FileInfo(file) is { Exists: true, IsReadOnly: true } && ExportLedger.HashOf(file) == wrote)
                UnlockSample(file);
        foreach (string name in manifest.Created)
        {
            Delete(Path.Combine(manifest.MapsetFolder, name));
            progress?.Step();
        }
        foreach (string name in manifest.Replaced.Concat(manifest.Removed))
        {
            Put(Path.Combine(backupFolder, "files", name), Path.Combine(manifest.MapsetFolder, name));
            progress?.Step();
        }
        RestoreNumbers(backupFolder, manifest);
        var restored = manifest with { Restored = true };
        SaveManifest(backupFolder, restored);
        return restored;
    }

    /// <summary>The mapset has the numbers again that it had before the write, wherever its numbers are now.</summary>
    private static void RestoreNumbers(string backupFolder, BackupManifest manifest)
    {
        if (manifest.Schema is not { } had) return;
        string mapset = manifest.MapsetFolder, workFolder = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(backupFolder)))!, saved = Path.Combine(backupFolder, SchemaName);
        bool isShared = HasShared(workFolder, mapset);
        string file = isShared ? Path.Combine(workFolder, SchemaName) : PerMapset.PathOf(workFolder, mapset, SchemaName);
        if (had)
        {
            if (!File.Exists(saved)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            Put(saved, file);
        }
        else if (!isShared) PutNoneAside(workFolder, mapset);
        else if (File.Exists(file)) Delete(file);
    }

    /// <summary>The backups of a project, newest first (one whose list cannot be read is left out).</summary>
    public static IReadOnlyList<(string Folder, BackupManifest Manifest)> Backups(string workFolder) => Backups(workFolder, out _);

    /// <param name="workFolder">The project's osu folder.</param>
    /// <param name="unreadable">The folders of the backups that have no list, or one that cannot be read. While there is one, nothing old is cleaned up.</param>
    public static IReadOnlyList<(string Folder, BackupManifest Manifest)> Backups(string workFolder, out IReadOnlyList<string> unreadable)
    {
        var all = Lists.In(Path.Combine(workFolder, "backups"));
        unreadable = [.. all.Where(b => b.List is null).Select(b => b.Folder)];
        return [.. all.Where(b => b.List is not null).Select(b => (b.Folder, b.List!)).OrderByDescending(b => b.Item2.Time)];
    }

    private static readonly BackupLists Lists = new(folder => { ListRead?.Invoke(folder); return ReadManifest(folder); });
    /// <summary>A backup's list is about to be read from its file.</summary>
    internal static event Action<string>? ListRead;

    /// <summary>The file a backup's list is in.</summary>
    internal static string ListOf(string folder) => Path.Combine(folder, "manifest.json");

    /// <summary>A backup's list. Files are deleted and copied by the names in it, so one with any other than a mapset's is not taken.</summary>
    private static BackupManifest ReadManifest(string folder)
    {
        BackupManifest? manifest;
        try { manifest = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(ListOf(folder)), Json); }
        catch (JsonException e) { throw new InvalidDataException($"Backup {Path.GetFileName(folder)} is damaged: its list can't be read.", e); }
        if (manifest is not { MapsetFolder.Length: > 0, Created: not null, Replaced: not null, Removed: not null })
            throw new InvalidDataException($"Backup {Path.GetFileName(folder)} is damaged: its list is not whole.");
        if (manifest.Created.Concat(manifest.Replaced).Concat(manifest.Removed).Concat(manifest.Made ?? []).Concat(manifest.Ours ?? []).Concat(manifest.Known?.Keys ?? Enumerable.Empty<string>())
                .FirstOrDefault(n => !MapsetName.IsOurs(n)) is { } name)
            throw new InvalidDataException($"Backup {Path.GetFileName(folder)} is damaged: \"{name}\" is not a mapset file.");
        return manifest;
    }

    private static void SaveManifest(string folder, BackupManifest manifest) =>
        AtomicFile.WriteAllText(ListOf(folder), JsonSerializer.Serialize(manifest, Json));
}
