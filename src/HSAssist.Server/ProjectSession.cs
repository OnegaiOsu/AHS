using System.Text.Json;
using HSAssist.Core.Audio;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Midi;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Refinement;
using HSAssist.Core.Separation;
using HSAssist.Osu;

namespace HSAssist.Server;

/// <summary>
/// One open song and its project: the audio, stems and beat grid, plus everything the user decides
/// (saved in the song's output folder as refine.json, with the undo history in history.json). Every
/// hit is placed by the user; the hits are worked out from the saved state every time, so undoing a
/// step is restoring the saved state before it.
/// </summary>
public sealed class ProjectSession
{
    private const int MaxHistory = 100;
    public const string TranscribedName = TranscribedHitsFile.Name;

    private readonly object _gate = new();
    private readonly StemCache _cache;
    private List<HistoryEntry> _undo = [];
    private List<HistoryEntry> _redo = [];

    /// <summary>One undo step: what it did, and the saved state from before it.</summary>
    /// <param name="Sounds">Only in histories from before the Sounds view was removed; ignored.</param>
    public sealed record HistoryEntry(string Label, string Refine, string? Sounds = null);

    private sealed record HistoryFile(List<HistoryEntry> Undo, List<HistoryEntry> Redo);

    private ProjectSession(string audioPath, string outDir, DrumPipelineResult result, RefineFile refine, StemCache cache, string hash)
    {
        _cache = cache;
        Hash = hash;
        AudioPath = audioPath;
        OutDir = outDir;
        Mix = result.Mix;
        DetectedGrid = result.Alignment.Grid;
        Drums = result.DrumStem;
        Kit = result.Kit;
        V1Hits = result.TranscribedHits;
        Refine = refine;
        Refine.SongPath = audioPath;
        Timing = LoadTiming() ?? LiftOsuTiming();
        Grid = Timing?.ToBeatGrid(Mix.DurationSeconds) ?? DetectedGrid;
        if (Timing is not null) SaveTiming();
        if (Refine.Sections is not { Count: > 0 })
            Refine.Sections = result.SuggestedSections.Items
                .Select(s => new SectionEntry { Name = s.Name, FirstBar = s.FirstBar, LastBar = s.LastBar }).ToList();
        LoadHistory();
        UpgradeToPlacedHits();
        Recompute();
    }

    /// <summary>SHA-256 of the song's file: the key of its stems in the shared cache.</summary>
    public string Hash { get; }

    /// <summary>Projects from before the shared cache keep their stems as WAV in their own folder.</summary>
    private bool LegacyStems => File.Exists(Path.Combine(OutDir, "drums.wav"));

    public string AudioPath { get; }
    public string OutDir { get; }
    public AudioBuffer Mix { get; }
    /// <summary>The grid the editor shows and hits snap to: the project's timing, else the detected beats.</summary>
    public BeatGrid Grid { get; private set; }
    /// <summary>The beat grid detected in the song (checked against the drum attacks).</summary>
    public BeatGrid DetectedGrid { get; }
    /// <summary>The project's timing in osu!'s terms, or null while it follows the detected beats.</summary>
    public TimingMap? Timing { get; private set; }
    public string TimingPath => Path.Combine(OutDir, "timing.json");
    public AudioBuffer Drums { get; }
    public StemSet Kit { get; }
    /// <summary>The kit stems' onsets (for projects from before placed-only hits: the old transcription, read by their upgrade).</summary>
    public IReadOnlyList<DrumHit> V1Hits { get; }
    public RefineFile Refine { get; private set; }
    /// <summary>The song's hits: every lane's placed hits, snapped to the grid, each with its lane and note.</summary>
    public List<DrumHit> Hits { get; private set; } = [];
    public string RefinePath => Path.Combine(OutDir, RefineFile.DefaultName);
    public string HistoryPath => Path.Combine(OutDir, "history.json");

    public string? UndoLabel { get { lock (_gate) return _undo.Count > 0 ? _undo[^1].Label : null; } }
    public string? RedoLabel { get { lock (_gate) return _redo.Count > 0 ? _redo[^1].Label : null; } }

    /// <summary>Runs the pipeline (reusing saved stems when they exist) and opens the result.</summary>
    public static ProjectSession Open(string audioPath, string outDir, DrumPipeline pipeline, IProgress<PipelineProgress> progress,
                                      StemCache cache, CancellationToken ct)
    {
        Directory.CreateDirectory(outDir);
        var mix = AudioFile.Read(audioPath);
        string refinePath = Path.Combine(outDir, RefineFile.DefaultName);
        var refine = File.Exists(refinePath) ? RefineFile.Load(refinePath) : new RefineFile();
        MoveSectionSamplesToLanes(refine);
        refine.AudioHash ??= HashOf(audioPath);
        string hash = refine.AudioHash;
        bool legacy = File.Exists(Path.Combine(outDir, "drums.wav"));
        var stems = legacy ? LoadStems(outDir) : cache.TryLoad(hash);
        var result = pipeline.Run(mix, progress, stems, ct);
        if (stems is null) cache.Save(hash, result.DrumStem, result.Kit, result.TranscribedHits);
        else if (stems.TranscribedHits is null)
            TranscribedHitsFile.Write(Path.Combine(legacy ? outDir : cache.Folder(hash), TranscribedHitsFile.Name), result.TranscribedHits);
        var session = new ProjectSession(audioPath, outDir, result, refine, cache, hash);
        session.SaveFiles();
        return session;
    }

    public static string HashOf(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    }

    /// <summary>
    /// A file the player streams (song, nodrums, drums, kit_*) and the factor that restores its level:
    /// FLAC in the shared cache, or WAV in the project folder for projects from before it.
    /// </summary>
    public (string Path, double Gain)? PlaybackAudio(string name)
    {
        Func<AudioBuffer>? make = name switch
        {
            "song" => () => Mix,
            "nodrums" => () => Subtract(Mix, Drums),
            "drums" => () => Drums,
            _ when name.StartsWith("kit_") && Kit.Names.Contains(name[4..], StringComparer.OrdinalIgnoreCase) => () => Kit[name[4..]],
            _ => null,
        };
        if (make is null) return null;
        if (!LegacyStems) return _cache.Playback(Hash, name, make);
        string file = Path.Combine(OutDir, name switch { "song" => "song_decoded.wav", "nodrums" => "song_without_drums.wav", _ => name + ".wav" });
        lock (_gate)
            if (!File.Exists(file) || File.GetLastWriteTimeUtc(file) < File.GetLastWriteTimeUtc(AudioPath))
                AudioFile.WriteWav(file, make());
        return (file, 1.0);
    }

    private static AudioBuffer Subtract(AudioBuffer mix, AudioBuffer drums)
    {
        var stereo = mix.ToStereo();
        var d = drums.ToStereo();
        return new AudioBuffer(stereo.SampleRate, stereo.Channels.Select((ch, c) =>
            ch.Select((v, i) => i < d.Length ? v - d.Channels[c][i] : v).ToArray()).ToArray());
    }

    /// <summary>
    /// Projects from before samples were chosen per lane kept them per section: the first section's
    /// pick for a lane becomes the lane's pick for the whole song, and sections keep only their names.
    /// </summary>
    private static void MoveSectionSamplesToLanes(RefineFile refine)
    {
        var old = (refine.Sections ?? []).SelectMany(s => s.Samples).Concat(refine.Samples ?? []);
        foreach (var (lane, files) in old)
            if (files.Count > 0 && !refine.LaneSamples.ContainsKey(lane)) refine.LaneSamples[lane] = files.ToList();
        foreach (var section in refine.Sections ?? [])
        {
            section.Samples.Clear();
            section.Thresholds.Clear();
        }
        refine.Samples = null;
    }

    // ---- Edits (each one is an undo step) ----------------------------------------------------

    /// <summary>Applies one edit as an undo step: the state before it is kept, the hits are worked out again and everything is saved.</summary>
    private void Edit(string label, Action change)
    {
        lock (_gate)
        {
            var before = Capture(label);
            change();
            _undo.Add(before);
            if (_undo.Count > MaxHistory) _undo.RemoveRange(0, _undo.Count - MaxHistory);
            _redo.Clear();
            Recompute();
            SaveFiles();
        }
    }

    /// <summary>Sections only name parts of the song now (and mark them on the timeline).</summary>
    public void SetSections(IReadOnlyList<SectionEntry> sections) => Edit("Change sections", () =>
    {
        _ = new SongSections(sections.Select(s => new Section(s.FirstBar, s.LastBar, s.Name)));   // validates
        Refine.Sections = sections.Select(s => new SectionEntry { Name = s.Name, FirstBar = s.FirstBar, LastBar = s.LastBar }).ToList();
    });

    /// <summary>The samples a lane plays for the whole song (none: back to the pick it had before, if any).</summary>
    public void SetLaneSamples(string lane, IReadOnlyList<string> files)
    {
        _ = Entry(lane);     // validates the lane
        Edit(files.Count == 0 ? $"Clear {lane} sample" : $"Pick {lane} sample", () =>
        {
            if (files.Count > 0) Refine.LaneSamples[lane] = files.ToList();
            else Refine.LaneSamples.Remove(lane);
        });
    }

    /// <summary>Adds a hit at <paramref name="time"/> on a sample lane (kick, snare, clap, hat, ...).</summary>
    public void AddHit(string lane, double time) => Edit($"Add {lane} hit", () => Correct(lane, time, add: true));

    /// <summary>Removes the hit nearest <paramref name="time"/> on a sample lane.</summary>
    public void RejectHit(string lane, double time) => Edit($"Remove {lane} hit", () => Correct(lane, time, add: false));

    /// <summary>Moves a hit: the old place is removed and the new one added, as one undo step.</summary>
    public void MoveHit(string lane, double from, double to) => Edit($"Move {lane} hit", () =>
    {
        double velocity = Remove(lane, from) ?? 0.8;
        Place(lane, to, velocity);
    });

    /// <summary>Adds several hits to a lane in one undo step (the clip view's draw mode).</summary>
    public void AddHits(string lane, IReadOnlyList<double> times)
    {
        if (times.Count == 0) return;
        Edit($"Draw {times.Count} {lane} hits", () => { foreach (double t in times) Correct(lane, t, add: true); });
    }

    /// <summary>
    /// Moves every hit of a lane in [start, end) onto the nearest slot of a grid with
    /// <paramref name="division"/> slots per beat (one undo step). Hits already on a slot stay.
    /// Returns how many moved.
    /// </summary>
    public int QuantiseHits(string lane, double start, double end, int division)
    {
        if (division < 1 || division > 32) throw new ArgumentException("The grid division must be 1 to 32 slots per beat.");
        int moved = 0;
        Edit($"Quantise {lane}", () =>
        {
            var own = Hits.Where(h => string.Equals(h.Instrument, lane, StringComparison.OrdinalIgnoreCase) && !h.Silent
                                      && h.OutputTime >= start && h.OutputTime < end).ToList();
            foreach (var hit in own)
            {
                double target = Grid.TimeAt(Math.Round(Grid.BeatPosition(hit.OutputTime) * division) / division);
                if (Math.Abs(target - hit.OutputTime) <= 0.001) continue;
                Place(lane, target, Remove(lane, hit.Time) ?? hit.Velocity);
                moved++;
            }
        });
        return moved;
    }

    /// <summary>
    /// Pastes hits (Ctrl+V, Ctrl+D), one undo step: on each lane given, the hits now in
    /// [<paramref name="start"/>, <paramref name="end"/>) are removed and the given times added, as
    /// pasting over a time selection replaces what was there. Returns how many were added.
    /// </summary>
    /// <remarks>With a source range (a drag of the selection) that range is emptied first: a move.</remarks>
    public int PasteHits(IReadOnlyDictionary<string, List<double>> lanes, double start, double end, double? fromStart = null, double? fromEnd = null)
    {
        int added = 0;
        Edit($"{(fromStart is null ? "Paste" : "Move")} {lanes.Values.Sum(t => t.Count)} hits", () =>
        {
            if (fromStart is { } a && fromEnd is { } b)
                foreach (string lane in lanes.Keys) ClearRange(lane, a, b);
            foreach (var (lane, times) in lanes)
            {
                ClearRange(lane, start, end);
                foreach (double t in times.Where(t => t >= 0)) { Correct(lane, t, add: true); added++; }
            }
        });
        return added;
    }

    /// <summary>Removes every hit of the lanes in [start, end) (Delete, Ctrl+X), one undo step.</summary>
    public int DeleteHits(IReadOnlyList<string> lanes, double start, double end)
    {
        int removed = 0;
        Edit($"Delete hits in {lanes.Count} lane{(lanes.Count == 1 ? "" : "s")}", () => { foreach (string lane in lanes) removed += ClearRange(lane, start, end); });
        return removed;
    }

    private int ClearRange(string lane, double start, double end)
    {
        var own = Hits.Where(h => string.Equals(h.Instrument ?? LaneTypes.SampleLaneOf(h.Lane), lane, StringComparison.OrdinalIgnoreCase)
                                  && !h.Silent && h.OutputTime >= start - 0.0005 && h.OutputTime < end - 0.0005).ToList();
        foreach (var hit in own) Correct(lane, hit.Time, add: false);
        return own.Count;
    }

    private void Correct(string lane, double time, bool add)
    {
        if (add) Place(lane, time);
        else Remove(lane, time);
    }

    /// <summary>Places a hit (one already within 35 ms of it is replaced).</summary>
    private void Place(string lane, double time, double velocity = 0.8)
    {
        var hits = Fixes(lane).Hits;
        hits.RemoveAll(h => Math.Abs(h.Time - time) <= 0.035);
        hits.Add(new PlacedHit(time, Math.Clamp(velocity, 0.01, 1)));
    }

    /// <summary>Removes the hit nearest <paramref name="time"/> (within 35 ms); returns its velocity, or null when there was none.</summary>
    private double? Remove(string lane, double time)
    {
        var hits = Fixes(lane).Hits;
        int i = hits.FindIndex(h => Math.Abs(h.Time - time) <= 0.035);
        if (i < 0) return null;
        double velocity = hits[i].Velocity;
        hits.RemoveAt(i);
        return velocity;
    }

    private LaneCorrections Fixes(string lane)
    {
        _ = Entry(lane);
        if (!Refine.Corrections.TryGetValue(lane, out var fixes))
            Refine.Corrections[lane] = fixes = new LaneCorrections();
        return fixes;
    }

    // ---- Instruments -------------------------------------------------------------------------

    /// <summary>A lane type for sounds that are none of the eight drum lanes (shaker, cowbell, FX, ...).</summary>
    public const string Perc = "perc";
    private const int PercNote = 54;     // General MIDI tambourine; the user can give the lane its own

    /// <summary>The project's lanes in the user's order (every drum lane in a project from before lanes were added one by one).</summary>
    public IReadOnlyList<InstrumentEntry> Lanes =>
        Refine.InstrumentLanes
        ?? (Refine.Instruments ?? LaneTypes.LaneNames.ToList()).Select(t => new InstrumentEntry { Id = t, Type = t }).ToList();

    public IReadOnlyList<string> Instruments => Lanes.Select(l => l.Id).ToList();

    private InstrumentEntry Entry(string id) =>
        Lanes.FirstOrDefault(l => l.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"No lane '{id}' in this project.");

    public string TypeOf(string id) => Entry(id).Type;

    private static DrumLane DrumLaneOfType(string type) => type == Perc ? DrumLane.MidTom : LaneTypes.DrumLanesOf(type)[0];

    /// <summary>The first lane of a type: the one the transcription's hits and sound groups of that type go to.</summary>
    private string? Primary(string type) => Lanes.FirstOrDefault(l => l.Type.Equals(type, StringComparison.OrdinalIgnoreCase))?.Id;

    /// <summary>Upgrade only: the lane a transcribed hit belonged to (the first lane of its type, else one whose type covers it).</summary>
    private string? LaneForDetected(DrumLane drum)
    {
        if (Primary(LaneTypes.SampleLaneOf(drum)) is { } exact) return exact;
        return Lanes.FirstOrDefault(l => l.Type != Perc && LaneTypes.DrumLanesOf(l.Type).Contains(drum))?.Id;
    }

    /// <summary>
    /// Adds a lane of a type (kick, snare, ..., or perc for any other sound). A second lane of a type is
    /// a duplicate with its own sample, hits and note: kick-2, kick-3, ...
    /// </summary>
    public string AddInstrument(string type, string? name = null, int? note = null)
    {
        type = type.ToLowerInvariant();
        if (type != Perc) _ = LaneTypes.DrumLanesOf(type);
        lock (_gate)
        {
            string id = type;
            for (int n = 2; Lanes.Any(l => l.Id.Equals(id, StringComparison.OrdinalIgnoreCase)); n++) id = $"{type}-{n}";
            var entry = new InstrumentEntry { Id = id, Type = type, Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim(), Note = note };
            Edit(id == type ? $"Add {type}" : $"Add {entry.Name ?? id}", () =>
            {
                Refine.InstrumentLanes = [.. Lanes, entry];
                Refine.Instruments = null;
            });
            return id;
        }
    }

    /// <summary>A second lane of the same type, named after the first ("Kick 2").</summary>
    public string DuplicateInstrument(string id)
    {
        var entry = Entry(id);
        int n = Lanes.Count(l => l.Type == entry.Type) + 1;
        return AddInstrument(entry.Type, entry.Name is { } name ? $"{name} {n}" : null, entry.Note);
    }

    /// <summary>Renames a lane, or gives it its own MIDI note (null: the type's note, shared with other lanes of the type).</summary>
    public void SetInstrument(string id, string? name, int? note)
    {
        var entry = Entry(id);
        if (note is < 0 or > 127) throw new ArgumentException("A MIDI note is 0 to 127.");
        Edit($"Change {entry.Name ?? id}", () =>
        {
            Refine.InstrumentLanes = Lanes.Select(l => l.Id != entry.Id ? l
                : new InstrumentEntry { Id = l.Id, Type = l.Type, Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim(), Note = note }).ToList();
            Refine.Instruments = null;
        });
    }

    /// <summary>Upgrade only: whether a lane's hits came from the transcription.</summary>
    private bool? LaneDetect(string lane)
    {
        if (Refine.Instruments is null && Refine.InstrumentLanes is null) return true;
        var entry = Lanes.FirstOrDefault(l => l.Id.Equals(lane, StringComparison.OrdinalIgnoreCase));
        if (entry is null || entry.Type == Perc || Primary(entry.Type) != entry.Id) return false;
        return Refine.Detect.TryGetValue(lane, out bool on) ? on : Refine.AutoDetect;
    }

    /// <summary>Removes a lane; its hits, fixes and sample choice stay saved in the file, and undo brings it back.</summary>
    public void RemoveInstrument(string lane)
    {
        if (!Instruments.Contains(lane, StringComparer.OrdinalIgnoreCase)) return;
        Edit($"Remove {lane}", () =>
        {
            Refine.InstrumentLanes = Lanes.Where(l => !l.Id.Equals(lane, StringComparison.OrdinalIgnoreCase)).ToList();
            Refine.Instruments = null;
        });
    }

    /// <summary>Song, drum and lane levels: saved with the project, but not undo steps.</summary>
    public void SetLevels(Dictionary<string, double> levels)
    {
        lock (_gate)
        {
            Refine.Levels = levels.Where(kv => double.IsFinite(kv.Value))
                .ToDictionary(kv => kv.Key, kv => Math.Clamp(kv.Value, 0, 1));
            Refine.Save(RefinePath);
        }
    }

    // ---- Undo ----------------------------------------------------------------------------

    public bool Undo() => Step(_undo, _redo);

    public bool Redo() => Step(_redo, _undo);

    private bool Step(List<HistoryEntry> from, List<HistoryEntry> to)
    {
        lock (_gate)
        {
            if (from.Count == 0) return false;
            var entry = from[^1];
            from.RemoveAt(from.Count - 1);
            to.Add(Capture(entry.Label));
            Restore(entry);
            Recompute();
            SaveFiles();
            return true;
        }
    }

    private HistoryEntry Capture(string label) => new(label, Refine.ToJson());

    private void Restore(HistoryEntry entry)
    {
        var levels = Refine.Levels;           // levels are not part of the history
        Refine = RefineFile.Parse(entry.Refine);
        Refine.Levels = levels;
        Refine.SongPath = AudioPath;
    }

    private void LoadHistory()
    {
        try
        {
            if (!File.Exists(HistoryPath)) return;
            var file = JsonSerializer.Deserialize<HistoryFile>(File.ReadAllText(HistoryPath));
            _undo = file?.Undo ?? [];
            _redo = file?.Redo ?? [];
        }
        catch (JsonException) { _undo = []; _redo = []; }     // a damaged history only loses the undo steps
    }

    // ---- Hits ----------------------------------------------------------------------------

    /// <summary>The hits: every lane's placed hits, snapped to the grid, each with its lane and its lane's note.</summary>
    private void Recompute()
    {
        var hits = new List<DrumHit>();
        foreach (var entry in Lanes)
            if (Refine.Corrections.TryGetValue(entry.Id, out var lane))
                foreach (var placed in lane.Hits)
                    hits.Add(new DrumHit(DrumLaneOfType(entry.Type), placed.Time, placed.Velocity, 1) { Instrument = entry.Id });
        hits = GridQuantizer.Snap(hits.OrderBy(h => h.Time).ToList(), Grid);
        var notes = Lanes.ToDictionary(l => l.Id, l => l.Note ?? (l.Type == Perc ? PercNote : (int?)null), StringComparer.OrdinalIgnoreCase);
        Hits = hits.Where(h => h.Instrument is { } id && notes.ContainsKey(id))
            .Select(h => h with { Note = notes[h.Instrument!] })
            .OrderBy(h => h.OutputTime).ThenBy(h => h.Lane).ToList();
    }

    // ---- Projects from before placed-only hits -----------------------------------------------

    /// <summary>
    /// Once per project: a project whose hits came partly from the transcription, autofill or
    /// confirmations gets every hit it showed as a placed hit (time and velocity), so it plays and
    /// exports as before. Its old undo history is dropped: it describes the old model.
    /// </summary>
    private void UpgradeToPlacedHits()
    {
        if (Refine.PlacedOnly) return;
        var shown = LegacyHits();
        var lanes = Lanes.ToList();
        var placed = new SongCorrections();
        foreach (var entry in lanes) placed[entry.Id] = new LaneCorrections();
        foreach (var hit in shown)
            if (placed.TryGetValue(hit.Instrument!, out var lane)) lane.Hits.Add(new PlacedHit(hit.Time, hit.Velocity));
        foreach (var lane in placed.Values) lane.Hits.Sort((a, b) => a.Time.CompareTo(b.Time));
        Refine.InstrumentLanes = lanes;
        Refine.Instruments = null;
        Refine.Corrections = placed;
        Refine.Detect.Clear();
        Refine.AutoDetect = null;
        Refine.Autofills.Clear();
        Refine.PlacedOnly = true;
        if (shown.Count > 0) { _undo.Clear(); _redo.Clear(); }
        SaveFiles();
    }

    /// <summary>The hits the project showed under the old model (transcription, autofills, then the user's adds and removes).</summary>
    private List<DrumHit> LegacyHits()
    {
        var hits = new List<DrumHit>();
        foreach (var hit in V1Hits)
            if (LaneForDetected(hit.Lane) is { } id && LaneDetect(id) == true) hits.Add(hit with { Instrument = id });
        var kept = new List<(double Start, double End)>();
        foreach (var run in Refine.Autofills)
        {
            kept.Add((run.Start, run.End));
            bool Fillable(double t) => !kept.Any(w => t >= w.Start - 0.035 && t <= w.End + 0.035);
            var lanes = run.Lanes.ToHashSet(StringComparer.OrdinalIgnoreCase);
            hits = hits.Where(h => !(h.Instrument is { } id && lanes.Contains(id) && Fillable(h.Time)))
                .Concat(run.Hits.Where(h => Fillable(h.Time)).Select(h => new DrumHit(h.Lane, h.Time, h.Velocity, h.Confidence)
                    { Instrument = h.Instrument ?? LaneForDetected(h.Lane) }))
                .Where(h => h.Instrument is not null).ToList();
        }
        foreach (var (id, fixes) in Refine.Corrections)
        {
            var entry = Lanes.FirstOrDefault(l => l.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (entry is null) continue;
            foreach (double t in fixes.Reject ?? [])
                hits.RemoveAll(h => string.Equals(h.Instrument, entry.Id, StringComparison.OrdinalIgnoreCase) && Math.Abs(h.Time - t) <= 0.035);
            foreach (double t in fixes.Add ?? [])
                if (!hits.Any(h => string.Equals(h.Instrument, entry.Id, StringComparison.OrdinalIgnoreCase) && Math.Abs(h.Time - t) <= 0.035))
                    hits.Add(new DrumHit(DrumLaneOfType(entry.Type), t, 0.8, 1) { Instrument = entry.Id });
            foreach (var placed in fixes.Hits)
                hits.Add(new DrumHit(DrumLaneOfType(entry.Type), placed.Time, placed.Velocity, 1) { Instrument = entry.Id });
        }
        return hits;
    }

    public List<SectionPlan> Plan() => Refine.ToPlan(Grid, Mix.DurationSeconds);

    // ---- Timing ---------------------------------------------------------------------------

    private static readonly JsonSerializerOptions TimingJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>
    /// Sets the project's timing (null: back to the detected beats) and snaps every hit again to the
    /// new grid. Not part of the undo history.
    /// </summary>
    public void SetTiming(TimingMap? timing)
    {
        lock (_gate)
        {
            if (timing is not null) timing.ToBeatGrid(Mix.DurationSeconds);   // throws on a timing without a usable red line
            Timing = timing;
            Grid = timing?.ToBeatGrid(Mix.DurationSeconds) ?? DetectedGrid;
            Recompute();
            if (timing is null) File.Delete(TimingPath);
            else SaveTiming();
            SaveFiles();
        }
    }

    /// <summary>osu! difficulties of the song's own mapset (matched by AudioFilename), most objects first.</summary>
    public IReadOnlyList<OsuTimingCandidate> OsuTimingCandidates() =>
        Refine.SourcePath is { } source && File.Exists(source) ? OsuTimingSource.Find(source) : [];

    private TimingMap? LoadTiming()
    {
        if (!File.Exists(TimingPath)) return null;
        try { return JsonSerializer.Deserialize<TimingMap>(File.ReadAllText(TimingPath), TimingJson); }
        catch (JsonException) { return null; }
    }

    private void SaveTiming() => File.WriteAllText(TimingPath, JsonSerializer.Serialize(Timing, TimingJson));

    /// <summary>
    /// A song imported from an osu! mapset takes the timing of its difficulty with the most objects,
    /// with the audio offset estimated from the detected beats (0 when the estimate is unclear).
    /// </summary>
    private TimingMap? LiftOsuTiming()
    {
        var best = OsuTimingCandidates().FirstOrDefault();
        if (best is null) return null;
        var lifted = OsuTimingSource.Lift(best.Path);
        var fit = TimingScores.Fit(lifted, DetectedGrid, Mix.DurationSeconds);
        return fit.SuggestedOffsetMs is { } offset && Math.Abs(offset) <= 60 ? lifted with { AudioOffsetMs = offset } : lifted;
    }

    // ---- Samples -------------------------------------------------------------------------

    /// <summary>What a lane plays: the user's pick for the whole song, else the pick it was given before (projects from before picks were the user's).</summary>
    public (IReadOnlyList<string> Files, bool Auto) LaneSamples(string lane)
    {
        lock (_gate)
        {
            if (Refine.LaneSamples.TryGetValue(lane, out var files) && files.Count > 0) return (files, false);
            if (Refine.AutoSamples.TryGetValue(lane, out string? fixedPick) && File.Exists(fixedPick)) return ([fixedPick], true);
            return ([], true);
        }
    }

    // ---- Files ---------------------------------------------------------------------------

    /// <summary>Writes every project file now (File > Save); edits are also saved as they happen.</summary>
    public void Flush()
    {
        lock (_gate) SaveFiles();
    }

    private void SaveFiles()
    {
        Refine.Save(RefinePath);
        HitsFile.Write(Path.Combine(OutDir, "hits.json"), Hits);
        File.WriteAllText(HistoryPath, JsonSerializer.Serialize(new HistoryFile(_undo, _redo)));
    }

    public string ExportMidi()
    {
        lock (_gate)
        {
            string path = Path.Combine(OutDir, "drums.mid");
            DrumMidiWriter.Write(path, Hits, Grid);
            AudioFile.WriteWav(Path.Combine(OutDir, "song_aligned_to_midi.wav"), PadStart(Mix, DrumMidiWriter.AudioOffsetSeconds(Grid)));
            return path;
        }
    }

    /// <summary>
    /// Renders what the editor plays in <paramref name="mode"/> at the given levels and writes it as
    /// MP3 in the song's output folder. Returns the file and the most its peaks were limited.
    /// </summary>
    public (string Path, double LimitedDb) ExportMp3(MixMode mode, MixLevels levels)
    {
        lock (_gate)
        {
            var render = MixRenderer.Render(mode, Mix, Drums, Hits, lane => LaneSamples(lane).Files, levels);
            string name = string.Concat(Path.GetFileNameWithoutExtension(AudioPath).Split(Path.GetInvalidFileNameChars()));
            string path = Path.Combine(OutDir, $"{name} - {mode.ToString().ToLowerInvariant()}.mp3");
            Mp3Writer.Write(path, render.Audio);
            return (path, render.LimitedDb);
        }
    }

    private static PrecomputedStems? LoadStems(string outDir)
    {
        string drums = Path.Combine(outDir, "drums.wav");
        var kitFiles = Directory.GetFiles(outDir, "kit_*.wav");
        if (!File.Exists(drums) || kitFiles.Length < 4) return null;
        var kit = kitFiles.ToDictionary(f => Path.GetFileNameWithoutExtension(f)["kit_".Length..], AudioFile.Read);
        string transcribed = Path.Combine(outDir, TranscribedHitsFile.Name);
        return new PrecomputedStems(AudioFile.Read(drums), new StemSet(kit),
            File.Exists(transcribed) ? TranscribedHitsFile.Read(transcribed) : null);
    }

    private static AudioBuffer PadStart(AudioBuffer audio, double seconds)
    {
        int pad = (int)Math.Round(seconds * audio.SampleRate);
        return new AudioBuffer(audio.SampleRate, audio.Channels.Select(ch =>
        {
            var padded = new float[pad + ch.Length];
            Array.Copy(ch, 0, padded, pad, ch.Length);
            return padded;
        }).ToArray());
    }
}


/// <summary>
/// The transcriber's hits (before refinement) saved with the stems, so reopening a song skips
/// ADTOF too. Deleted with the stems to force a fresh run.
/// </summary>
public static class TranscribedHitsFile
{
    public const string Name = "v1_hits.json";

    private sealed record Entry(DrumLane Lane, double Time, double Velocity, double Confidence, string? Flag);

    public static void Write(string path, IEnumerable<DrumHit> hits) =>
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(hits.Select(h => new Entry(h.Lane, h.Time, h.Velocity, h.Confidence, h.Flag))));

    public static List<DrumHit> Read(string path) =>
        (System.Text.Json.JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(path)) ?? [])
            .Select(e => new DrumHit(e.Lane, e.Time, e.Velocity, e.Confidence) { Flag = e.Flag }).ToList();
}

/// <summary>hits.json, as the CLI writes it.</summary>
public static class HitsFile
{
    public static void Write(string path, IEnumerable<DrumHit> hits) =>
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(hits.Select(h => new
        {
            lane = h.Lane.ToString(),
            time = Math.Round(h.Time, 4),
            snapped = h.SnappedTime is null ? (double?)null : Math.Round(h.SnappedTime.Value, 4),
            velocity = Math.Round(h.Velocity, 3),
            confidence = Math.Round(h.Confidence, 3),
            h.Flag,
        }), new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
}
