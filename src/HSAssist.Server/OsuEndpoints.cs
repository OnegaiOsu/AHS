using HSAssist.Core.Drums;
using System.Text.Json;
using HSAssist.Core.Automation;
using HSAssist.Core.Refinement;
using HSAssist.Osu;
using HSAssist.Plugins;

namespace HSAssist.Server;

/// <summary>
/// The osu! export screen's API: the project's lanes as osu! layers, the mapset and its
/// difficulties, a dry run on copies, then a write with a backup, and restoring a backup.
/// Nothing touches a mapset until <c>POST /api/osu/write</c>, which only writes the last dry run.
/// </summary>
public static class OsuEndpoints
{
    /// <summary>A lane's osu! target: the sample set and slot it plays as.</summary>
    public sealed record SlotEntry(OsuSampleSet Set, OsuHitsound Sound);

    /// <summary>The project's export settings, saved in its folder as osu/settings.json.</summary>
    public sealed record OsuSettings
    {
        public string? SongsFolder { get; init; }
        public string? MapsetFolder { get; init; }
        public List<string> Difficulties { get; init; } = [];
        public string? BaseDifficulty { get; init; }
        public CopyMode Mode { get; init; } = CopyMode.Smart;
        public bool HitsOnNoObject { get; init; }
        /// <summary>Volume levels per lane from hit velocity (0: every hit at full volume, which costs the fewest files).</summary>
        public int VelocitySteps { get; init; }
        public Dictionary<string, SlotEntry> Slots { get; init; } = [];
        /// <summary>A moment with no hitnormal hit never plays another moment's hitnormal file (the skin's plays): see StandardExportOptions.StrictHitnormals.</summary>
        public bool StrictHitnormals { get; init; } = true;
        /// <summary>Also write the preview difficulty (one object per sound, its own hsa- files) into the mapset.</summary>
        public bool PreviewDifficulty { get; init; }
        /// <summary>How the hitsound files are written (WAV rate and mono, or MP3).</summary>
        public SampleFormat Format { get; init; } = SampleFormat.Default;
        /// <summary>Slider ends with no hit are muted.</summary>
        public bool MuteSliderEnds { get; init; }
        /// <summary>How far a quieter sound sharing a moment may be from the loudest (osu! volume) before its level is baked into its file.</summary>
        public double VolumeTolerance { get; init; } = 0.1;
        /// <summary>Hitsound files whose first peak is later than 5 ms are trimmed.</summary>
        public bool TrimLatePeaks { get; init; } = true;
    }

    // The feature doc's example slot table, extended to every lane type.
    private static readonly Dictionary<string, SlotEntry> DefaultSlots = new(StringComparer.OrdinalIgnoreCase)
    {
        ["kick"] = new(OsuSampleSet.Drum, OsuHitsound.Normal),
        ["snare"] = new(OsuSampleSet.Normal, OsuHitsound.Clap),
        ["clap"] = new(OsuSampleSet.Normal, OsuHitsound.Clap),
        ["hat"] = new(OsuSampleSet.Soft, OsuHitsound.Whistle),
        ["openhat"] = new(OsuSampleSet.Soft, OsuHitsound.Finish),
        ["tom"] = new(OsuSampleSet.Drum, OsuHitsound.Whistle),
        ["crash"] = new(OsuSampleSet.Soft, OsuHitsound.Finish),
        ["ride"] = new(OsuSampleSet.Soft, OsuHitsound.Whistle),
        ["perc"] = new(OsuSampleSet.Normal, OsuHitsound.Whistle),
    };

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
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
    public static (ApplyPlan Plan, List<OsuLayer> Layers) DryRun(ProjectSession p, PluginService plugins,
                                                                  IProgress<double>? progress = null, CancellationToken cancel = default)
    {
        var settings = Load(p);
        plugins.SyncOpenEditors(p.OutDir).GetAwaiter().GetResult();     // what open plug-in windows show now
        var renderNotes = new List<ApplyWarning>();
        // Progress: the sounds rendered (most of the time), then the export on the copies.
        int total = Math.Max(1, p.Hits.Count(h => !h.Silent) + MidiTracks.Load(p).Tracks.Where(t => !t.Muted).Sum(t => MidiTracks.Played(t).Count)), done = 0;
        void Step()
        {
            cancel.ThrowIfCancellationRequested();
            if (++done % 8 == 0) progress?.Report(0.85 * Math.Min(1, done / (double)total));
        }
        var layers = Layers(p, settings, true, plugins, renderNotes, Step);
        progress?.Report(0.9);
        if (layers.Count == 0) throw new InvalidOperationException("No hits with a sample to export.");
        if (settings.MapsetFolder is null) throw new InvalidOperationException("Pick a mapset first.");
        var plan = MapsetApply.Plan(layers, new ApplyOptions
        {
            MapsetFolder = settings.MapsetFolder,
            Difficulties = settings.Difficulties,
            BaseDifficulty = settings.BaseDifficulty,
            WorkFolder = WorkFolder(p),
            Mode = settings.Mode,
            HitsOnNoObject = settings.HitsOnNoObject,
            StrictHitnormals = settings.StrictHitnormals,
            PreviewDifficulty = settings.PreviewDifficulty,
            Format = settings.Format,
            MuteSliderEnds = settings.MuteSliderEnds,
            VolumeTolerance = settings.VolumeTolerance,
            TrimLatePeaks = settings.TrimLatePeaks,
        });
        if (renderNotes.Count > 0) plan = plan with { Warnings = [.. renderNotes.Distinct(), .. plan.Warnings] };
        progress?.Report(1);
        lock (Gate) LastPlans[p.OutDir] = plan;
        return (plan, layers);
    }

    /// <summary>Writes the last dry run into the mapset (backing up every file it replaces or removes).</summary>
    public static WriteResult Write(ProjectSession p)
    {
        ApplyPlan? plan;
        lock (Gate) LastPlans.Remove(p.OutDir, out plan);
        if (plan is null) throw new InvalidOperationException("Run a dry run first; only what it showed is written.");
        return MapsetApply.Write(plan);
    }

    /// <summary>The project's export settings (saved; a saved dry run no longer matches and is dropped).</summary>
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

    private static string SettingsPath(ProjectSession p) => Path.Combine(WorkFolder(p), "settings.json");

    private static OsuSettings Load(ProjectSession p)
    {
        string path = SettingsPath(p);
        var settings = File.Exists(path) ? JsonSerializer.Deserialize<OsuSettings>(File.ReadAllText(path), Json) ?? new() : new();
        if (settings.MapsetFolder is null && SuggestedMapset(p) is { } suggested)
            settings = settings with { MapsetFolder = suggested };
        return settings;
    }

    private static void Save(ProjectSession p, OsuSettings settings)
    {
        Directory.CreateDirectory(WorkFolder(p));
        File.WriteAllText(SettingsPath(p), JsonSerializer.Serialize(settings, Json));
    }

    /// <summary>The mapset the song was imported from, when it came from an osu! mapset.</summary>
    private static string? SuggestedMapset(ProjectSession p)
    {
        string? folder = p.Refine.SourcePath is { } source ? Path.GetDirectoryName(source) : null;
        return folder is not null && Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*.osu").Any() ? folder : null;
    }

    private static string? SongsFolder(ProjectSession p, OsuSettings settings)
    {
        if (settings.SongsFolder is { } own && Directory.Exists(own)) return own;
        if (AppSettings.Load().OsuSongsFolder is { } global && Directory.Exists(global)) return global;
        if (SuggestedMapset(p) is { } mapset) return Path.GetDirectoryName(mapset);
        string local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "osu!", "Songs");
        return Directory.Exists(local) ? local : null;
    }

    private static SlotEntry SlotOf(ProjectSession p, OsuSettings settings, string lane) =>
        settings.Slots.TryGetValue(lane, out var own) ? own
        : lane.StartsWith("midi:", StringComparison.Ordinal) ? DefaultSlots["perc"]       // a MIDI track has no lane type
        : DefaultSlots.TryGetValue(p.TypeOf(lane), out var slot) ? slot
        : DefaultSlots["perc"];

    /// <summary>
    /// The project's hits as layers: one per lane, sound and volume. A hit's sound is its sample
    /// with the lane's pan and pitch automation at the hit baked in (bounced when
    /// <paramref name="render"/>, else only named, for the budget meter); its volume is the lane's
    /// volume automation times the velocity step. Lane order is priority.
    /// </summary>
    internal static List<OsuLayer> Layers(ProjectSession p, OsuSettings settings, bool render = true,
                                                                  PluginService? plugins = null, List<ApplyWarning>? notes = null, Action? step = null)
    {
        notes ??= [];
        var sounds = new SoundNamer(p, plugins, notes);
        sounds.ReportMissing();
        sounds.ReportBaking();
        var order = p.Instruments.ToList();
        var automation = sounds.Automation;
        var clips = sounds.Clips;
        var hits = p.Hits.Where(h => !h.Silent).ToList();
        var layers = new List<OsuLayer>();
        var laneFiles = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<string> FilesOf(string id) => laneFiles.TryGetValue(id, out var f) ? f : laneFiles[id] = p.LaneSamples(id).Files;
        string SoundOf(string lane, string file, AutomationValues v, SampleTrim? trim, double time) =>
            render ? sounds.Render(lane, file, v, trim, time) : sounds.Resolve(lane, file, v, trim, time).Path;
        foreach (var lane in hits.GroupBy(h => h.Instrument ?? LaneTypes.SampleLaneOf(h.Lane), StringComparer.OrdinalIgnoreCase))
        {
            var slot = SlotOf(p, settings, lane.Key);
            var trim = clips.GetValueOrDefault(lane.Key);
            // An instrument lane plays its note (one rendered one-shot) on every hit, whatever the hit's own sample.
            string? noteFile = ChainEndpoints.NoteFile(p, plugins, lane.Key, render, notes);
            int priority = order.FindIndex(id => id.Equals(lane.Key, StringComparison.OrdinalIgnoreCase));
            var placed = lane.SelectMany(h =>
                {
                    step?.Invoke();
                    var values = automation.At(lane.Key, h.OutputTime);
                    double volume = GreenLineVolume(p, automation, lane.Key, h.OutputTime, Step(h.Velocity, settings.VelocitySteps), notes);
                    double ms = p.Timing?.ToOsuMs(h.OutputTime) ?? h.OutputTime * 1000;
                    return (noteFile is not null ? [noteFile] : MixRenderer.SamplesFor(h, lane.Key, FilesOf)).Select(file => (File: SoundOf(lane.Key, file, values, trim, h.OutputTime), Volume: volume, Ms: ms));
                })
                .GroupBy(x => (x.File, x.Volume));
            foreach (var group in placed.OrderBy(g => g.Key.File).ThenByDescending(g => g.Key.Volume))
                layers.Add(new OsuLayer($"{lane.Key} {Path.GetFileNameWithoutExtension(group.Key.File)}", slot.Set, slot.Sound,
                    group.Key.File, group.Select(x => x.Ms).OrderBy(t => t).ToList())
                {
                    Priority = priority < 0 ? order.Count : priority,
                    Volume = group.Key.Volume,
                });
        }
        layers.AddRange(MidiLayers(p, settings, sounds, render, plugins, notes, order.Count, step));
        return layers;
    }

    /// <summary>
    /// MIDI tracks as layers, the way an instrument lane's hits are: every note rendered by the track's
    /// instrument as a one-shot (its pitch with the pitch automation, its velocity and its length), then
    /// through the track's devices with their automation and pan at the note, like a sample. Equal
    /// notes share one file. A track without an instrument, or muted, is left out.
    /// </summary>
    public static List<OsuLayer> MidiLayers(ProjectSession p, OsuSettings settings, SoundNamer sounds, bool render,
                                              PluginService? plugins, List<ApplyWarning> notes, int priority, Action? step = null)
    {
        var layers = new List<OsuLayer>();
        foreach (var track in MidiTracks.Load(p).Tracks)
        {
            var chain = sounds.Chains.Of(track.Lane);
            var played = MidiTracks.Played(track);
            if (track.Muted || played.Count == 0) continue;
            if (chain.Instrument is not { Bypass: false } instrument || !LaneChain.Installed(instrument))
            {
                notes.Add(new("midi-no-instrument", $"{track.Name}: {(chain.Instrument is null ? "no instrument" : $"{chain.Instrument.Name} is off or not installed")}, so its {played.Count} notes are not exported."));
                continue;
            }
            var slot = SlotOf(p, settings, track.Lane);
            var placed = played.Select(n =>
            {
                step?.Invoke();
                var values = sounds.Automation.At(track.Lane, n.Time);
                int pitch = Math.Clamp(n.Pitch + (int)Math.Round(values.Pitch), 0, 127);
                // The instrument's own automated parameters at the note, rendered into it.
                var own = sounds.Automation.DeviceValuesAt(track.Lane, n.Time)
                    .Where(kv => kv.Key.Split(':') is [var device, var id] && device == instrument.Id && uint.TryParse(id, out _))
                    .ToDictionary(kv => uint.Parse(kv.Key.Split(':')[1]), kv => kv.Value);
                string file = ChainEndpoints.MidiNoteFile(p, plugins, chain, instrument, pitch, n.Velocity, n.Length, render, notes, own);
                var flat = values with { Pitch = 0 };                       // the pitch is the note's
                string sound = render ? sounds.Render(track.Lane, file, flat, null, n.Time) : sounds.Resolve(track.Lane, file, flat, null, n.Time).Path;
                double volume = GreenLineVolume(p, sounds.Automation, track.Lane, n.Time, 1, notes);
                double ms = p.Timing?.ToOsuMs(n.Time) ?? n.Time * 1000;
                return (File: sound, Volume: volume, Ms: ms);
            }).GroupBy(x => (x.File, x.Volume));
            foreach (var group in placed.OrderBy(g => g.Key.File).ThenByDescending(g => g.Key.Volume))
                layers.Add(new OsuLayer($"{track.Name} {Path.GetFileNameWithoutExtension(group.Key.File)}", slot.Set, slot.Sound,
                    group.Key.File, group.Select(x => x.Ms).OrderBy(t => t).ToList())
                {
                    Priority = priority,
                    Volume = group.Key.Volume,
                });
        }
        return layers;
    }

    /// <summary>
    /// A hit's volume as osu! plays it, carried by the green line at its moment (the loudest sound of a
    /// moment sets the line; quieter ones sharing it are baked relative to it): the lane's volume
    /// automation, Main's volume automation, the velocity step, and the lane's and Main's faders, as
    /// heard. The Global box is a listening level and stays out. A green line cannot go over 100 %:
    /// louder is capped there (noted), and 5 % is osu!'s floor.
    /// </summary>
    public static double GreenLineVolume(ProjectSession p, AutomationFile automation, string lane, double time, double velocityStep, List<ApplyWarning> notes)
    {
        double automated = automation.At(lane, time).Volume / 100 * automation.At(Playback.MainTrack.Id, time).Volume / 100 * velocityStep;
        var levels = p.Refine.Levels ?? [];
        double Fader(string key) => levels.TryGetValue(key, out double level) ? level * level : 1;      // a head's box: position squared, as heard
        double group = TrackGroups.Of(TrackGroups.Load(p), lane) is { } g ? Fader(g.Key) : 1;      // its group's box, as heard
        double amplitude = Mapping_Tools.Core.Audio.AudioVolume.ToAmplitude(Math.Clamp(automated, 0, 1)) * Fader(lane) * Fader(Playback.MainTrack.Id) * group;
        double volume = Mapping_Tools.Core.Audio.AudioVolume.FromAmplitude(amplitude);
        if (volume > 1.0001 && !notes.Any(n => n.Code == "volume-over" && n.Text.StartsWith(lane + ":")))
            notes.Add(new("volume-over", $"{lane}: louder than osu!'s 100 % green line (its box or Main's is above 0 dB); exported at 100 %."));
        return Math.Round(Math.Clamp(volume, 0.005, 1), 4);      // below 5 %: the export bakes the rest (StandardExport.BelowTheFloor)
    }

    /// <summary>The project's saved osu! export settings.</summary>
    public static OsuSettings SettingsOf(ProjectSession p) => Load(p);
    public static string? SongsFolderOf(ProjectSession p) => SongsFolder(p, Load(p));
    public static string? SuggestedMapsetOf(ProjectSession p) => SuggestedMapset(p);
    public static SlotEntry SlotFor(ProjectSession p, OsuSettings settings, string lane) => SlotOf(p, settings, lane);

    private static double Step(double velocity, int steps) =>
        steps <= 0 ? 1 : Math.Clamp(Math.Ceiling(Math.Clamp(velocity, 0, 1) * steps - 1e-9) / steps, 1.0 / steps, 1);

}

/// <summary>
/// Names (and renders) the file each hit sounds: its sample with the lane's sample box, pitch, plug-in
/// chain (with the plug-in automation at the hit) and pan baked in. The export and the baked playback
/// both use it, so they play the same files. A sound is named by everything that makes it different,
/// so an unchanged sound is found in the bounce cache and never rendered twice.
/// </summary>
public sealed class SoundNamer(ProjectSession p, PluginService? plugins, List<ApplyWarning> notes)
{
    private readonly ChainFile _chains = ChainEndpoints.Load(p);
    private readonly List<TrackGroup> _groups = TrackGroups.Load(p);
    private readonly RenderRules _rules = ChainEndpoints.Rules();
    private readonly string _bounces = Path.Combine(OsuEndpoints.WorkFolder(p), "bounce");
    private readonly Dictionary<(string, double, double, SampleTrim?, string?), (string Path, Func<string>? Render)> _sounds = [];

    public AutomationFile Automation { get; } = AutomationFile.Load(Path.Combine(p.OutDir, AutomationFile.DefaultName));
    public Dictionary<string, SampleTrim> Clips { get; } = ClipEndpoints.Load(p);
    public ChainFile Chains => _chains;

    /// <summary>
    /// The chain a lane's sounds go through, as playback runs them: the lane's own devices, then its
    /// group's, then Main's. Each sound is rendered alone through all of them: osu! plays every hit's
    /// file by itself, so a group's or Main's devices never see the tracks summed.
    /// </summary>
    public LaneChain ChainOf(string lane)
    {
        var own = _chains.Of(lane);
        var devices = own.Devices.ToList();
        if (TrackGroups.Of(_groups, lane) is { } group) devices.AddRange(_chains.Of(group.Key).Devices);
        if (!lane.Equals(Playback.MainTrack.Id, StringComparison.OrdinalIgnoreCase)) devices.AddRange(_chains.Of(Playback.MainTrack.Id).Devices);
        return devices.Count == own.Devices.Count ? own : own with { Devices = devices };
    }

    /// <summary>
    /// What the export cannot do the way playback does: devices of a group or Main run on each sound by
    /// itself. Reverb, EQ and saturation come out the same; anything that reacts to the whole mix does not.
    /// </summary>
    public void ReportBaking()
    {
        void Report(string where, LaneChain chain)
        {
            if (chain.Active.Count == 0) return;
            notes.Add(new("bake-approx", $"{where}: {string.Join(", ", chain.Active.Select(d => d.Name))} run on each exported sound by itself (osu! plays every sound's file alone). Reverb, EQ and saturation come out as in playback; compressors, limiters and anything that reacts to the whole mix will not."));
        }
        Report("Main", _chains.Of(Playback.MainTrack.Id));
        foreach (var group in _groups) Report($"The group \"{group.Name}\"", _chains.Of(group.Key));
    }

    public void ReportMissing()
    {
        foreach (var (laneId, chain) in _chains.Lanes)
            foreach (var missing in chain.Missing)
                notes.Add(new("plugin-missing", $"{laneId}: {missing.Name} is not installed on this computer ({missing.Path}); {(laneId.StartsWith("group:", StringComparison.Ordinal) ? "the group's tracks are" : laneId == Playback.MainTrack.Id ? "every lane is" : "the lane is")} exported without it."));
    }

    /// <summary>
    /// The file a hit's sound is (or will be) in, and how to render it when it is not there yet (null:
    /// the source itself, or already rendered).
    /// </summary>
    public (string Path, Func<string>? Render) Resolve(string lane, string file, AutomationValues v, SampleTrim? trim, double time)
    {
        var chain = ChainOf(lane);
        var (key, deviceValues) = ChainKeyAt(lane, time);
        if (v.NeutralSound && trim is null && key is null) return (file, null);
        var id = (file, v.Pan, v.Pitch, trim, key);
        if (_sounds.TryGetValue(id, out var known)) return known;
        string path = SampleBouncer.PathFor(file, v.Pan, v.Pitch, _bounces, trim, key);
        Func<string>? render = path == file || File.Exists(path) ? null : key is null
            ? () => SampleBouncer.Bounce(file, v.Pan, v.Pitch, _bounces, trim)
            : () =>
            {
                if (plugins is null) throw new InvalidOperationException("The plug-in host is needed to render this lane's chain.");
                var renderer = ChainEndpoints.Renderer(plugins, lane, chain, _rules, Path.Combine(_bounces, "tmp"), notes, deviceValues);
                return SampleBouncer.Bounce(file, v.Pan, v.Pitch, _bounces, trim, key, renderer);
            };
        return _sounds[id] = (path, render);
    }

    /// <summary>The hit's sound file, rendered now if it is not in the cache yet.</summary>
    public string Render(string lane, string file, AutomationValues v, SampleTrim? trim, double time)
    {
        var (path, render) = Resolve(lane, file, v, trim, time);
        if (render is null) return path;
        string done = render();
        _sounds[(file, v.Pan, v.Pitch, trim, ChainKeyAt(lane, time).Key)] = (done, null);
        return done;
    }

    /// <summary>
    /// The lane's chain key at a time (null: no active device), with the plug-in automation values at
    /// that time for the lane's active plug-ins.
    /// </summary>
    private (string? Key, List<KeyValuePair<string, double>> DeviceValues) ChainKeyAt(string lane, double time)
    {
        var chain = ChainOf(lane);
        var activeIds = chain.Active.Select(d => d.Id).ToHashSet();       // plug-ins and built-ins
        var mainIds = _chains.Of(Playback.MainTrack.Id).Active.Select(d => d.Id).ToHashSet();
        var deviceValues = Automation.DeviceValuesAt(lane, time).Where(kv => activeIds.Contains(kv.Key.Split(':')[0]))
            .Concat(lane.Equals(Playback.MainTrack.Id, StringComparison.OrdinalIgnoreCase) ? [] : Automation.DeviceValuesAt(Playback.MainTrack.Id, time).Where(kv => mainIds.Contains(kv.Key.Split(':')[0]))).ToList();
        string? key = chain.Key(_rules) is { } chainKey
            ? deviceValues.Count == 0 ? chainKey : chainKey + "|s" + string.Join(';', deviceValues.Select(kv => FormattableString.Invariant($"{kv.Key}={kv.Value}")))
            : null;
        return (key, deviceValues);
    }
}
