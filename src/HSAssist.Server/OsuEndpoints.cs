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

    /// <summary>The lanes switched off (a group's members when the group is), and whether some track is soloed (a way of listening: the export ignores it, and says so).</summary>
    public sealed record ExportMutes(IReadOnlyCollection<string> Muted, bool Soloed);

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
    /// <param name="mutes">Tracks and groups switched off: left out of the export, as they are not heard.</param>
    public static (ApplyPlan Plan, List<OsuLayer> Layers) DryRun(ProjectSession p, PluginService plugins,
                                                                  IProgress<double>? progress = null, CancellationToken cancel = default, ExportMutes? mutes = null)
    {
        var settings = Load(p);
        plugins.SyncOpenEditors(p.OutDir).GetAwaiter().GetResult();     // what open plug-in windows show now
        var renderNotes = new List<ApplyWarning>();
        // Progress: the sounds rendered (most of the time), then the export on the copies.
        int total = Math.Max(1, p.Hits.Count(h => !h.Silent) + MidiTracks.Read(p).Tracks.Where(t => !t.Muted).Sum(t => MidiTracks.Played(t).Count)), done = 0;
        void Step()
        {
            cancel.ThrowIfCancellationRequested();
            if (++done % 8 == 0) progress?.Report(0.85 * Math.Min(1, done / (double)total));
        }
        var layers = Layers(p, settings, true, plugins, renderNotes, Step, mutes);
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
        }, share => progress?.Report(0.9 + 0.1 * share), cancel);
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
        var settings = File.Exists(path) ? JsonSerializer.Deserialize<OsuSettings>(HSAssist.Core.IO.AtomicFile.ReadAllText(path), Json) ?? new() : new();
        if (settings.MapsetFolder is null && SuggestedMapset(p) is { } suggested)
            settings = settings with { MapsetFolder = suggested };
        return settings;
    }

    private static void Save(ProjectSession p, OsuSettings settings)
    {
        Directory.CreateDirectory(WorkFolder(p));
        HSAssist.Core.IO.AtomicFile.WriteAllText(SettingsPath(p), JsonSerializer.Serialize(settings, Json));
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
                                                                  PluginService? plugins = null, List<ApplyWarning>? notes = null, Action? step = null, ExportMutes? mutes = null)
    {
        notes ??= [];
        var sounds = new SoundNamer(p, plugins, notes);
        sounds.ReportMissing();
        sounds.ReportBaking();
        var order = p.Instruments.ToList();
        var groups = TrackGroups.Load(p);
        var layers = new List<OsuLayer>();
        if (mutes is { Soloed: true })
            notes.Add(new("solo-ignored", "A track is soloed: solo is only for listening, so every track that is switched on is exported."));
        foreach (var lane in p.Hits.Where(h => !h.Silent).GroupBy(h => h.Instrument ?? LaneTypes.SampleLaneOf(h.Lane), StringComparer.OrdinalIgnoreCase))
        {
            if (mutes?.Muted.Contains(lane.Key, StringComparer.OrdinalIgnoreCase) == true)
            {
                notes.Add(new("lane-muted", $"{lane.Key} is switched off, so its {lane.Count()} hits are not exported."));
                continue;
            }
            var slot = SlotOf(p, settings, lane.Key);
            int priority = order.FindIndex(id => id.Equals(lane.Key, StringComparison.OrdinalIgnoreCase));
            var placed = DrumSounds(p, settings, sounds, lane.Key, lane, render, plugins, notes, step)
                .Select(x => (x.File, Volume: GreenLineVolume(p, sounds.Automation, lane.Key, x.Time, x.Step, groups), Ms: p.Timing?.ToOsuMs(x.Time) ?? x.Time * 1000))
                .GroupBy(x => (x.File, x.Volume));
            foreach (var group in placed.OrderBy(g => g.Key.File).ThenByDescending(g => g.Key.Volume))
                layers.Add(new OsuLayer($"{lane.Key} {Path.GetFileNameWithoutExtension(group.Key.File)}", slot.Set, slot.Sound,
                    group.Key.File, group.Select(x => x.Ms).OrderBy(t => t).ToList())
                {
                    Priority = priority < 0 ? order.Count : priority,
                    Volume = group.Key.Volume,
                });
        }
        layers.AddRange(MidiLayers(p, settings, sounds, render, plugins, notes, order.Count, step, mutes));
        return layers;
    }

    /// <summary>A sound as the export places it: its file, when, and its velocity step.</summary>
    internal readonly record struct PlacedSound(string File, double Time, double Step);

    /// <summary>
    /// A drum lane's hits as sounds (one for each of its samples), with the lane's and Main's pan and pitch automation,
    /// the lane's, its group's and Main's devices baked in.
    /// </summary>
    internal static IEnumerable<PlacedSound> DrumSounds(ProjectSession p, OsuSettings settings, SoundNamer sounds, string lane, IEnumerable<DrumHit> hits, bool render,
                                                        PluginService? plugins, List<ApplyWarning> notes, Action? step = null)
    {
        var automation = sounds.Automation;
        var files = p.LaneSamples(lane).Files;
        // An instrument lane plays its note (one rendered one-shot) on every hit, whatever the hit's own sample;
        // with its instrument's parameters automated, the note at each hit carries the values there. The sample box
        // is the sample's, so it does not cut the instrument's note (playback never did).
        string? noteFile = ChainEndpoints.NoteFile(p, plugins, lane, render, notes);
        bool instrumentAutomated = noteFile is not null && ChainEndpoints.NoteAutomated(automation, sounds.Chains, lane);
        var trim = noteFile is null ? sounds.Clips.GetValueOrDefault(lane) : null;
        foreach (var h in hits)
        {
            step?.Invoke();
            double time = h.OutputTime;
            var values = Playback.MainTrack.Combine(automation.At(lane, time), automation.At(Playback.MainTrack.Id, time));
            string? note = instrumentAutomated ? ChainEndpoints.NoteFile(p, plugins, lane, render, notes, time, automation) : noteFile;
            foreach (string file in note is not null ? [note] : MixRenderer.SamplesFor(h, lane, _ => files))
                yield return new(render ? sounds.Render(lane, file, values, trim, time) : sounds.Resolve(lane, file, values, trim, time).Path, time, Step(h.Velocity, settings.VelocitySteps));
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
            string file = ChainEndpoints.MidiNoteFile(p, plugins, chain, instrument, pitch, n.Velocity, n.Length, render, notes, own, n.Time, ramps);
            if (cuts is not null && order.Skip(i + 1).FirstOrDefault(x => x.Time - n.Time > NoteCut.Together) is { } next) file = cuts.Cut(file, next.Time - n.Time, render);
            var flat = values with { Pitch = 0 };                       // the pitch is the note's
            yield return new(render ? sounds.Render(track.Lane, file, flat, null, n.Time) : sounds.Resolve(track.Lane, file, flat, null, n.Time).Path, n.Time, 1);
        }
    }

    /// <summary>
    /// MIDI tracks as layers, the way an instrument lane's hits are: every note rendered by the track's
    /// instrument as a one-shot (its pitch with the pitch automation, its velocity and its length), then
    /// through the track's devices with their automation and pan at the note, like a sample. Equal
    /// notes share one file. A track without an instrument, or muted, is left out.
    /// </summary>
    public static List<OsuLayer> MidiLayers(ProjectSession p, OsuSettings settings, SoundNamer sounds, bool render,
                                              PluginService? plugins, List<ApplyWarning> notes, int priority, Action? step = null, ExportMutes? mutes = null)
    {
        var layers = new List<OsuLayer>();
        var groups = TrackGroups.Load(p);
        foreach (var track in MidiTracks.Read(p).Tracks)
        {
            var chain = sounds.Chains.Of(track.Lane);
            var played = MidiTracks.Played(track);
            if (played.Count == 0) continue;
            if (track.Muted || mutes?.Muted.Contains(track.Lane, StringComparer.OrdinalIgnoreCase) == true)
            {
                notes.Add(new("lane-muted", $"{track.Name} is switched off, so its {played.Count} notes are not exported."));
                continue;
            }
            if (chain.Instrument is not { Bypass: false } instrument || !LaneChain.Installed(instrument))
            {
                notes.Add(new("midi-no-instrument", $"{track.Name}: {(chain.Instrument is null ? "no instrument" : $"{chain.Instrument.Name} is off or not installed")}, so its {played.Count} notes are not exported."));
                continue;
            }
            var slot = SlotOf(p, settings, track.Lane);
            var placed = MidiSounds(p, sounds, track, instrument, played, render, plugins, notes, step)
                .Select(x => (x.File, Volume: GreenLineVolume(p, sounds.Automation, track.Lane, x.Time, x.Step, groups), Ms: p.Timing?.ToOsuMs(x.Time) ?? x.Time * 1000))
                .GroupBy(x => (x.File, x.Volume));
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
    /// heard. The Global box is a listening level and stays out. Over 1 when the boxes are above 0 dB: a green line
    /// ends at 100 %, so the export bakes the rest into the files (StandardExport.AboveTheCeiling); 5 % is osu!'s floor.
    /// </summary>
    public static double GreenLineVolume(ProjectSession p, AutomationFile automation, string lane, double time, double velocityStep, IReadOnlyList<TrackGroup>? groups = null)
    {
        double automated = automation.At(lane, time).Volume / 100 * automation.At(Playback.MainTrack.Id, time).Volume / 100 * velocityStep;
        var levels = p.Refine.Levels ?? [];
        double Fader(string key) => levels.TryGetValue(key, out double level) ? level * level : 1;      // a head's box: position squared, as heard
        double group = TrackGroups.Of(groups ?? TrackGroups.Load(p), lane) is { } g ? Fader(g.Key) : 1;      // its group's box, as heard
        double amplitude = Mapping_Tools.Core.Audio.AudioVolume.ToAmplitude(Math.Clamp(automated, 0, 1)) * Fader(lane) * Fader(Playback.MainTrack.Id) * group;
        double volume = Mapping_Tools.Core.Audio.AudioVolume.FromAmplitude(amplitude);
        return Math.Round(Math.Clamp(volume, 0.005, OsuLayer.MaxVolume), 4);      // below 5 %: the export bakes the rest (StandardExport.BelowTheFloor)
    }

    /// <summary>The project's saved osu! export settings.</summary>
    public static OsuSettings SettingsOf(ProjectSession p) => Load(p);
    public static string? SongsFolderOf(ProjectSession p) => SongsFolder(p, Load(p));
    public static string? SuggestedMapsetOf(ProjectSession p) => SuggestedMapset(p);
    public static SlotEntry SlotFor(ProjectSession p, OsuSettings settings, string lane) => SlotOf(p, settings, lane);

    /// <summary>A hit's velocity as the export carries it: one of <paramref name="steps"/> levels, or full with none.</summary>
    internal static double Step(double velocity, int steps) =>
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
    private readonly ChainFile _chains = ChainEndpoints.Read(p);
    private readonly List<TrackGroup> _groups = TrackGroups.Load(p);
    private readonly RenderRules _rules = ChainEndpoints.Rules();
    private readonly string _bounces = Path.Combine(OsuEndpoints.WorkFolder(p), SampleBouncer.Folder);
    private readonly Dictionary<(string, double, double, SampleTrim?, string?), (string Path, Func<string>? Render)> _sounds = [];

    public AutomationFile Automation { get; } = AutomationEndpoints.Read(p);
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
                var renderer = ChainEndpoints.Renderer(plugins, lane, Of(lane).Chain, _rules, Path.Combine(_bounces, "tmp"), notes, deviceValues, ChainEndpoints.MusicalAt(p, time).Bpm);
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

    /// <summary>What does not change from hit to hit on a lane: its devices all the way through, their cache name, and whose automated parameters count.</summary>
    private sealed record LaneSounds(LaneChain Chain, string? Key, bool Plugins, List<(string Owner, HashSet<string> Active)> Automated);
    private readonly Dictionary<string, LaneSounds> _lanes = new(StringComparer.OrdinalIgnoreCase);

    private LaneSounds Of(string lane)
    {
        if (_lanes.TryGetValue(lane, out var known)) return known;
        var chain = ChainOf(lane);
        // The lane's own devices' curves, its group's (the group's devices run on each of its sounds) and Main's.
        var owners = new List<string> { lane };
        if (TrackGroups.Of(_groups, lane) is { } group) owners.Add(group.Key);
        if (!lane.Equals(Playback.MainTrack.Id, StringComparison.OrdinalIgnoreCase)) owners.Add(Playback.MainTrack.Id);
        var automated = owners.Where(Automation.Devices.ContainsKey).Select(o => (o, _chains.Of(o).Active.Select(d => d.Id).ToHashSet())).Where(x => x.Item2.Count > 0).ToList();
        return _lanes[lane] = new(chain, chain.Key(_rules), chain.Active.Any(d => !LaneChain.IsNative(d)), automated);
    }

    /// <summary>
    /// The lane's chain key at a time (null: no active device), with the plug-in automation values at
    /// that time for the lane's active plug-ins.
    /// </summary>
    private (string? Key, List<KeyValuePair<string, double>> DeviceValues) ChainKeyAt(string lane, double time)
    {
        var sounds = Of(lane);
        if (sounds.Key is null) return (null, []);
        var deviceValues = new List<KeyValuePair<string, double>>();
        foreach (var (owner, active) in sounds.Automated)
            foreach (var kv in Automation.DeviceValuesAt(owner, time))
                if (active.Contains(kv.Key[..Math.Max(0, kv.Key.IndexOf(':'))])) deviceValues.Add(kv);
        // A chain with plug-ins renders at the song's tempo there (tempo-synced delays and LFOs follow it).
        string tempo = sounds.Plugins ? FormattableString.Invariant($"|t{ChainEndpoints.MusicalAt(p, time).Bpm}") : "";
        return (sounds.Key + tempo + (deviceValues.Count == 0 ? "" : "|s" + string.Join(';', deviceValues.Select(kv => FormattableString.Invariant($"{kv.Key}={kv.Value}")))), deviceValues);
    }
}
