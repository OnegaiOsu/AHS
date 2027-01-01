using System.Globalization;
using AHS.Core.Audio;
using Mapping_Tools.Core.BeatmapHelper;
using Mapping_Tools.Core.HitsoundStuff;
using Mapping_Tools.Core.Tools.HitsoundStudio;
using Mapping_Tools.Core.Tools.HitsoundStudio.Models;
using MtHitsound = Mapping_Tools.Core.BeatmapHelper.Enums.Hitsound;
using MtSampleSet = Mapping_Tools.Core.BeatmapHelper.Enums.SampleSet;

namespace AHS.Osu;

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

    /// <summary>
    /// The custom indices of the saved plan that still count (null: all): those a difficulty of the mapset asks for. The
    /// others are free again. Without this every export whose sounds changed added its indices to all the earlier ones.
    /// </summary>
    public IReadOnlySet<int>? IndicesInUse { get; init; }

    /// <summary>Effects on every mixed hitsound file (the limiter seam). None by default.</summary>
    public IReadOnlyList<ISampleEffect> SlotEffects { get; init; } = [];

    /// <summary>
    /// How much quieter than the moment's loudest a sound is gets rounded to steps of this many dB before it is baked into
    /// its file, so files repeat: a level is off by half a step at most, a loud sound's as a quiet one's (steps of osu!'s
    /// volume, as before, were 0.7 dB near the top of its curve and over 3 dB at the bottom). 0: every difference is baked as it is.
    /// </summary>
    public double LevelStepDb { get; init; }

    /// <summary>
    /// A moment with no hitnormal hit keeps an index with no hitnormal file, so the player's skin plays
    /// its own there. Off: Hitsound Studio's way, where "no hitnormal" fits any index and such a moment
    /// can play another moment's hitnormal file (on ITO KASHITARO, 659 of 1252 moments did).
    /// </summary>
    public bool StrictHitnormals { get; init; } = true;

    /// <summary>The project's own hitnormal for the moments that have none (null: the player's skin plays its own there).</summary>
    public DefaultHitnormal? DefaultHitnormal { get; init; }

    /// <summary>How the hitsound files are written (WAV or OGG, rate and mono).</summary>
    public SampleFormat Format { get; init; } = SampleFormat.Default;

    /// <summary>Hitsound files whose first peak comes later than 5 ms are trimmed so it comes at 1 ms (the ranking rule).</summary>
    public bool TrimLatePeaks { get; init; } = true;
    /// <summary>Where the app keeps its own rendered sounds, as float WAV: they are written as 16-bit, never copied as they are (null: none).</summary>
    public string? RenderFolder { get; init; }
}

/// <summary>A hitnormal of the project's that plays where none of its tracks has one, in place of the player's skin's.</summary>
/// <param name="Path">Its sound, played as it is: no device of a track, a group or Main works on it, as none does on the skin's.</param>
/// <param name="Level">How loud, against the loudest sound of the moment (amplitude, up to 1).</param>
/// <param name="UnderSynths">Also at the moments where only synths play and one of them has the hitnormal, <see cref="UnderSynthsDb"/> quieter.</param>
public sealed record DefaultHitnormal(string Path, double Level = 1, bool UnderSynths = false)
{
    /// <summary>What it is turned down by under a synth's hitnormal: heard, but not in the way of the note.</summary>
    public const double UnderSynthsDb = -12;
    /// <summary>What the tick box for it says: the warning about such clicks names it.</summary>
    public const string UnderSynthsTick = "Also under synth-only clicks";

    /// <summary>Its level at a moment (amplitude, against the loudest sound there).</summary>
    public double At(bool underSynths) => Math.Clamp(Level, 0.01, 1) * (underSynths ? Math.Pow(10, UnderSynthsDb / 20) : 1);
}

/// <summary>What one export wrote.</summary>
/// <param name="BeatmapPath">The hitsound difficulty.</param>
/// <param name="SampleFiles">Sample file names written to the output folder, sorted.</param>
/// <param name="Moments">Hit objects in the difficulty (one per moment).</param>
/// <param name="CustomIndices">Custom indices the difficulty uses.</param>
/// <param name="IndexChanges">How often the index changes along the map.</param>
/// <param name="Warnings">Things that were skipped or changed, in plain words.</param>
public sealed record StandardExportResult(
    string BeatmapPath,
    IReadOnlyList<string> SampleFiles,
    int Moments,
    int CustomIndices,
    int IndexChanges,
    IReadOnlyList<string> Warnings)
{
    /// <summary>
    /// Moments with no hitnormal hit of their own that still play a hitnormal file: their custom index
    /// was shared with a moment that has one (Mapping Tools lets an empty hitnormal fit any index).
    /// </summary>
    public int BorrowedHitnormals { get; init; }

    /// <summary>The files (without their endings) in which only the default hitnormal is, for a moment without one: a click's sound, not one of the project's hits.</summary>
    public IReadOnlySet<string> Defaults { get; init; } = new HashSet<string>();

    /// <summary>The moments where only synths play, one of them as the hitnormal, and no default hitnormal under them, in osu! milliseconds.</summary>
    public IReadOnlyList<double> OnlySynths { get; init; } = [];

    /// <summary>Moments whose loudest sound is under osu!'s quietest line, so that their files are quieter.</summary>
    public int Quiet { get; init; }

    /// <summary>The files whose sounds were too loud and were held down.</summary>
    public IReadOnlyList<LimitedFile> Limited { get; init; } = [];
}

/// <summary>
/// The packed standard export of Mapping Tools' Hitsound Studio, run on AHS layers: moments
/// grouped, volumes moved onto green lines, custom indices allocated, a hitsound-only difficulty
/// (one circle per moment) and one mixed sample file per used slot. Mirrors
/// HitsoundStudioService.ExportStandardAsync, with AHS's own audio code for the files.
/// </summary>
public static class StandardExport
{
    /// <summary>Runs the export and writes into <see cref="StandardExportOptions.OutputFolder"/>.</summary>
    /// <param name="layers">What sounds when.</param>
    /// <param name="options">Where it goes, and how.</param>
    /// <param name="progress">Told of each sample file.</param>
    /// <param name="cancel">Stops between two files.</param>
    public static StandardExportResult Run(IReadOnlyList<OsuLayer> layers, StandardExportOptions options, ExportProgress? progress = null, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(options);
        if (layers.Count == 0)
            throw new ArgumentException("There are no layers to export.", nameof(layers));
        if (!File.Exists(options.BaseBeatmapPath))
            throw new FileNotFoundException("Base beatmap not found.", options.BaseBeatmapPath);
        var (beatmap, error, _) = OsuFiles.Decode(File.ReadAllText(options.BaseBeatmapPath));
        if (beatmap is null) throw new InvalidDataException($"{Path.GetFileName(options.BaseBeatmapPath)}: {error}");

        var warnings = new List<string>();
        var comparer = new SampleGeneratingArgsComparer();
        var engine = new HitsoundStudioEngine();
        var own = options.DefaultHitnormal is { } wanted && IsValidSource(new SampleGeneratingArgs(wanted.Path)) ? wanted : null;
        if (own is null && options.DefaultHitnormal is { } lost)
            warnings.Add($"Default hitnormal missing, so the skin's plays: {lost.Path}");

        var (packages, onlySynths) = Moments(engine, layers, warnings, checkFiles: true, options.GroupingLeniencyMs, options.StrictHitnormals, new MapSampleSets(beatmap), own);
        engine.BalanceVolumes(packages, roughness: 0, alwaysFullVolume: false);
        KeepSkinPlain(packages);
        RoundLevels(packages, options.LevelStepDb);
        var defaults = own is null ? [] : PutDefault(packages, onlySynths, own);
        // The green lines carry the sounds' own volumes on a 100 % scale (see WriteBeatmap).
        int quiet = BelowTheFloor(packages);
        AboveTheCeiling(packages);
        var sounds = new DecodedSounds();
        RoomForPeaks(packages, sounds, comparer, cancel);

        SampleSchema? previous = options.SchemaPath is { } schemaPath && File.Exists(schemaPath)
            ? SchemaFile.Read(schemaPath, options.IndicesInUse)
            : null;
        var standard = Allocate(engine, packages, previous, options.FirstCustomIndex, comparer);

        Directory.CreateDirectory(options.OutputFolder);
        string beatmapPath = WriteBeatmap(engine, options, beatmap, standard.Events);
        // Only the sounds this difficulty plays: an index of the plan can hold more, for a moment of another difficulty or of
        // an earlier export.
        var played = standard.Events.Select(e => e.CustomIndex).ToHashSet();
        var use = new SampleUse();
        use.Add(File.ReadAllLines(beatmapPath));
        var limited = new List<LimitedFile>();
        var files = SampleWriter.WriteSchema(standard.Schema.Where(entry => use.Uses(entry.Key)), options.OutputFolder, comparer, warnings,
            options.SlotEffects, options.TrimLatePeaks, options.Format, options.RenderFolder, progress, limited, sounds, cancel);
        if (options.SchemaPath is not null)
            SchemaFile.Write(options.SchemaPath, standard.Schema);

        return new StandardExportResult(
            beatmapPath,
            files,
            standard.Events.Count,
            played.Count(index => index > 0),
            CountIndexChanges(standard.Events),
            warnings)
        {
            BorrowedHitnormals = Borrowed(packages, standard, comparer),
            Defaults = FilesOf(packages, standard.Events, defaults),
            OnlySynths = own is { UnderSynths: true } ? [] : [.. onlySynths.Select(p => p.Time)],
            Quiet = quiet,
            Limited = limited,
        };
    }

    /// <summary>
    /// The sounds, by moment. One with no hitnormal of its own gets a stand-in without a file, so osu! plays the skin's: the one of
    /// the set the map is on there. (Left open, Mapping Tools takes the set of the sounds over it: a Normal/Clap snare alone on a
    /// Soft map played the Normal hitnormal.) <see cref="PutDefault"/> puts the project's own default in its place, when there is one.
    /// </summary>
    /// <returns>The moments, and those of them where only synths play and one has the hitnormal.</returns>
    private static (List<SamplePackage> Packages, HashSet<SamplePackage> OnlySynths) Moments(HitsoundStudioEngine engine, IReadOnlyList<OsuLayer> layers, List<string> warnings, bool checkFiles,
        double leniencyMs, bool strict, MapSampleSets? map, DefaultHitnormal? own)
    {
        // Numbered in the order of their tracks, each its own number: a moment's sounds tell by it which layers they are of.
        var numbered = layers.Select((layer, at) => (Layer: layer, At: at)).OrderBy(x => x.Layer.Priority).ToList();
        var number = new int[layers.Count];
        for (int i = 0; i < numbered.Count; i++) number[numbered[i].At] = i;
        var studio = layers.Select((layer, at) => ToStudioLayer(layer with { Priority = number[at] }, warnings, checkFiles)).ToList();

        static SampleGeneratingArgs Skin() => new(SkinHitnormal) { Volume = -0.01 };       // a volume that does not count as the moment's loudest
        var standIn = new Sample(MtSampleSet.None, MtHitsound.Normal, strict || own is not null ? Skin() : new SampleGeneratingArgs(), StandIn, 1);
        var packages = engine.ZipLayers(studio, standIn, leniencyMs).ToList();
        if (map is not null)
            foreach (var package in packages)
                foreach (var sample in package.Samples.Where(s => s.Priority == StandIn))
                    sample.SampleSet = map.At(package.Time);
        // Without a stand-in: every one of these moments has a hitnormal.
        var onlySynths = packages.Where(p => p.Samples.All(s => s.Priority != StandIn && numbered[s.Priority].Layer.Synth)).ToHashSet();
        if (own is { UnderSynths: true })
            foreach (var package in onlySynths) package.Samples.Add(new Sample(MtSampleSet.None, MtHitsound.Normal, Skin(), StandIn, 1));
        return (packages, onlySynths);
    }

    /// <summary>
    /// Puts the project's default hitnormal in the place of the skin's stand-ins, at its level against the moment's loudest sound.
    /// Under osu!'s quietest line it goes down with the moment's sounds; over a 100 % line its file does not get louder with theirs.
    /// </summary>
    /// <returns>The moments that had no hitnormal.</returns>
    private static HashSet<SamplePackage> PutDefault(IEnumerable<SamplePackage> packages, IReadOnlySet<SamplePackage> onlySynths, DefaultHitnormal own)
    {
        var filled = new HashSet<SamplePackage>();
        foreach (var package in packages)
            foreach (var sample in package.Samples.Where(s => s.SampleArgs.Path == SkinHitnormal))
            {
                bool under = onlySynths.Contains(package);
                double level = own.At(under);
                sample.SampleArgs = new SampleGeneratingArgs(own.Path) { Volume = Kept(level) };
                if (!under) filled.Add(package);
            }
        return filled;
    }

    /// <summary>The hitnormal files of these moments, by name without the ending, that no other moment plays.</summary>
    private static HashSet<string> FilesOf(IReadOnlyList<SamplePackage> packages, IReadOnlyList<HitsoundEvent> events, IReadOnlySet<SamplePackage> moments)
    {
        if (moments.Count == 0) return [];
        // One event a moment, in the same order.
        var files = packages.Zip(events, (p, e) => (Theirs: moments.Contains(p), Name: $"{(e.SampleSet switch { MtSampleSet.Normal => "normal", MtSampleSet.Drum => "drum", _ => "soft" })}-hitnormal{(e.CustomIndex == 1 ? "" : e.CustomIndex)}")).ToList();
        return files.Where(f => f.Theirs).Select(f => f.Name).Except(files.Where(f => !f.Theirs).Select(f => f.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The layers that sound at each moment, as <see cref="Run"/> groups them, by the moment's time (whole milliseconds).</summary>
    public static List<(double Time, List<OsuLayer> Layers)> MomentsOf(IReadOnlyList<OsuLayer> layers, double leniencyMs = 15)
    {
        // Their places in the list go along as priorities: a moment's samples tell by them which layers they are of.
        var studio = layers.Select((layer, at) => ToStudioLayer(layer with { Priority = at }, [], checkFile: false));
        return [.. new HitsoundStudioEngine().ZipLayers(studio, new Sample(), leniencyMs, needNormalSample: false)
            .Select(moment => (moment.Time, moment.Samples.Select(s => layers[s.Priority]).ToList()))];
    }

    /// <summary>
    /// Gives every moment a custom index. A saved plan keeps its numbers and what they hold: only a moment that none of them
    /// fits adds to it, in an index with room or in a new one, so the same hits get the same files again. (Mapping Tools'
    /// growth merges every moment into the first index with room, also one that already had its own, and gives a number whose
    /// sounds another one has too to something else.) A moment plays the lowest number that fits it, in the first export too,
    /// so that the next one picks the same.
    /// </summary>
    private static HitsoundStudioStandardResult Allocate(HitsoundStudioEngine engine, List<SamplePackage> packages, SampleSchema? previous, int firstIndex, SampleGeneratingArgsComparer comparer)
    {
        static bool Valid(SampleGeneratingArgs sample) => IsValidSource(sample) || sample.Path == SkinHitnormal;
        if (previous is null || previous.Count == 0)
            previous = engine.BuildStandard(packages, null, allowGrowth: true, firstIndex, Valid, comparer).Schema;
        var indices = previous.GetCustomIndices(comparer).OrderBy(i => i.Index).ToList();
        var numbers = indices.Select(i => i.Index).ToHashSet();
        int next = firstIndex;
        foreach (var package in packages)
        {
            var needs = package.GetCustomIndex(comparer);
            needs.CleanInvalids(Valid);
            if (indices.Any(i => i.Fits(needs))) continue;
            if (indices.FirstOrDefault(i => i.CanMerge(needs)) is { } room) { room.MergeWith(needs); continue; }
            while (!numbers.Add(next)) next++;
            needs.Index = next;
            indices.Add(needs);
        }
        return engine.BuildStandard(packages, new SampleSchema(indices), allowGrowth: false, firstIndex, Valid, comparer);
    }

    internal static HitsoundLayer ToStudioLayer(OsuLayer layer, List<string> warnings, bool checkFile = true)
    {
        if (checkFile && !PackedSound.Exists(layer.SamplePath))
            warnings.Add($"{layer.Name}: sample missing, {layer.TimesMs.Count} {(layer.TimesMs.Count == 1 ? "hit plays" : "hits play")} the skin's sound ({layer.SamplePath})");
        if (layer.Volume is < 0 or > OsuLayer.MaxVolume || double.IsNaN(layer.Volume))
            throw new ArgumentOutOfRangeException(nameof(layer), $"{layer.Name}: volume {layer.Volume} is outside 0 to {OsuLayer.MaxVolume}.");

        // osu! stores object times in whole milliseconds; rounding here also puts the green lines
        // on the same millisecond as their objects instead of a fraction after them.
        var args = new SampleGeneratingArgs(layer.SamplePath) { Volume = layer.Volume };
        return new HitsoundLayer(layer.Name, ToStudio(layer.SampleSet), ToStudio(layer.Hitsound), layer.Priority,
            new LayerImportArgs(), args, [.. layer.TimesMs.Select(t => Math.Round(t, MidpointRounding.AwayFromZero))]);
    }

    /// <summary>
    /// Stands for "the skin's hitnormal" at a moment with no hitnormal hit: a requirement an index must
    /// meet (no hitnormal file), never written as a file. The schemas of earlier exports have it, so the name stays.
    /// </summary>
    internal const string SkinHitnormal = "hsassist:skin-hitnormal";

    /// <summary>The priority of a hitnormal that is none of the project's sounds: after all of them.</summary>
    private const int StandIn = int.MaxValue;

    /// <summary>The skin's stand-in carries no level: after balancing it is the same requirement at every moment.</summary>
    private static void KeepSkinPlain(IEnumerable<SamplePackage> packages)
    {
        foreach (var package in packages)
            foreach (var sample in package.Samples.Where(x => x.SampleArgs.Path == SkinHitnormal))
                sample.SampleArgs.Volume = 1;
    }

    private static bool IsValidSource(SampleGeneratingArgs sample) =>
        !string.IsNullOrWhiteSpace(sample.Path) && PackedSound.Exists(sample.Path);

    /// <summary>Same steps as Hitsound Studio's ApplyExport for the standard mode.</summary>
    private static string WriteBeatmap(HitsoundStudioEngine engine, StandardExportOptions options, Beatmap beatmap,
        IReadOnlyList<HitsoundEvent> events)
    {
        // Hitsound Studio scales each green line by the base map's own line volume there; a map whose
        // lines sit at 38 % would cap every hitsound at 38 %. The lines are the sounds' volumes as heard
        // (100 % = the loudest a lane plays), so the base's volumes count as 100 %.
        foreach (var point in beatmap.BeatmapTiming.TimingPoints) point.Volume = 100;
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
    /// <param name="layers">What sounds when.</param>
    /// <param name="groupingLeniencyMs"><see cref="StandardExportOptions.GroupingLeniencyMs"/></param>
    /// <param name="firstCustomIndex"><see cref="StandardExportOptions.FirstCustomIndex"/></param>
    /// <param name="levelStepDb"><see cref="StandardExportOptions.LevelStepDb"/></param>
    /// <param name="strictHitnormals"><see cref="StandardExportOptions.StrictHitnormals"/></param>
    /// <param name="baseBeatmapPath"><see cref="StandardExportOptions.BaseBeatmapPath"/>, when there is one yet.</param>
    /// <param name="defaultHitnormal"><see cref="StandardExportOptions.DefaultHitnormal"/></param>
    public static (int Moments, int CustomIndices, int SampleFiles) Estimate(IReadOnlyList<OsuLayer> layers,
        double groupingLeniencyMs = 15, int firstCustomIndex = 1, double levelStepDb = 0, bool strictHitnormals = true, string? baseBeatmapPath = null, DefaultHitnormal? defaultHitnormal = null)
    {
        if (layers.Count == 0) return (0, 0, 0);
        var warnings = new List<string>();
        var comparer = new SampleGeneratingArgsComparer(false);
        var engine = new HitsoundStudioEngine();
        var (packages, onlySynths) = Moments(engine, layers, warnings, checkFiles: false, groupingLeniencyMs, strictHitnormals,
                                             baseBeatmapPath is not null && File.Exists(baseBeatmapPath) ? MapSampleSets.Of(baseBeatmapPath) : null, defaultHitnormal);
        engine.BalanceVolumes(packages, 0, false);
        KeepSkinPlain(packages);
        RoundLevels(packages, levelStepDb);
        if (defaultHitnormal is not null) PutDefault(packages, onlySynths, defaultHitnormal);
        BelowTheFloor(packages);
        AboveTheCeiling(packages);
        var standard = engine.BuildStandard(packages, null, true, firstCustomIndex, s => !string.IsNullOrWhiteSpace(s.Path), comparer);      // the skin's stand-in counts as a requirement
        int files = standard.Schema.Count(entry => entry.Value.Any(s => !string.IsNullOrWhiteSpace(s.Path) && s.Path != SkinHitnormal));
        return (standard.Events.Count, standard.Schema.GetCustomIndices(comparer).Count, files);
    }

    private static int Borrowed(List<SamplePackage> packages, HitsoundStudioStandardResult standard, SampleGeneratingArgsComparer comparer)
    {
        var indices = standard.Schema.GetCustomIndices(comparer).ToDictionary(ci => ci.Index);
        // Both are at whole milliseconds.
        var at = new Dictionary<double, SamplePackage>(packages.Count);
        foreach (var package in packages) at.TryAdd(Math.Round(package.Time), package);
        int borrowed = 0;
        foreach (var e in standard.Events)
        {
            if (!at.TryGetValue(Math.Round(e.Time), out var package) || package.Samples.Any(s => s.Hitsound == MtHitsound.Normal && !string.IsNullOrEmpty(s.SampleArgs.Path) && s.SampleArgs.Path != SkinHitnormal)) continue;
            // A set of None follows the green line's set: any of the index's hitnormal files may play.
            string[] sets = e.SampleSet switch { MtSampleSet.Drum => ["drum"], MtSampleSet.Soft => ["soft"], MtSampleSet.Normal => ["normal"], _ => ["normal", "soft", "drum"] };
            if (indices.TryGetValue(e.CustomIndex, out var ci)
                && sets.Any(set => ci.Samples.TryGetValue($"{set}-hitnormal", out var normals) && normals.Any(n => n.Path != SkinHitnormal && !string.IsNullOrEmpty(n.Path))))
                borrowed++;
        }
        return borrowed;
    }

    /// <summary>
    /// A level (amplitude) as the plan of the files keeps it: a whole number of decibels exactly, so that the same one reached in two
    /// ways is the same file.
    /// </summary>
    internal static double Kept(double level)
    {
        if (level <= 0) return 0;
        double db = 20 * Math.Log10(level), whole = Math.Round(db);
        return Math.Round(Math.Abs(db - whole) < 0.03 ? Math.Pow(10, whole / 20) : level, 4);
    }

    /// <summary>
    /// A moment quieter than osu!'s quietest line: its sounds' files are made quieter by whole steps and the green line has the rest
    /// (<see cref="LineBoost"/>). The project's default hitnormal goes down with them; the skin's cannot.
    /// </summary>
    /// <returns>How many there are.</returns>
    internal static int BelowTheFloor(IEnumerable<SamplePackage> packages)
    {
        int quiet = 0;
        foreach (var package in packages)
        {
            double line = package.Samples.Count == 0 ? 1 : package.MaxOutsideVolume;
            if (line is <= 0 or >= OsuVolume.Floor) continue;
            double down = LineBoost.Of(line);
            foreach (var sample in package.Samples.Where(s => s.SampleArgs.Path != SkinHitnormal))
                sample.SampleArgs.Volume = Kept(sample.SampleArgs.Volume * down);
            package.SetAllOutsideVolume(LineBoost.Line(line));
            quiet++;
        }
        return quiet;
    }

    /// <summary>Each sound's level under its moment's loudest, rounded to whole steps of <paramref name="stepDb"/> (<see cref="StandardExportOptions.LevelStepDb"/>).</summary>
    internal static void RoundLevels(IEnumerable<SamplePackage> packages, double stepDb)
    {
        if (stepDb <= 0) return;
        foreach (var package in packages)
            foreach (var sample in package.Samples.Where(s => s.SampleArgs.Path != SkinHitnormal && s.SampleArgs.Volume > 0))
            {
                double db = 20 * Math.Log10(sample.SampleArgs.Volume);
                double level = Kept(Math.Pow(10, Math.Round(db / stepDb, MidpointRounding.AwayFromZero) * stepDb / 20));
                if (level > 0) sample.SampleArgs.Volume = level;        // under -80 dB: left as it is
            }
    }

    /// <summary>What the limiter of a file with several sounds lets through (amplitude); a sound alone in its file may go up to full scale.</summary>
    private static readonly double Ceiling = Math.Pow(10, new Effects.LimiterSettings().CeilingDb / 20);

    /// <summary>How many more files <see cref="RoomForPeaks"/> may lead to, of all: the mapset is to stay about as big.</summary>
    private const double MoreFiles = 0.05;

    /// <summary>A moment whose files are too loud: how far its files may go down as its line goes up, and how far they do, dB.</summary>
    private sealed class LoudMoment(SamplePackage package, double room)
    {
        public SamplePackage Package => package;
        public double Room => room;
        public double Down { get; set; }
    }

    /// <summary>
    /// A file whose sounds go over that would be held down by its limiter although the moment plays quieter than full scale: where its
    /// green line has room, the line goes up and the files down by as much, so the level heard stays and the peak fits. Not where the
    /// skin's own sound plays along: that has only the line, and would get louder with it. All moments with the same files go down
    /// together, as far as the one with the least room can. Those with all the room they need get files of their own, which are more
    /// files: what helps most goes first, and it ends at <see cref="MoreFiles"/>.
    /// </summary>
    internal static void RoomForPeaks(IReadOnlyList<SamplePackage> packages, DecodedSounds sounds, SampleGeneratingArgsComparer comparer, CancellationToken cancel = default)
    {
        // In tenths of a dB.
        static double Room(SamplePackage p) => p.MaxOutsideVolume is >= 1 or <= 0 ? 0 : Math.Floor(-200 * Math.Log10(p.MaxOutsideVolume) + 1e-6) / 10;
        static double Quieter(double volume, double db) => db == 0 ? volume : Kept(volume * Math.Pow(10, -db / 20));
        static string Name(IEnumerable<SampleGeneratingArgs> sources, double db = 0) =>
            string.Join('|', sources.Select(s => FormattableString.Invariant($"{s.Path}*{Quieter(s.Volume, db)}")).Order(StringComparer.OrdinalIgnoreCase));
        void All<T>(IEnumerable<T> of, Action<T> work) => Parallel.ForEach(of, new ParallelOptions { MaxDegreeOfParallelism = SampleWriter.Workers, CancellationToken = cancel }, work);

        var there = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool Valid(SampleGeneratingArgs s) => there.TryGetValue(s.Path ?? "", out bool known) ? known : there[s.Path ?? ""] = IsValidSource(s);
        var moments = packages.Where(p => p.Samples.Count > 0)
            .Select(p => (Package: p, Files: p.GetCustomIndex(comparer).Samples.Where(f => f.Value.Count > 0).Select(f => (Slot: f.Key, Sources: f.Value.ToList())).ToList())).ToList();
        var some = moments.Where(m => Room(m.Package) > 0 && m.Package.Samples.All(s => Valid(s.SampleArgs))).ToList();
        if (some.Count == 0) return;

        // The peaks one by one are quick to add up, and mostly fit. Only where they don't, the sounds are mixed to see: they rarely peak at once.
        var peaks = new System.Collections.Concurrent.ConcurrentDictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        All(some.SelectMany(m => m.Files).SelectMany(f => f.Sources).Select(s => s.Path).Distinct(StringComparer.OrdinalIgnoreCase), path =>
        {
            try { peaks[path] = sounds.PeakOf(path); }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { /* writing its file says so */ }
        });
        double Sum(List<SampleGeneratingArgs> file) => file.Sum(s => peaks.GetValueOrDefault(s.Path) * s.Volume);
        var mixed = new System.Collections.Concurrent.ConcurrentDictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        All(some.SelectMany(m => m.Files).Select(f => f.Sources).Where(f => f.Count > 1 && Sum(f) > Ceiling && f.All(s => peaks.ContainsKey(s.Path))).DistinctBy(f => Name(f), StringComparer.OrdinalIgnoreCase),
            file => mixed[Name(file)] = DecodedSounds.PeakOf(SampleWriter.Mix(file, sounds)));
        double Over(List<SampleGeneratingArgs> file) => file.Count == 1 ? Sum(file) > 1 ? Sum(file) / Ceiling : 0 : Sum(file) > Ceiling ? mixed.GetValueOrDefault(Name(file)) / Ceiling : 0;

        // Moments with the same files, which go over by as much.
        var loud = some.GroupBy(m => string.Join('\n', m.Files.Select(f => f.Slot + ">" + Name(f.Sources)).Order(StringComparer.OrdinalIgnoreCase)))
            .Select(g => (g.First().Files, Moments: g.Select(m => new LoudMoment(m.Package, Room(m.Package))).ToList()))
            .Select(g => (g.Files, g.Moments, Over: Math.Ceiling(200 * Math.Log10(Math.Max(1, g.Files.Max(f => Over(f.Sources)))) - 0.05) / 10))
            .Where(g => g.Over > 0).ToList();
        var uses = moments.SelectMany(m => m.Files).GroupBy(f => f.Slot + ">" + Name(f.Sources)).ToDictionary(g => g.Key, g => g.Count());
        int most = uses.Count + Math.Max(8, (int)(uses.Count * MoreFiles));

        // Takes moments with the same files, as far down as each other, to another level, if there are no more files then than so many.
        bool Move(List<(string Slot, List<SampleGeneratingArgs> Sources)> files, List<LoudMoment> which, double down, int limit)
        {
            var names = files.Select(f => (Now: f.Slot + ">" + Name(f.Sources, which[0].Down), Then: f.Slot + ">" + Name(f.Sources, down))).Where(n => n.Now != n.Then).ToList();
            if (uses.Count + names.Count(n => !uses.ContainsKey(n.Then)) - names.Count(n => uses[n.Now] == which.Count) > limit) return false;
            foreach (var (now, then) in names)
            {
                if ((uses[now] -= which.Count) == 0) uses.Remove(now);
                uses[then] = uses.GetValueOrDefault(then) + which.Count;
            }
            foreach (var moment in which) moment.Down = down;
            return true;
        }
        // Whole and half dB as well: a sound that several files share needs fewer other levels then.
        static IEnumerable<double> Levels(double over, double room) => new[] { over, Math.Ceiling(over * 2) / 2, Math.Ceiling(over) }.Where(db => db <= room).DefaultIfEmpty(room).Distinct();

        foreach (var (files, all, over) in loud)
            foreach (double db in Levels(over, all.Min(m => m.Room))) if (Move(files, all, db, uses.Count)) break;
        foreach (var (files, all, over) in loud.OrderByDescending(g => g.Moments.Where(m => m.Room >= g.Over).Sum(m => Math.Max(0, g.Over - m.Down)) / g.Files.Count))
        {
            var able = all.Where(m => m.Room >= over && m.Down < over).ToList();
            if (able.Count == 0) continue;
            foreach (double db in Levels(over, able.Min(m => m.Room))) if (Move(files, able, db, most)) break;
        }
        foreach (var moment in loud.SelectMany(g => g.Moments).Where(m => m.Down > 0))
        {
            foreach (var sample in moment.Package.Samples) sample.SampleArgs.Volume = Quieter(sample.SampleArgs.Volume, moment.Down);
            moment.Package.SetAllOutsideVolume(Math.Min(1, moment.Package.MaxOutsideVolume * Math.Pow(10, moment.Down / 20)));
        }
    }

    /// <summary>
    /// A moment louder than a 100 % green line (a track turned up above 0 dB): its sounds' files are made louder by the next
    /// whole step and the green line takes back what that is too much (<see cref="LineBoost"/>), so the level is the one heard in
    /// playback. The hitnormal that stands in for one of the project's (the skin's, or its default) is as loud as the line.
    /// </summary>
    internal static void AboveTheCeiling(IEnumerable<SamplePackage> packages)
    {
        foreach (var package in packages)
        {
            double line = package.Samples.Count == 0 ? 1 : package.MaxOutsideVolume;
            if (line <= 1) continue;
            double boost = LineBoost.Of(line);
            foreach (var sample in package.Samples.Where(s => s.Priority != StandIn)) sample.SampleArgs.Volume = Kept(sample.SampleArgs.Volume * boost);
            package.SetAllOutsideVolume(LineBoost.Line(line));
        }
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
