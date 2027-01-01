using AHS.Core.Drums;
using System.Text.Json;
using AHS.Core.Audio;
using AHS.Core.Automation;
using AHS.Core.Effects;
using AHS.Core.Refinement;
using AHS.Osu;
using AHS.Osu.Effects;
using AHS.Plugins;

namespace AHS.Server;

/// <summary>
/// The osu! export screen's API: the project's lanes as osu! layers, the mapset and its
/// difficulties, a dry run on copies, then a write with a backup, and restoring a backup.
/// Nothing touches a mapset until <c>POST /api/osu/write</c>, which only writes the last dry run.
/// </summary>
public static class OsuEndpoints
{
    /// <summary>A lane's osu! target: the sample set and slot it plays as.</summary>
    public sealed record SlotEntry(OsuSampleSet Set, OsuHitsound Sound);

    /// <summary>The project's own hitnormal for its hits that have none (a lone snare or clap), where osu! would play the skin's.</summary>
    /// <param name="Sample">Its file; one in the project's folder is written from there. Null: the skin's plays.</param>
    /// <param name="Level">How loud, against the loudest sound of the moment (1: as loud).</param>
    /// <param name="UnderSynths">Also, quieter, under the clicks that have only synths on them.</param>
    public sealed record OwnHitnormal(string? Sample = null, double Level = 1, bool UnderSynths = false);

    /// <summary>The project's export settings, saved in its folder as osu/settings.json.</summary>
    public sealed record OsuSettings
    {
        public string? SongsFolder { get; init; }
        public string? MapsetFolder { get; init; }
        public List<string> Difficulties { get; init; } = [];
        public string? BaseDifficulty { get; init; }
        public CopyMode Mode { get; init; } = CopyMode.Smart;
        public bool HitsOnNoObject { get; init; }
        public Dictionary<string, SlotEntry> Slots { get; init; } = [];
        /// <summary>A moment with no hitnormal hit never plays another moment's hitnormal file (the skin's plays): see StandardExportOptions.StrictHitnormals.</summary>
        public bool StrictHitnormals { get; init; } = true;
        /// <summary>Also write the preview difficulty (one object per sound, its own hsa- files) into the mapset.</summary>
        public bool PreviewDifficulty { get; init; }
        /// <summary>How the hitsound files are written (WAV or OGG, rate and mono).</summary>
        public SampleFormat Format { get; init; } = SampleFormat.Default;
        /// <summary>Slider ends with no hit are muted.</summary>
        public bool MuteSliderEnds { get; init; }
        /// <summary>Sliders make no slide sound: empty sliderslide files (ApplyOptions.MuteSliderSlides).</summary>
        public bool MuteSliderSlides { get; init; }
        /// <summary>How finely the level of a sound sharing a moment with a louder one is kept, in dB (0: exactly); see StandardExportOptions.LevelStepDb.</summary>
        public double LevelStepDb { get; init; } = 1;
        /// <summary>Hitsound files whose first peak is later than 5 ms are trimmed.</summary>
        public bool TrimLatePeaks { get; init; } = true;
        /// <summary>The longest a track's sounds may be in the mapset, in seconds, by track (<see cref="LengthLimit"/>). None: they stay whole.</summary>
        public Dictionary<string, double> Limits { get; init; } = [];
        /// <summary>The hitnormal under hits that have none (<see cref="HitnormalOf"/>).</summary>
        public OwnHitnormal Hitnormal { get; init; } = new();
    }

    // The sample set and sound a lane of each type starts with.
    private static readonly Dictionary<string, SlotEntry> DefaultSlots = new(StringComparer.OrdinalIgnoreCase)
    {
        ["kick"] = new(OsuSampleSet.Drum, OsuHitsound.Normal),
        ["snare"] = new(OsuSampleSet.Soft, OsuHitsound.Clap),
        ["clap"] = new(OsuSampleSet.Normal, OsuHitsound.Clap),
        ["hat"] = new(OsuSampleSet.Soft, OsuHitsound.Whistle),
        ["openhat"] = new(OsuSampleSet.Drum, OsuHitsound.Whistle),
        ["tom"] = new(OsuSampleSet.Drum, OsuHitsound.Clap),
        ["crash"] = new(OsuSampleSet.Soft, OsuHitsound.Finish),
        ["ride"] = new(OsuSampleSet.Soft, OsuHitsound.Whistle),
        ["perc"] = new(OsuSampleSet.Normal, OsuHitsound.Whistle),
    };

    // What was different before 0.2.1. Lanes from then keep it: their mapsets were exported with it.
    private static readonly Dictionary<string, SlotEntry> SlotsBefore = new(StringComparer.OrdinalIgnoreCase)
    {
        ["snare"] = new(OsuSampleSet.Normal, OsuHitsound.Clap),
        ["openhat"] = new(OsuSampleSet.Soft, OsuHitsound.Finish),
        ["tom"] = new(OsuSampleSet.Drum, OsuHitsound.Whistle),
    };

    /// <summary>The lanes switched off (a group's members when the group is), and whether some track is soloed (a way of listening: the export ignores it, and says so).</summary>
    public sealed record ExportMutes(IReadOnlyCollection<string> Muted, bool Soloed);

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    // The last dry run per project folder: the write step writes exactly this.
    private static readonly Dictionary<string, ApplyPlan> LastPlans = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lock Gate = new();


    /// <summary>
    /// The dry run: every hit rendered and named, exported into copies in the project's staging folder,
    /// read back and checked. Nothing in the mapset changes; the write step writes exactly this plan.
    /// </summary>
    /// <param name="mutes">Tracks and groups switched off: left out of the export, as they are not heard.</param>
    public static (ApplyPlan Plan, List<OsuLayer> Layers) DryRun(ProjectSession p, PluginService plugins,
                                                                  ExportProgress? progress = null, CancellationToken cancel = default, ExportMutes? mutes = null)
    {
        lock (Rendered)
            for (int again = 0; ; again++)
                try { return DryRunNow(p, plugins, progress, cancel, mutes); }
                // A rendered sound is damaged: it is rendered again.
                catch (InvalidDataException e) when (again < 3 && AudioFile.Unreadable(e) is { } sound && RenderCache.RemoveDamaged(Path.Combine(WorkFolder(p), SampleBouncer.Folder), sound)) { }
    }

    private static (ApplyPlan Plan, List<OsuLayer> Layers) DryRunNow(ProjectSession p, PluginService plugins, ExportProgress? progress, CancellationToken cancel, ExportMutes? mutes)
    {
        cancel.ThrowIfCancellationRequested();
        lock (Gate) LastPlans.Remove(p.OutDir);          // its staged files are about to go
        var settings = Load(p);
        // Said now: rendering every sound can take minutes.
        if (settings.MapsetFolder is null) throw new InvalidOperationException("Pick a mapset first.");
        if (!Directory.Exists(settings.MapsetFolder)) throw new InvalidOperationException($"The mapset is missing: {settings.MapsetFolder}");
        if (settings.Difficulties.Count == 0 && !settings.PreviewDifficulty) throw new InvalidOperationException("Tick a difficulty first.");
        plugins.AwaitList(p, cancel);
        plugins.LearnInputs(p, cancel);
        plugins.KeepSettings(cancel);     // what open plug-in windows show now
        cancel.ThrowIfCancellationRequested();
        using var stops = PluginService.StopsWith(cancel);
        progress ??= new();
        using var told = progress.OnThisThread();
        List<ApplyWarning> renderNotes = [.. Kept(p).Difficulties.Except(settings.Difficulties, StringComparer.OrdinalIgnoreCase)
            .Select(gone => new ApplyWarning("tick-gone", $"{OsuFiles.VersionOf(gone)} is missing from the mapset. Tick it again if you renamed it"))];
        void Step()
        {
            cancel.ThrowIfCancellationRequested();
            progress.Hit();
        }
        // Lane samples that still play from the mapset are read from the project's copies: this export may write over them.
        var kept = settings.MapsetFolder is { } target && Directory.Exists(target) ? KeptSamples.Keep(p, target) : null;
        // Gone through once without rendering: what there is to make.
        List<OsuLayer> layers = [];
        int hits = 0, moments = 0;
        var wants = RenderAhead.Wanted(() => layers = Layers(p, settings, render: false, step: () => { cancel.ThrowIfCancellationRequested(); hits++; }, mutes: mutes, moreSteps: more => moments = more, kept: kept));
        var buses = new SoundNamer(p, plugins, []);
        void Begins(IReadOnlyList<ExportProgress.Work> notes) => progress.Render(hits, layers.Select(l => l.SamplePath).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            wants.Sounds.ToDictionary(s => s.Key, s => new ExportProgress.Work(BusSums.IsBus(s.Key) ? buses.Through(s.Key) : s.Value.Through, s.Value.Count, after: s.Key == RenderAhead.Cuts || BusSums.IsBus(s.Key)), StringComparer.OrdinalIgnoreCase), notes);
        // The synths' notes take nearly all the time: they are rendered several at once, beside this.
        using (var ahead = plugins.Ahead(wants.Notes, Path.Combine(WorkFolder(p), SampleBouncer.Folder, "ahead"), cancel, progress, Begins))
        {
            layers = Layers(p, settings, true, plugins, renderNotes, Step, mutes, more => progress.Fewer(moments - more), kept);
            ahead.Complete();
        }
        progress.Track(null, null);
        if (layers.Count == 0) throw new InvalidOperationException("No hits with a sample to export.");
        var plan = MapsetApply.Plan(layers, new ApplyOptions
        {
            MapsetFolder = settings.MapsetFolder,
            Difficulties = settings.Difficulties,
            BaseDifficulty = settings.BaseDifficulty,
            WorkFolder = WorkFolder(p),
            Mode = settings.Mode,
            HitsOnNoObject = settings.HitsOnNoObject,
            StrictHitnormals = settings.StrictHitnormals,
            DefaultHitnormal = HitnormalOf(p, settings, kept),
            PreviewDifficulty = settings.PreviewDifficulty,
            Format = settings.Format,
            MuteSliderEnds = settings.MuteSliderEnds,
            MuteSliderSlides = settings.MuteSliderSlides,
            LevelStepDb = settings.LevelStepDb,
            TrimLatePeaks = settings.TrimLatePeaks,
        }, progress, cancel);
        if (renderNotes.Count > 0) plan = plan with { Warnings = [.. renderNotes.Distinct(), .. plan.Warnings] };
        ExportSize.Keep(p, settings, plan);
        progress.Finish();
        lock (Gate) LastPlans[p.OutDir] = plan;
        return (plan, layers);
    }

    /// <summary>Writes the last dry run into the mapset (backing up every file it replaces or removes).</summary>
    /// <param name="edit">Runs the change this makes in the project itself: lanes play the project's own copies of samples it replaced.</param>
    public static WriteResult Write(ProjectSession p, ExportProgress? progress = null, Action<Action>? edit = null)
    {
        ApplyPlan? plan;
        lock (Gate) LastPlans.Remove(p.OutDir, out plan);
        if (plan is null) throw new InvalidOperationException("Do a dry run first.");
        var written = KeptSamples.Around(p, plan.Options.MapsetFolder, () => MapsetApply.Write(plan, progress), edit);
        ExportSize.Written(p, plan.Options.MapsetFolder);
        progress?.Finish();
        return written;
    }

    /// <summary>What went after a write: old backups and rendered sounds, and the space they and the staged copies took.</summary>
    public sealed record Cleaned(int Backups, int Sounds, long Bytes);

    /// <summary>One at a time: a dry run, the clean-up of the sounds it reads, or one of them being packed (<see cref="SoundPacker"/>).</summary>
    internal static readonly Lock Rendered = new();

    /// <summary>
    /// After a write that went through: the staged copies, the backups that are not needed (<see cref="MapsetApply.CleanUp"/>) and
    /// the rendered sounds the project does not use any more. Off the UI thread: it names every sound of the project. Never fails, also
    /// when the project was closed or deleted meanwhile: what it cannot be sure of stays.
    /// </summary>
    public static Cleaned CleanUp(ProjectSession p, string mapset)
    {
        lock (Rendered)
        {
            bool waiting;
            lock (Gate) waiting = LastPlans.ContainsKey(p.OutDir);
            if (waiting) return new(0, 0, 0);               // a new dry run's files are staged
            int backups = 0;
            long bytes = 0;
            try
            {
                (backups, bytes) = MapsetApply.CleanUp(WorkFolder(p), mapset, KeptSamples.PathsOf(p));
                // A plug-in that is not here now could not make its sounds again: all of them stay.
                if (ChainEndpoints.Read(p).Lanes.Values.Any(c => c.Missing.Any())) return new(backups, 0, bytes);
                var now = DateTime.UtcNow;
                var (sounds, size) = RenderCache.RemoveUnused(Path.Combine(WorkFolder(p), SampleBouncer.Folder), SoundsOf(p), now);
                return new(backups, sounds, bytes + size);
            }
            // A file that cannot be read, or a sound that cannot be named: all of them stay. Whatever it is (a damaged file can hold anything),
            // the export went through, and what is not cleared away now is next time.
            catch (Exception) { return new(backups, 0, bytes); }
        }
    }

    /// <summary>The names of every rendered sound the project's hits and notes come from, tracks that are switched off included. Renders nothing.</summary>
    internal static HashSet<string> SoundsOf(ProjectSession p) =>
        RenderCache.AskedBy(() => Layers(p, Load(p), render: false, kept: null, everything: true));

    /// <summary>Whether this is the dry run <see cref="Write"/> would write.</summary>
    public static bool CanWrite(ProjectSession p, ApplyPlan plan) { lock (Gate) return LastPlans.TryGetValue(p.OutDir, out var last) && ReferenceEquals(last, plan); }

    /// <summary>How many clicks a difficulty has, and those no hit of the project's lands on (osu! milliseconds).</summary>
    public sealed record Unheard(int Clicks, IReadOnlyList<double> Silent);

    /// <summary>The clicks without a sound in a dry run's difficulties (by file name), of the maps and the project as they are now.</summary>
    public static Dictionary<string, Unheard> ClicksWithoutSound(ProjectSession p, ApplyPlan plan, ExportMutes? mutes = null)
    {
        double[] moments = [.. StandardExport.MomentsOf(Layers(p, Load(p), render: false, mutes: mutes)).Select(m => m.Time)];
        var found = new Dictionary<string, Unheard>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in plan.Difficulties)
            if (MapsetApply.ClicksOf(plan.Options.MapsetFolder, d.FileName) is { } clicks)
                found[d.FileName] = new(clicks.Count, MapsetApply.Without(clicks, moments, plan.Options.LeniencyMs));
        return found;
    }

    /// <summary>The settings as they are saved: the same text, the same settings.</summary>
    public static string TextOf(OsuSettings settings) => JsonSerializer.Serialize(settings, Json);

    /// <summary>Puts a backup of the mapset back. The last dry run was made for the mapset as it was before: it cannot be written now.</summary>
    public static BackupManifest Restore(ProjectSession p, string backupFolder, ExportProgress? progress = null)
    {
        var restored = MapsetApply.Restore(backupFolder, progress);
        lock (Gate) LastPlans.Remove(p.OutDir);
        ExportSize.Restored(p, restored.MapsetFolder);
        progress?.Finish();
        return restored;
    }

    public static void SetSettings(ProjectSession p, OsuSettings settings)
    {
        Save(p, settings);
        lock (Gate) LastPlans.Remove(p.OutDir);
    }

    /// <summary>Mapset folders in the osu! Songs folder whose name has every word of <paramref name="query"/>.</summary>
    /// <summary>
    /// Mapset folders matching every word of <paramref name="query"/> (in any order, punctuation and
    /// case ignored: "ito replica", "kashitaro", "310934"), best first: a folder whose name starts
    /// with the query, then by name. The Songs folder is listed once and kept for a minute.
    /// </summary>
    public static List<string> Mapsets(ProjectSession p, string query, int take = 60)
    {
        string? songs = SongsFolder(p, Load(p));
        if (songs is null || !Directory.Exists(songs)) return [];
        var all = SongFolders(songs);
        var words = Words(query);
        if (words.Length == 0) return all.Take(take).Select(x => x.Path).ToList();
        string joined = string.Join(' ', words);
        return all.Where(x => words.All(w => x.Key.Contains(w, StringComparison.Ordinal)))
            .OrderBy(x => x.Key.StartsWith(joined, StringComparison.Ordinal) || x.Key.Contains(" " + joined, StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(x => Path.GetFileName(x.Path), StringComparer.OrdinalIgnoreCase)
            .Take(take).Select(x => x.Path).ToList();
    }

    private static readonly object SongsGate = new();
    private static (string Folder, DateTime At, List<(string Path, string Key)> List)? _songs;

    private static List<(string Path, string Key)> SongFolders(string songs)
    {
        lock (SongsGate)
        {
            if (_songs is { } c && c.Folder == songs && DateTime.UtcNow - c.At < TimeSpan.FromMinutes(1)) return c.List;
            var list = Directory.EnumerateDirectories(songs)
                .Select(d => (Path: d, Key: string.Join(' ', Words(Path.GetFileName(d)))))
                .OrderBy(x => Path.GetFileName(x.Path), StringComparer.OrdinalIgnoreCase).ToList();
            _songs = (songs, DateTime.UtcNow, list);
            return list;
        }
    }

    /// <summary>Lower-case words, punctuation dropped ("ITO KASHITARO - Replica" → ito kashitaro replica).</summary>
    private static string[] Words(string text) =>
        new string(text.ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : ' ').ToArray()).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    public static string WorkFolder(ProjectSession p) => Path.Combine(p.OutDir, "osu");

    /// <summary>The export settings' file in the project's folder.</summary>
    internal static readonly string SettingsName = Path.Combine("osu", "settings.json");
    private static string SettingsPath(ProjectSession p) => Path.Combine(p.OutDir, SettingsName);

    /// <summary>The settings as they are saved, with ticks of difficulties that are gone.</summary>
    private static OsuSettings Kept(ProjectSession p) => AHS.Core.IO.DamagedFile.Read(SettingsPath(p), Parse) ?? new();

    private static OsuSettings Load(ProjectSession p)
    {
        var settings = Kept(p);
        if (settings.MapsetFolder is null && SuggestedMapset(p) is { } suggested)
            settings = settings with { MapsetFolder = suggested };
        // A difficulty deleted or renamed in osu! is not ticked any more. A folder that is not there now says nothing about its own.
        if (settings.MapsetFolder is not { } folder || !Directory.Exists(folder)) return settings;
        bool Gone(string difficulty) => !File.Exists(Path.Combine(folder, difficulty));
        if (settings.Difficulties.Any(Gone)) settings = settings with { Difficulties = [.. settings.Difficulties.Where(d => !Gone(d))] };
        return settings.BaseDifficulty is { } from && Gone(from) ? settings with { BaseDifficulty = null } : settings;
    }

    /// <summary>The settings in a file, null without one; a damaged file throws a <see cref="JsonException"/>.</summary>
    internal static OsuSettings? Parse(string path) => AHS.Core.IO.AtomicFile.Exists(path) ? Allowed(Read(AHS.Core.IO.AtomicFile.ReadAllText(path)), Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(path)))!) : null;

    /// <summary>The settings without the folders AHS does not look into (<see cref="AHS.Core.IO.PathRule"/>), and with names of difficulties only.</summary>
    private static OsuSettings Allowed(OsuSettings settings, string project)
    {
        string? Folder(string? folder) => AHS.Core.IO.PathRule.Allows(folder, project) ? folder : null;
        return settings with
        {
            MapsetFolder = Folder(settings.MapsetFolder), SongsFolder = Folder(settings.SongsFolder),
            Difficulties = [.. (settings.Difficulties ?? []).Where(MapsetName.IsPlain)], BaseDifficulty = MapsetName.IsPlain(settings.BaseDifficulty) ? settings.BaseDifficulty : null,
        };
    }

    /// <summary>
    /// The export settings as saved. Ones from before <see cref="OsuSettings.LevelStepDb"/> have <c>volumeTolerance</c>, a share of
    /// osu!'s volume (exact, 5, 10 or 20 %): the choice is kept, as the step at the same place in the export window's list.
    /// Ones that ask for MP3 files get OGG.
    /// </summary>
    internal static OsuSettings Read(string json)
    {
        var settings = JsonSerializer.Deserialize<OsuSettings>(json, Json) ?? throw new JsonException("The file holds nothing.");
        settings = settings with { Format = (settings.Format ?? SampleFormat.Default).WithoutMp3(), Limits = settings.Limits ?? [], Hitnormal = settings.Hitnormal ?? new() };
        using var saved = JsonDocument.Parse(json);
        if (saved.RootElement.ValueKind != JsonValueKind.Object || saved.RootElement.TryGetProperty("levelStepDb", out _)
            || !saved.RootElement.TryGetProperty("volumeTolerance", out var old) || !old.TryGetDouble(out double share)) return settings;
        return settings with { LevelStepDb = share switch { <= 0 => 0, < 0.075 => 0.5, < 0.15 => 1, _ => 2 } };
    }

    private static void Save(ProjectSession p, OsuSettings settings)
    {
        Directory.CreateDirectory(WorkFolder(p));
        AHS.Core.IO.AtomicFile.WriteAllText(SettingsPath(p), TextOf(settings));
        MapsetChoices.Keep(p, settings);
    }

    /// <summary>The file of the project's own hitnormal (null: none is picked). It may not be there any more.</summary>
    public static string? HitnormalFile(ProjectSession p, OsuSettings settings) =>
        string.IsNullOrWhiteSpace(settings.Hitnormal.Sample) ? null : Path.GetFullPath(AHS.Core.IO.PathRule.Look(settings.Hitnormal.Sample, p.OutDir), Path.GetFullPath(p.OutDir));

    /// <summary>The project's own hitnormal as the export and playback take it.</summary>
    /// <param name="kept">The project's copies of samples that lie in the mapset (<see cref="KeptSamples.Keep"/>).</param>
    internal static DefaultHitnormal? HitnormalOf(ProjectSession p, OsuSettings settings, IReadOnlyDictionary<string, string>? kept = null) =>
        HitnormalFile(p, settings) is { } file ? new(kept?.GetValueOrDefault(file, file) ?? file, settings.Hitnormal.Level, settings.Hitnormal.UnderSynths) : null;

    /// <summary>The settings with this file as the project's own hitnormal (null: none; its level stays for the next one).</summary>
    public static OsuSettings WithHitnormal(ProjectSession p, OsuSettings settings, string? file)
    {
        if (file is null) return settings with { Hitnormal = settings.Hitnormal with { Sample = null } };
        string full = Path.GetFullPath(KeptSamples.Picked(p.OutDir, file)), inside = Path.GetFullPath(p.OutDir).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        // From the project's folder, so that a copy of the project plays its own.
        return settings with { Hitnormal = settings.Hitnormal with { Sample = full.StartsWith(inside, StringComparison.OrdinalIgnoreCase) ? full[inside.Length..] : full } };
    }

    /// <summary>The project's own hitnormal is this copy from now on, when it is the file one was made of (<see cref="KeptSamples.Around"/>).</summary>
    internal static void UseSamples(ProjectSession p, IReadOnlyDictionary<string, string> copies)
    {
        var settings = Kept(p);          // nothing else changes: ticks of difficulties that are gone are told of later
        if (HitnormalFile(p, settings) is { } file && copies.TryGetValue(file, out string? copy)) Save(p, WithHitnormal(p, settings, copy));
    }

    /// <summary>The mapset the song was imported from, when it came from an osu! mapset.</summary>
    private static string? SuggestedMapset(ProjectSession p)
    {
        string? folder = p.SourcePath is { } source ? Path.GetDirectoryName(source) : null;
        return folder is not null && Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*.osu").Any() ? folder : null;
    }

    internal static string? SongsFolder(ProjectSession p, OsuSettings settings)
    {
        if (settings.SongsFolder is { } own && Directory.Exists(own)) return own;
        if (AppSettings.Load().OsuSongsFolder is { } global && Directory.Exists(global)) return global;
        if (SuggestedMapset(p) is { } mapset) return Path.GetDirectoryName(mapset);
        return OsuInstall.SongsFolder();
    }

    private static SlotEntry SlotOf(ProjectSession p, OsuSettings settings, string lane)
    {
        if (settings.Slots.TryGetValue(lane, out var own)) return own;
        string type = TrackOrder.IsMidi(lane) ? ProjectSession.Perc : p.TypeOf(lane);       // a MIDI track has no lane type
        if (!TrackOrder.IsMidi(lane) && !p.HasNewSlots(lane) && SlotsBefore.TryGetValue(type, out var before)) return before;
        return DefaultSlots.TryGetValue(type, out var slot) ? slot : DefaultSlots[ProjectSession.Perc];
    }

    /// <summary>
    /// The project's hits as layers: one per lane, sound and volume. A hit's sound is its sample
    /// with the lane's pan and pitch automation at the hit baked in (bounced when
    /// <paramref name="render"/>, else only named, for the budget meter); its volume is the lane's
    /// volume automation (a drum hit has no velocity of its own). The order of the tracks, lanes and MIDI alike, is priority.
    /// </summary>
    internal static List<OsuLayer> Layers(ProjectSession p, OsuSettings settings, bool render = true,
                                                                  PluginService? plugins = null, List<ApplyWarning>? notes = null, Action? step = null, ExportMutes? mutes = null,
                                                                  Action<int>? moreSteps = null, IReadOnlyDictionary<string, string>? kept = null, bool everything = false)
    {
        notes ??= [];
        var sounds = new SoundNamer(p, plugins, notes) { Kept = kept };
        sounds.ReportMissing();
        var sums = new BusSums(p, plugins, sounds, settings, render, notes);
        var order = TrackOrder.Of(p);
        int Priority(string lane) => order.FindIndex(id => id.Equals(lane, StringComparison.OrdinalIgnoreCase)) is >= 0 and var at ? at : order.Count;
        var groups = TrackGroups.Load(p);
        var all = new List<LanePlaced>();
        if (mutes is { Soloed: true })
            notes.Add(new("solo-ignored", "Solo is ignored: every track that is on is exported.", Note: true));
        foreach (var lane in p.Hits.Where(h => !h.Silent).GroupBy(h => h.Instrument ?? LaneTypes.SampleLaneOf(h.Lane), StringComparer.OrdinalIgnoreCase))
        {
            if (mutes?.Muted.Contains(lane.Key, StringComparer.OrdinalIgnoreCase) == true)
            {
                notes.Add(new("lane-muted", $"{TrackNames.Of(p, lane.Key)} is off: {lane.Count()} hit{(lane.Count() == 1 ? "" : "s")} not exported.", Note: true));
                continue;
            }
            var slot = SlotOf(p, settings, lane.Key);
            ExportProgress.Current?.Track(lane.Key, TrackNames.Of(p, lane.Key));
            all.AddRange(Placed(p, sounds, sums, lane.Key, lane.Key, slot, Priority(lane.Key), groups,
                (namer, first) => DrumSounds(p, namer, lane.Key, lane, render, plugins, notes, first ? step : null)));
        }
        all.AddRange(MidiPlaced(p, settings, sounds, render, plugins, notes, Priority, step, mutes, sums, everything));
        moreSteps?.Invoke(sums.Steps(all));
        // Last, so that a group's or Main's devices have met the sounds whole, as in playback.
        return ToLayers(LengthLimit.Apply(p, settings.Limits, sums.Combine(all, step), render));
    }

    /// <summary>A lane's sounds as placed ones, with their files of only the lane's own devices where a bus works on the sum.</summary>
    /// <param name="render">Names (and renders) the lane's sounds with a namer; true: the first time, for the progress.</param>
    internal static List<LanePlaced> Placed(ProjectSession p, SoundNamer sounds, BusSums? sums, string lane, string name, SlotEntry slot, int priority, IReadOnlyList<TrackGroup> groups,
                                            Func<SoundNamer, bool, IEnumerable<PlacedSound>> render)
    {
        var whole = render(sounds, true).ToList();
        var alone = sums?.OwnSounds(lane) is { } own ? render(own, false).ToList() : null;
        return [.. whole.Select((x, i) => new LanePlaced(lane, name, slot, priority, x.File, x.Time,
            GreenLineVolume(p, sounds.Automation, lane, x.Time, groups), Ms(p, x.Time)) { OwnFile = alone?[i].File })];
    }

    internal static double Ms(ProjectSession p, double time) => p.Timing?.ToOsuMs(time) ?? time * 1000;

    /// <summary>
    /// A sound of a lane where the export places it: the slot it plays as, its file with every device baked in, its volume on
    /// osu!'s scale and its time in the map. <see cref="OwnFile"/> has only the lane's own devices, for a bus that works on the sum.
    /// </summary>
    internal sealed record LanePlaced(string Lane, string Name, SlotEntry Slot, int Priority, string File, double Time, double Volume, double Ms)
    {
        public string? OwnFile { get; init; }

        /// <summary>The tracks it is of, and how long after its start (seconds) each comes in: its lane, or those a bus made one sound of.</summary>
        public IReadOnlyList<(string Track, double After)> Of { get; init; } = [(Lane, 0)];

        /// <summary>The whole file, when a limit cut it (<see cref="LengthLimit"/>).</summary>
        public string? Uncut { get; init; }

        /// <summary>Where the tracks' limits end it, in seconds. Null when one of them has none: that one is to be heard whole.</summary>
        public double? Limit(IReadOnlyDictionary<string, double> limits) =>
            limits.Count > 0 && Of.All(x => limits.TryGetValue(x.Track, out double most) && most > 0) ? Of.Max(x => x.After + limits[x.Track]) : null;
    }

    /// <summary>Placed sounds as layers: one for each of a lane's files and volumes, with its times.</summary>
    private static List<OsuLayer> ToLayers(IEnumerable<LanePlaced> placed)
    {
        var layers = new List<OsuLayer>();
        foreach (var lane in placed.GroupBy(x => x.Lane, StringComparer.OrdinalIgnoreCase))
            foreach (var group in lane.GroupBy(x => (x.File, x.Volume, x.Slot, x.Priority)).OrderBy(g => g.Key.File).ThenByDescending(g => g.Key.Volume))
                layers.Add(new OsuLayer($"{group.First().Name} {Path.GetFileNameWithoutExtension(group.Key.File)}", group.Key.Slot.Set, group.Key.Slot.Sound,
                    group.Key.File, group.Select(x => x.Ms).OrderBy(t => t).ToList())
                {
                    Priority = group.Key.Priority,
                    Volume = group.Key.Volume,
                    Tracks = [.. group.First().Of.Select(x => x.Track).Distinct(StringComparer.OrdinalIgnoreCase)],
                    Synth = group.First().Of.All(x => TrackOrder.IsMidi(x.Track)),
                    Uncut = group.First().Uncut,
                });
        return layers;
    }

    /// <summary>A sound as the export places it: its file, and when.</summary>
    internal readonly record struct PlacedSound(string File, double Time);

    /// <summary>
    /// A drum lane's hits as sounds (one for each of its samples), with the lane's and Main's pan and pitch automation,
    /// the lane's, its group's and Main's devices baked in.
    /// </summary>
    internal static IEnumerable<PlacedSound> DrumSounds(ProjectSession p, SoundNamer sounds, string lane, IEnumerable<DrumHit> hits, bool render,
                                                        PluginService? plugins, List<ApplyWarning> notes, Action? step = null)
    {
        var automation = sounds.Automation;
        IReadOnlyList<string> files = [.. p.LaneSamples(lane).Files.Select(f => sounds.Kept?.GetValueOrDefault(f, f) ?? f)];
        // An instrument lane plays its note (one rendered one-shot for each tempo of the song) on every hit, whatever the hit's own
        // sample; with its instrument's parameters automated, the note at each hit carries the values there. The sample box
        // is the sample's, so it does not cut the instrument's note (playback never did).
        var all = hits.ToList();
        if (all.Count == 0) yield break;
        bool instrumentAutomated = ChainEndpoints.NoteAutomated(automation, sounds.Chains, lane);
        var noteFiles = new Dictionary<double, string?>();
        string? NoteAt(double time)
        {
            if (instrumentAutomated) return ChainEndpoints.NoteFile(p, plugins, lane, render, notes, time, automation);
            double tempo = ChainEndpoints.NoteTempo(p.Grid, time);
            return noteFiles.TryGetValue(tempo, out var known) ? known : noteFiles[tempo] = ChainEndpoints.NoteFile(p, plugins, lane, render, notes, time);
        }
        string? noteFile = NoteAt(all[0].OutputTime);
        var trim = noteFile is null ? sounds.Clips.GetValueOrDefault(lane) : null;
        // A note may not be rendered yet: its length is the held part and the tail it may have.
        double? seconds = noteFile is null ? null : sounds.Chains.Of(lane).LengthSeconds + Math.Min(2, ChainEndpoints.Rules().CapSeconds);
        foreach (var h in all)
        {
            step?.Invoke();
            double time = h.OutputTime;
            var values = Playback.MainTrack.Combine(automation.At(lane, time), automation.At(Playback.MainTrack.Id, time));
            string? note = noteFile is null ? null : NoteAt(time);
            foreach (string file in note is not null ? [note] : MixRenderer.SamplesFor(h, lane, _ => files))
                yield return new(render ? sounds.Render(lane, file, values, trim, time, seconds) : sounds.Resolve(lane, file, values, trim, time, seconds).Path, time);
        }
    }

    /// <summary>
    /// A MIDI track's notes as sounds: each rendered by the track's instrument with its own automated parameters at the note
    /// and while it sounds, on a transport at the song's tempo and the note's place in its bar, then through the devices.
    /// On an instrument that plays one note at a time a note ends where the next one starts, as in playback: osu! plays
    /// every file to its end, so the first note's release would sound through the second.
    /// </summary>
    internal static IEnumerable<PlacedSound> MidiSounds(ProjectSession p, SoundNamer sounds, MidiTrack track, ChainDevice instrument, IEnumerable<MidiNote> played, bool render,
                                                        PluginService? plugins, List<ApplyWarning> notes, Action? step = null)
    {
        var chain = sounds.Chains.Of(track.Lane);
        double tail = Math.Min(2, ChainEndpoints.Rules().CapSeconds);
        var order = played.OrderBy(n => n.Time).ToList();
        // Asked only when some note could reach into the next one.
        bool reaches = order.Zip(order.Skip(1)).Any(x => x.Second.Time - x.First.Time > NoteCut.Together && x.Second.Time - x.First.Time < x.First.Length + tail);
        var cuts = reaches && NoteCut.OneAtATime(p, plugins, instrument, render) ? new NoteCut() : null;
        for (int i = 0; i < order.Count; i++)
        {
            var n = order[i];
            step?.Invoke();
            var values = Playback.MainTrack.Combine(sounds.Automation.At(track.Lane, n.Time), sounds.Automation.At(Playback.MainTrack.Id, n.Time));
            int pitch = Math.Clamp(n.Pitch + (int)Math.Round(values.Pitch), 0, 127);
            var (own, ramps) = ChainEndpoints.InstrumentAutomation(sounds.Automation, track.Lane, instrument, n.Time, n.Length + tail);
            string file = ChainEndpoints.MidiNoteFile(p, plugins, chain, instrument, pitch, n.Velocity, n.Length, render, notes, own, n.Time, ramps, track.Name);
            if (cuts is not null && order.Skip(i + 1).FirstOrDefault(x => x.Time - n.Time > NoteCut.Together) is { } next) file = cuts.Cut(file, next.Time - n.Time, render);
            var flat = values with { Pitch = 0 };                       // the pitch is the note's
            yield return new(render ? sounds.Render(track.Lane, file, flat, null, n.Time, n.Length + tail) : sounds.Resolve(track.Lane, file, flat, null, n.Time, n.Length + tail).Path, n.Time);
        }
    }

    /// <summary>
    /// MIDI tracks as layers, the way an instrument lane's hits are: every note rendered by the track's
    /// instrument as a one-shot (its pitch with the pitch automation, its velocity and its length), then
    /// through the track's devices with their automation and pan at the note, like a sample. Equal
    /// notes share one file. A track without an instrument, or muted, is left out.
    /// </summary>
    public static List<OsuLayer> MidiLayers(ProjectSession p, OsuSettings settings, SoundNamer sounds, bool render,
                                              PluginService? plugins, List<ApplyWarning> notes, int priority, Action? step = null, ExportMutes? mutes = null) =>
        ToLayers(MidiPlaced(p, settings, sounds, render, plugins, notes, _ => priority, step, mutes, null));

    private static List<LanePlaced> MidiPlaced(ProjectSession p, OsuSettings settings, SoundNamer sounds, bool render,
                                               PluginService? plugins, List<ApplyWarning> notes, Func<string, int> priority, Action? step, ExportMutes? mutes, BusSums? sums, bool everything = false)
    {
        var all = new List<LanePlaced>();
        var groups = TrackGroups.Load(p);
        foreach (var track in MidiTracks.Read(p).Tracks)
        {
            var chain = sounds.Chains.Of(track.Lane);
            var played = MidiTracks.Played(track);
            if (played.Count == 0) continue;
            if (track.Muted && !everything || mutes?.Muted.Contains(track.Lane, StringComparer.OrdinalIgnoreCase) == true)
            {
                notes.Add(new("lane-muted", $"{track.Name} is off: {played.Count} note{(played.Count == 1 ? "" : "s")} not exported.", Note: true));
                continue;
            }
            if (chain.Instrument is not { Bypass: false } instrument || !LaneChain.Installed(instrument))
            {
                notes.Add(new("midi-no-instrument", $"{track.Name}: {(chain.Instrument is null ? "no instrument" : $"{chain.Instrument.Name} is off or not installed")}, {played.Count} note{(played.Count == 1 ? "" : "s")} not exported."));
                continue;
            }
            var slot = SlotOf(p, settings, track.Lane);
            ExportProgress.Current?.Track(track.Lane, track.Name);
            all.AddRange(Placed(p, sounds, sums, track.Lane, track.Name, slot, priority(track.Lane), groups,
                (namer, first) => MidiSounds(p, namer, track, instrument, played, render, plugins, notes, first ? step : null)));
        }
        return all;
    }

    /// <summary>
    /// A hit's volume as osu! plays it, carried by the green line at its moment (the loudest sound of a
    /// moment sets the line; quieter ones sharing it are baked relative to it): the lane's volume
    /// automation, its group's and Main's volume automation, and the three faders, as
    /// heard. The Global box is a listening level and stays out. Over 1 when the boxes are above 0 dB: a green line
    /// ends at 100 %, and osu! plays none quieter than 8 %, so the export bakes the rest into the files (LineBoost).
    /// </summary>
    public static double GreenLineVolume(ProjectSession p, AutomationFile automation, string lane, double time, IReadOnlyList<TrackGroup>? groups = null)
    {
        string? group = TrackGroups.Of(groups ?? TrackGroups.Load(p), lane)?.Key;
        return GreenLine(LaneAmplitude(p, automation, lane, time, group) * (group is null ? 1 : Fader(p, group)) * Fader(p, Playback.MainTrack.Id));
    }

    /// <summary>A head's volume box as heard: its position squared.</summary>
    internal static double Fader(ProjectSession p, string key) => (p.Refine.Levels ?? []).TryGetValue(key, out double level) ? level * level : 1;

    /// <summary>How loud a hit leaves its lane (into its group, or Main): the lane's, its group's and Main's volume automation and the lane's fader.</summary>
    /// <param name="group">The key of the lane's group (null: it is in none).</param>
    internal static double LaneAmplitude(ProjectSession p, AutomationFile automation, string lane, double time, string? group)
    {
        double automated = automation.At(lane, time).Volume / 100 * automation.At(Playback.MainTrack.Id, time).Volume / 100;
        if (group is not null) automated *= automation.At(group, time).Volume / 100;
        return Math.Clamp(automated, 0, 1) * Fader(p, lane);
    }

    /// <summary>An amplitude as a volume the export takes: osu! plays its lines in a straight line, so it is the same number.</summary>
    internal static double GreenLine(double amplitude) => Math.Round(Math.Clamp(amplitude, 0.005, OsuLayer.MaxVolume), 4);

    /// <summary>The project's saved osu! export settings.</summary>
    public static OsuSettings SettingsOf(ProjectSession p) => Load(p);
    public static string? SongsFolderOf(ProjectSession p) => SongsFolder(p, Load(p));
    public static string? SuggestedMapsetOf(ProjectSession p) => SuggestedMapset(p);
    public static SlotEntry SlotFor(ProjectSession p, OsuSettings settings, string lane) => SlotOf(p, settings, lane);

    /// <summary>How loud osu! plays a lane's slot against a hitnormal: 1 for one, a little more for the additions.</summary>
    internal static double SlotLevel(ProjectSession p, OsuSettings settings, string lane) => SlotOf(p, settings, lane).Sound.Level() / AHS.Core.Audio.OsuVolume.Normal;

    private static readonly AHS.Core.IO.FileCache<OsuSettings> Saved = new(path => AHS.Core.IO.DamagedFile.Read(path, Parse) ?? new());

    /// <summary>As <see cref="BaseMapOf(OsuSettings)"/>, by the settings as they are saved (playback asks several times a second).</summary>
    internal static string? BaseMapOf(ProjectSession p) => BaseMapOf(Saved.Get(SettingsPath(p)));

    /// <summary>The difficulty whose timing and sample sets the export goes by (null: nothing is ticked).</summary>
    internal static string? BaseMapOf(OsuSettings settings) =>
        settings.MapsetFolder is { } mapset && (settings.BaseDifficulty ?? settings.Difficulties.FirstOrDefault() ?? (settings.PreviewDifficulty ? MapsetApply.BaseOf(mapset) : null)) is { } difficulty ? Path.Combine(mapset, difficulty) : null;
}

/// <summary>
/// Names (and renders) the file each hit sounds: its sample with the lane's sample box, pitch, plug-in
/// chain (with the plug-in automation as it moves while the hit sounds), pan, and its group's and Main's devices baked in. The export and the baked playback
/// both use it, so they play the same files. A sound is named by everything that makes it different,
/// so an unchanged sound is found in the bounce cache and never rendered twice.
/// </summary>
public sealed class SoundNamer(ProjectSession p, PluginService? plugins, List<ApplyWarning> notes)
{
    private readonly ChainFile _chains = ChainEndpoints.Read(p);
    private readonly List<TrackGroup> _groups = TrackGroups.Load(p);
    private readonly RenderRules _rules = ChainEndpoints.Rules();
    private readonly string _bounces = Path.Combine(OsuEndpoints.WorkFolder(p), SampleBouncer.Folder);
    private readonly Dictionary<(string, double, double, SampleTrim?, string?), (string Path, Func<string>? Render)> _sounds = [];

    public AutomationFile Automation { get; } = AutomationEndpoints.Read(p);
    public Dictionary<string, SampleTrim> Clips { get; } = ClipEndpoints.Load(p);
    public ChainFile Chains => _chains;
    /// <summary>Only the lanes' own devices: what goes into a group's or Main's sum.</summary>
    public bool OwnOnly { get; init; }
    /// <summary>The project's copies of lane samples that still play from the mapset, read in place of them (<see cref="KeptSamples"/>).</summary>
    public IReadOnlyDictionary<string, string>? Kept { get; init; }
    /// <summary>Where the rendered sounds are kept.</summary>
    internal string Folder => _bounces;
    internal RenderRules Rules => _rules;

    /// <summary>
    /// The chain a lane's sounds go through, as playback runs them: the lane's own devices, then its
    /// group's, then Main's. Each sound is rendered alone through all of them: osu! plays every hit's
    /// file by itself. Devices that react to the sum work on a moment's sounds together instead (<see cref="BusSums"/>).
    /// </summary>
    public LaneChain ChainOf(string lane)
    {
        var own = _chains.Of(lane);
        if (OwnOnly) return own;
        var devices = own.Devices.ToList();
        if (TrackGroups.Of(_groups, lane) is { } group) devices.AddRange(_chains.Of(group.Key).Devices);
        if (!lane.Equals(Playback.MainTrack.Id, StringComparison.OrdinalIgnoreCase)) devices.AddRange(_chains.Of(Playback.MainTrack.Id).Devices);
        return devices.Count == own.Devices.Count ? own : own with { Devices = devices };
    }

    public void ReportMissing()
    {
        foreach (var (laneId, chain) in _chains.Lanes)
            foreach (var missing in chain.Missing)
                notes.Add(new("plugin-missing", $"{TrackNames.Of(p, laneId)}: exported without {missing.Name}, which is not installed ({missing.Path})."));
    }

    /// <summary>
    /// The file a hit's sound is (or will be) in, and how to render it when it is not there yet (null:
    /// the source itself, or already rendered).
    /// </summary>
    /// <param name="seconds">How long it sounds, for the automation that moves meanwhile (null: the sample's own length).</param>
    public (string Path, Func<string>? Render) Resolve(string lane, string file, AutomationValues v, SampleTrim? trim, double time, double? seconds = null)
    {
        var (chainKey, automation) = ChainKeyAt(lane, time, seconds ?? (Automates(lane) ? Length(file, trim, v.Pitch) : 0));
        string? key = Named(lane, chainKey, v.Pan);
        if (v.NeutralSound && trim is null && key is null) return (file, null);
        var id = (file, v.Pan, v.Pitch, trim, key);
        if (_sounds.TryGetValue(id, out var known)) return known;
        string path = SampleBouncer.PathFor(file, v.Pan, v.Pitch, _bounces, trim, key);
        bool there = path == file || PackedSound.Exists(path);
        if (!there && RenderAhead.Looking) RenderAhead.Want(Counted(lane), Through(lane));
        if (there && path != file) BrokenMark.Tell(path, notes, () => TrackNames.Of(p, lane));
        Func<string>? render = there ? null : key is null
            ? () => SampleBouncer.Bounce(file, v.Pan, v.Pitch, _bounces, trim)
            : () =>
            {
                var (bpm, _, beatsPerBar) = ChainEndpoints.MusicalAt(p, time);
                Func<AudioBuffer, AudioBuffer> Renderer(LaneChain chain) =>
                    ChainEndpoints.Renderer(plugins, TrackNames.Of(p, lane), chain, _rules, Path.Combine(_bounces, "tmp"), notes, automation, bpm, beatsPerBar);
                // Rendered meanwhile, for another hit.
                if (PackedSound.Exists(path)) { BrokenMark.Tell(path, notes, () => TrackNames.Of(p, lane)); return path; }
                int said = notes.Count;
                string done = PansFirst(lane, v.Pan) && Of(lane) is { Bus: { } bus } sounds
                    ? SampleBouncer.Bounce(file, v.Pan, v.Pitch, _bounces, trim, key, Renderer(sounds.Own), Renderer(bus))
                    : SampleBouncer.Bounce(file, v.Pan, v.Pitch, _bounces, trim, key, Renderer(Of(lane).Chain));
                BrokenMark.Set(path, notes.Skip(said), TrackNames.Of(p, lane));
                return done;
            };
        return _sounds[id] = (path, render);
    }

    /// <summary>The hit's sound file, rendered now if it is not in the cache yet.</summary>
    public string Render(string lane, string file, AutomationValues v, SampleTrim? trim, double time, double? seconds = null)
    {
        var (path, render) = Resolve(lane, file, v, trim, time, seconds);
        if (render is null) return path;
        string done;
        using (ExportProgress.Current?.Making(Counted(lane))) done = render();
        _sounds[(file, v.Pan, v.Pitch, trim, Named(lane, ChainKeyAt(lane, time, seconds ?? (Automates(lane) ? Length(file, trim, v.Pitch) : 0)).Key, v.Pan))] = (done, null);
        return done;
    }

    /// <summary>
    /// Whether a sound with this pan is panned between its lane's devices and the group's and Main's, as playback does it. Where
    /// those do the same to it either way, the pan comes last: such a sound keeps the name it has always had.
    /// </summary>
    private bool PansFirst(string lane, double pan) => Math.Abs(pan) >= 1e-9 && Of(lane).Bus is not null;

    /// <summary>The same for a lane's sound at a time.</summary>
    internal bool PansFirstAt(string lane, double time) =>
        PansFirst(lane, Playback.MainTrack.Combine(Automation.At(lane, time), Automation.At(Playback.MainTrack.Id, time)).Pan);

    /// <summary>The chain's name in a sound's, with where the pan comes in when that is not last.</summary>
    private string? Named(string lane, string? key, double pan) => PansFirst(lane, pan) ? $"{key}|pan{Of(lane).Own.Active.Count}" : key;

    /// <summary>A device that does the same to each side by itself, however loud it is: a pan before it is a pan after it.</summary>
    private static bool KeepsSidesApart(ChainDevice d, IEnumerable<uint> automated) => d.Path switch
    {
        NativeDevices.UtilityPath => NativeDevices.ValueOf(d.Path, d.State, 1) == 1 && NativeDevices.ValueOf(d.Path, d.State, 2) == 0 && !automated.Any(id => id is 1 or 2),
        "native:eq" or "native:filter" => true,
        _ => false,
    };

    /// <summary>What the export's progress counts a lane's sounds under.</summary>
    private string Counted(string lane) => OwnOnly ? ExportProgress.OwnKey(lane) : lane;

    /// <summary>The plug-ins a lane's sounds go through, by their files.</summary>
    internal string Through(string lane) => string.Join('|', Of(lane).Chain.Active.Where(d => !LaneChain.IsNative(d)).Select(d => d.Path));

    /// <summary>Whether the devices a lane's sounds go through have automated parameters.</summary>
    internal bool Automates(string lane) => Of(lane) is { Key: not null, Automated.Count: > 0 };

    private readonly Dictionary<string, double> _lengths = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The user's samples that were read for their length: again only when one changed.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (AHS.Core.IO.FileStamp File, double Seconds)> Read = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The whole length of a sound, seconds (0: it is not there). A rendered one's file says it exactly; others may be a little off (MP3), so they are read.</summary>
    private double WholeLength(string file)
    {
        static double Decoded(string file) { var audio = AudioFile.Read(file); return audio.Length / (double)audio.SampleRate; }
        if (!PackedSound.Exists(file)) return 0;
        if (file.StartsWith(_bounces, StringComparison.OrdinalIgnoreCase)) return SoundHeader.Of(file) is { Seconds: > 0 } header ? header.Seconds : Decoded(file);
        string at = PackedSound.FileOf(file) ?? file;
        var now = AHS.Core.IO.FileStamp.Of(at, AHS.Core.IO.AtomicFile.Version(at));
        if (Read.TryGetValue(file, out var known) && known.File == now) return known.Seconds;
        double seconds = Decoded(file);
        Read[file] = (now, seconds);
        return seconds;
    }

    /// <summary>How long a sample sounds with its box and pitch, seconds (0: it is not there).</summary>
    internal double Length(string file, SampleTrim? trim = null, double pitch = 0)
    {
        if (!_lengths.TryGetValue(file, out double whole))
        {
            try { whole = WholeLength(file); }
            // A rendered one that is damaged is made again.
            catch (InvalidDataException) when (file.StartsWith(_bounces, StringComparison.OrdinalIgnoreCase)) { throw; }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or FormatException) { whole = 0; }
            if (whole > 0) _lengths[file] = whole;
        }
        double end = trim is { EndMs: > 0 } ? Math.Min(whole, trim.EndMs / 1000) : whole;
        return Math.Round(Math.Max(0, end - (trim?.StartMs ?? 0) / 1000) / Math.Pow(2, pitch / 12), 2);
    }

    /// <summary>What does not change from hit to hit on a lane: its devices all the way through, their cache name, and whose automated parameters count.</summary>
    /// <param name="Own">Its own devices.</param>
    /// <param name="Bus">Its group's and Main's, when it matters to them how a sound is panned (null: it does not, or there are none).</param>
    /// <param name="Rings">How long its built-in reverbs ring on after a sound, seconds.</param>
    private sealed record LaneSounds(LaneChain Chain, LaneChain Own, LaneChain? Bus, string? Key, bool Plugins, List<(string Owner, HashSet<string> Active)> Automated, double Rings);
    private readonly Dictionary<string, LaneSounds> _lanes = new(StringComparer.OrdinalIgnoreCase);

    private LaneSounds Of(string lane)
    {
        if (_lanes.TryGetValue(lane, out var known)) return known;
        var chain = ChainOf(lane);
        // The lane's own devices' curves, its group's (the group's devices run on each of its sounds) and Main's.
        var owners = new List<string> { lane };
        if (!OwnOnly && TrackGroups.Of(_groups, lane) is { } group) owners.Add(group.Key);
        if (!OwnOnly && !lane.Equals(Playback.MainTrack.Id, StringComparison.OrdinalIgnoreCase)) owners.Add(Playback.MainTrack.Id);
        var automated = owners.Where(Automation.Devices.ContainsKey).Select(o => (o, _chains.Of(o).Active.Select(d => d.Id).ToHashSet())).Where(x => x.Item2.Count > 0).ToList();
        double rings = Math.Min(_rules.CapSeconds, chain.Active.Sum(d => BuiltInEffect.Of(d.Path)?.Rings(d.State, -_rules.ThresholdDb, AutomatedOf(d.Id)) ?? 0));
        var own = _chains.Of(lane);
        var bus = chain with { Devices = [.. chain.Devices.Skip(own.Devices.Count)] };
        return _lanes[lane] = new(chain, own, bus.Active.All(d => KeepsSidesApart(d, AutomatedOf(d.Id))) ? null : bus, chain.Key(_rules), chain.Active.Any(d => !LaneChain.IsNative(d)), automated, rings);

        IEnumerable<uint> AutomatedOf(string device) => automated.SelectMany(x => Automation.Devices[x.o].Keys)
            .Where(key => key.StartsWith(device + ":", StringComparison.Ordinal)).Select(key => uint.TryParse(key[(device.Length + 1)..], out uint id) ? id : uint.MaxValue);
    }

    /// <summary>How long the built-in reverbs a lane's sounds go through ring on, seconds.</summary>
    internal double Rings(string lane) => Of(lane).Rings;

    /// <summary>
    /// The lane's chain key for a sound at a time (null: no active device), with the automated parameters of the
    /// devices it goes through while it sounds and rings on.
    /// </summary>
    internal (string? Key, List<DeviceMotion> Automation) ChainKeyAt(string lane, double time, double seconds)
    {
        var sounds = Of(lane);
        if (sounds.Key is null) return (null, []);
        var automation = new List<DeviceMotion>();
        foreach (var (owner, active) in sounds.Automated)
            foreach (var motion in Automation.DeviceMotionAt(owner, time, seconds > 0 ? seconds + sounds.Rings : 0))
                if (active.Contains(motion.Key[..Math.Max(0, motion.Key.IndexOf(':'))])) automation.Add(motion);
        // A chain with plug-ins renders at the song's tempo there and in its time signature (tempo-synced delays and LFOs follow them).
        var (bpm, _, beatsPerBar) = ChainEndpoints.MusicalAt(p, time);
        string tempo = sounds.Plugins ? FormattableString.Invariant($"|t{bpm}") + (beatsPerBar == 4 ? "" : $"/{beatsPerBar}") : "";
        string start = automation.Count == 0 ? "" : "|s" + string.Join(';', automation.Select(m => FormattableString.Invariant($"{m.Key}={m.Start}")));
        var moving = automation.Where(m => m.Moves.Count > 0).ToList();
        string moves = moving.Count == 0 ? "" : "|r" + string.Join(';', moving.Select(m => $"{m.Key}=" + string.Join(',', m.Moves.Select(x => FormattableString.Invariant($"{x.Seconds}:{x.Value}")))));
        return (sounds.Key + tempo + start + moves, automation);
    }
}
