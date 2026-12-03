using System.Text.Json;
using HSAssist.Core.Audio;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Midi;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Refinement;
using HSAssist.Core.Separation;
using HSAssist.Core.Sounds;

namespace HSAssist.Server;

/// <summary>
/// One open song and its project: the audio, stems, beat grid and transcribed hits, plus everything
/// the user decides (saved in the song's output folder as refine.json and sounds.json, with the undo
/// history in history.json). The hits are worked out from those decisions every time, so undoing a
/// step is restoring the saved state before it.
/// </summary>
public sealed class ProjectSession
{
    private const int MaxHistory = 100;
    public const string TranscribedName = TranscribedHitsFile.Name;

    private readonly object _gate = new();
    private readonly Func<IReadOnlyList<string>, IReadOnlyList<SampleShape>> _candidates;
    private readonly StemCache _cache;
    private readonly Dictionary<string, (string Key, SampleShape? Sample)> _closest = new(StringComparer.OrdinalIgnoreCase);
    private List<HistoryEntry> _undo = [];
    private List<HistoryEntry> _redo = [];
    private MelSpectrogram? _drumMel;
    private List<SoundClip>? _clips;
    private List<DrumHit> _baseHits = [];

    /// <summary>One undo step: what it did, and the saved state from before it.</summary>
    public sealed record HistoryEntry(string Label, string Refine, string? Sounds);

    private sealed record HistoryFile(List<HistoryEntry> Undo, List<HistoryEntry> Redo);

    private ProjectSession(string audioPath, string outDir, DrumPipelineResult result, RefineFile refine,
                           Func<IReadOnlyList<string>, IReadOnlyList<SampleShape>> candidates, StemCache cache, string hash)
    {
        _cache = cache;
        Hash = hash;
        AudioPath = audioPath;
        OutDir = outDir;
        Mix = result.Mix;
        Grid = result.Alignment.Grid;
        Drums = result.DrumStem;
        Kit = result.Kit;
        V1Hits = result.TranscribedHits;
        Refine = refine;
        _candidates = candidates;
        Refine.SongPath = audioPath;
        if (File.Exists(SoundsPath)) Sounds = SoundBoard.Load(SoundsPath, Drums);
        if (Refine.Sections is not { Count: > 0 })
            Refine.Sections = result.SuggestedSections.Items
                .Select(s => new SectionEntry { Name = s.Name, FirstBar = s.FirstBar, LastBar = s.LastBar }).ToList();
        LoadHistory();
        Recompute();
        // Lanes without a fixed pick yet (projects from before picks were fixed) get one now.
        foreach (string lane in Instruments)
            if (!Refine.LaneSamples.ContainsKey(lane) && !Refine.AutoSamples.ContainsKey(lane) && Closest(lane) is { } pick)
                Refine.AutoSamples[lane] = pick.Path;
    }

    /// <summary>SHA-256 of the song's file: the key of its stems in the shared cache.</summary>
    public string Hash { get; }

    /// <summary>Projects from before the shared cache keep their stems as WAV in their own folder.</summary>
    private bool LegacyStems => File.Exists(Path.Combine(OutDir, "drums.wav"));

    public string AudioPath { get; }
    public string OutDir { get; }
    public AudioBuffer Mix { get; }
    public BeatGrid Grid { get; }
    public AudioBuffer Drums { get; }
    public StemSet Kit { get; }
    public IReadOnlyList<DrumHit> V1Hits { get; }
    public RefineFile Refine { get; private set; }
    /// <summary>The song's hits: the transcription with the user's fixes, with every lane a sound group is named for taken from the groups.</summary>
    public List<DrumHit> Hits { get; private set; } = [];

    /// <summary>The drum hits grouped by sound, once the user has opened the Sounds view.</summary>
    public SoundBoard? Sounds { get; private set; }
    public string SoundsPath => Path.Combine(OutDir, SoundBoardFile.DefaultName);
    public string RefinePath => Path.Combine(OutDir, RefineFile.DefaultName);
    public string HistoryPath => Path.Combine(OutDir, "history.json");

    public string? UndoLabel { get { lock (_gate) return _undo.Count > 0 ? _undo[^1].Label : null; } }
    public string? RedoLabel { get { lock (_gate) return _redo.Count > 0 ? _redo[^1].Label : null; } }

    /// <summary>Runs the pipeline (reusing saved stems when they exist) and opens the result.</summary>
    public static ProjectSession Open(string audioPath, string outDir, DrumPipeline pipeline, IProgress<PipelineProgress> progress,
                                      Func<IReadOnlyList<string>, IReadOnlyList<SampleShape>> candidates, StemCache cache, CancellationToken ct)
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
        var result = pipeline.Run(mix, progress, refine, stems, ct);
        if (stems is null) cache.Save(hash, result.DrumStem, result.Kit, result.TranscribedHits);
        else if (stems.TranscribedHits is null)
            TranscribedHitsFile.Write(Path.Combine(legacy ? outDir : cache.Folder(hash), TranscribedHitsFile.Name), result.TranscribedHits);
        var session = new ProjectSession(audioPath, outDir, result, refine, candidates, cache, hash);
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

    /// <summary>
    /// The samples a lane plays for the whole song. None means Closest: the one-shot closest to the
    /// lane's hits now is picked again and fixed (it does not change as hits change).
    /// </summary>
    public void SetLaneSamples(string lane, IReadOnlyList<string> files)
    {
        _ = SampleRefinement.DrumLanesOf(lane);     // validates the lane
        lock (_gate)
        {
            string? closest = files.Count == 0 ? Closest(lane)?.Path : null;
            Edit(files.Count == 0 ? $"Use the closest {lane} sample" : $"Pick {lane} sample", () =>
            {
                if (files.Count > 0) { Refine.LaneSamples[lane] = files.ToList(); return; }
                Refine.LaneSamples.Remove(lane);
                if (closest is not null) Refine.AutoSamples[lane] = closest;
                else Refine.AutoSamples.Remove(lane);
            });
        }
    }

    /// <summary>Adds a hit at <paramref name="time"/> on a sample lane (kick, snare, clap, hat, ...).</summary>
    public void AddHit(string lane, double time) => Edit($"Add {lane} hit", () => Correct(lane, time, add: true));

    /// <summary>Removes the hit nearest <paramref name="time"/> on a sample lane.</summary>
    public void RejectHit(string lane, double time) => Edit($"Remove {lane} hit", () => Correct(lane, time, add: false));

    /// <summary>Moves a hit: the old place is removed and the new one added, as one undo step.</summary>
    public void MoveHit(string lane, double from, double to) => Edit($"Move {lane} hit", () =>
    {
        Correct(lane, from, add: false);
        Correct(lane, to, add: true);
    });

    private void Correct(string lane, double time, bool add)
    {
        var fixes = Fixes(lane);
        var (keep, drop) = add ? (fixes.Add, fixes.Reject) : (fixes.Reject, fixes.Add);
        drop.RemoveAll(t => Math.Abs(t - time) <= 0.035);
        if (!add) fixes.Confirm.RemoveAll(t => Math.Abs(t - time) <= 0.035);
        if (!keep.Any(t => Math.Abs(t - time) <= 0.035)) keep.Add(time);
    }

    private LaneCorrections Fixes(string lane)
    {
        _ = SampleRefinement.DrumLanesOf(lane);
        if (!Refine.Corrections.TryGetValue(lane, out var fixes))
            Refine.Corrections[lane] = fixes = new LaneCorrections();
        return fixes;
    }

    /// <summary>Confirms a detected hit: it stays as it is and Autofill may learn from it.</summary>
    public void ConfirmHit(string lane, double time) => Edit($"Confirm {lane} hit", () =>
    {
        var fixes = Fixes(lane);
        if (!fixes.Confirm.Any(t => Math.Abs(t - time) <= 0.002)) fixes.Confirm.Add(time);
    });

    /// <summary>Confirms every hit of a lane (or of every lane) now in [start, end]: the user has checked them by ear.</summary>
    public int ConfirmWindow(double start, double end, string? lane = null)
    {
        lock (_gate)
        {
            var open = Hits.Where(h => !h.Confirmed && !h.Silent && h.Time >= start && h.Time <= end
                                       && (lane is null || SampleRefinement.SampleLaneOf(h.Lane).Equals(lane, StringComparison.OrdinalIgnoreCase))).ToList();
            if (open.Count == 0) return 0;
            Edit($"Confirm {open.Count} {lane ?? ""} hits in {Clock(start)}-{Clock(end)}".Replace("  ", " "), () =>
            {
                foreach (var hit in open) Fixes(SampleRefinement.SampleLaneOf(hit.Lane)).Confirm.Add(hit.Time);
            });
            return open.Count;
        }
    }

    public const double MinWindowSeconds = 20, MaxWindowSeconds = 60;

    /// <summary>
    /// Placement, then autofill: the hits now in [start, end] (the user's placements there, and the
    /// transcription's hits they kept) are the examples; every lane with examples is filled in for the
    /// rest of the song, except inside earlier autofill windows. An undo step; the user's own added and
    /// removed hits always win over what it fills in.
    /// </summary>
    public AutofillResult AutofillFrom(double start, double end, string? lane = null)
    {
        if (end - start < MinWindowSeconds - 0.01 || end - start > MaxWindowSeconds + 0.01)
            throw new ArgumentException($"Pick a window of {MinWindowSeconds:0} to {MaxWindowSeconds:0} seconds (this one is {end - start:0.#} s).");
        lock (_gate)
        {
            var groupLanes = Sounds?.NamedLanes() ?? [];
            var placements = Hits.Where(h => h.Time >= start && h.Time <= end && !h.Silent && h.Confirmed)
                .Select(h => new Placement(SampleRefinement.SampleLaneOf(h.Lane), h.Time))
                .Where(p => !groupLanes.Contains(p.Lane) && (lane is null || p.Lane.Equals(lane, StringComparison.OrdinalIgnoreCase))).ToList();
            if (placements.Count == 0)
                throw new ArgumentException("Autofill learns only from confirmed hits: place hits in the window, or check the detected ones and press the lane's Confirm.");
            _drumMel ??= MelFeatures.Compute(Drums);
            _clips ??= ClipExtractor.Extract(Drums);
            // The other instruments' own drum lanes are never replaced by this lane's autofill.
            var keep = Instruments.Where(l => lane is not null && !l.Equals(lane, StringComparison.OrdinalIgnoreCase)).Select(SoundBoard.LaneOf).ToList();
            var result = Autofill.Run(_clips, _drumMel, placements, start, end, Hits, keep: keep);
            if (result.Lanes.Count == 0)
                throw new ArgumentException(lane is null ? "Each lane needs at least two confirmed hits in the window to fill from."
                                                         : $"{lane} needs at least two confirmed hits in the window to fill from.");
            Edit($"Autofill {lane ?? "all lanes"} from {Clock(start)}-{Clock(end)}", () => Refine.Autofills.Add(new AutofillRun
            {
                Start = start, End = end, Lanes = result.Lanes.ToList(), Replaces = result.Replaces.ToList(),
                Hits = result.Hits.Select(h => new AutofillHit(h.Lane, h.Time, h.Velocity, h.Confidence, h.Flag)).ToList(),
            }));
            return result;
        }
    }

    private static string Clock(double seconds) => $"{(int)seconds / 60}:{seconds % 60:00}";

    // ---- Instruments -------------------------------------------------------------------------

    /// <summary>The lanes shown and played, in the user's order (every lane in a project from before instruments).</summary>
    public IReadOnlyList<string> Instruments => Refine.Instruments ?? SampleRefinement.LaneNames.ToList();

    /// <summary>Adds a lane (kick, snare, hat, ...); its sample is picked automatically from the closest one-shot.</summary>
    public void AddInstrument(string lane)
    {
        _ = SampleRefinement.DrumLanesOf(lane);
        lane = lane.ToLowerInvariant();
        if (Instruments.Contains(lane)) return;
        lock (_gate)
        {
            string? pick = Refine.LaneSamples.ContainsKey(lane) ? null : Closest(lane)?.Path;
            Edit($"Add {lane}", () =>
            {
                Refine.Instruments = [.. Instruments, lane];
                if (pick is not null) Refine.AutoSamples[lane] = pick;
            });
        }
    }

    /// <summary>Per lane: whether its hits for the whole song start from the transcription (null: not asked yet).</summary>
    public bool? LaneDetect(string lane) =>
        Refine.Instruments is null ? true
        : Refine.Detect.TryGetValue(lane, out bool on) ? on
        : Refine.AutoDetect;

    public void SetLaneDetect(string lane, bool on)
    {
        _ = SampleRefinement.DrumLanesOf(lane);
        Edit(on ? $"Use detected {lane} hits" : $"Clear detected {lane} hits", () => Refine.Detect[lane.ToLowerInvariant()] = on);
    }

    /// <summary>Hides a lane; its hits, fixes and sample choice stay saved for when it is added back.</summary>
    public void RemoveInstrument(string lane)
    {
        if (!Instruments.Contains(lane, StringComparer.OrdinalIgnoreCase)) return;
        Edit($"Remove {lane}", () => Refine.Instruments = Instruments.Where(l => !l.Equals(lane, StringComparison.OrdinalIgnoreCase)).ToList());
    }

    /// <summary>The answer to "auto-detect the whole song?": the transcription's hits for the instruments, or an empty grid.</summary>
    public void SetAutoDetect(bool on) =>
        Edit(on ? "Auto-detect the whole song" : "Start with an empty grid", () =>
        {
            foreach (string lane in Instruments) Refine.Detect[lane] = on;
        });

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

    // ---- Sound groups ------------------------------------------------------------------------

    /// <summary>
    /// Groups the drum stem's hits by sound (first time only; later the saved groups are used) and
    /// gives each group the closest drum one-shot unless the user picked one.
    /// </summary>
    public SoundBoard EnsureSounds()
    {
        lock (_gate)
        {
            if (Sounds is null)
            {
                Sounds = SoundBoard.Build(Drums);
                Sounds.AutoPickSamples(_candidates);
                Recompute();
                SaveFiles();
            }
            return Sounds;
        }
    }

    /// <summary>Applies one change to the sound groups as an undo step.</summary>
    public void ChangeSounds(string label, Action<SoundBoard> change)
    {
        var board = EnsureSounds();
        Edit(label, () =>
        {
            change(board);
            board.AutoPickSamples(_candidates);
            // Naming a group for a lane adds that lane to the project.
            if (Refine.Instruments is { } instruments)
                foreach (string lane in board.NamedLanes().Where(l => !instruments.Contains(l, StringComparer.OrdinalIgnoreCase)))
                    instruments.Add(lane.ToLowerInvariant());
        });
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

    private HistoryEntry Capture(string label) => new(label, Refine.ToJson(), Sounds?.ToJson());

    private void Restore(HistoryEntry entry)
    {
        var levels = Refine.Levels;           // levels are not part of the history
        Refine = RefineFile.Parse(entry.Refine);
        Refine.Levels = levels;
        Refine.SongPath = AudioPath;
        Sounds = entry.Sounds is null ? null : SoundBoard.FromJson(entry.Sounds, Drums, Sounds);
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

    /// <summary>
    /// The hits from the user's decisions: the transcription (when auto-detect is on) with the autofills
    /// and their added and removed hits, snapped to the grid, then the lanes named by sound groups taken
    /// from the groups; only the project's instruments are kept.
    /// </summary>
    private void Recompute()
    {
        var plain = Plan().Select(p => p with { Samples = new Dictionary<string, IReadOnlyList<string>>() }).ToList();
        _baseHits = GridQuantizer.Snap(SampleRefinement.ApplyManualCorrections(WithAutofills(), Refine.Corrections, plain), Grid);
        var hits = _baseHits;
        if (Sounds is not null && Sounds.NamedLanes().Count > 0)
        {
            var replaced = Sounds.NamedLanes().SelectMany(SampleRefinement.DrumLanesOf).ToHashSet();
            hits = _baseHits.Where(h => !replaced.Contains(h.Lane))
                .Concat(GridQuantizer.Snap(Sounds.ToHits(), Grid))
                .OrderBy(h => h.OutputTime).ThenBy(h => h.Lane).ToList();
        }
        var shown = Instruments.ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Confirmed(DrumHit h) =>
            h.Flag is "user-added" or "sound-group"
            || (Refine.Corrections.TryGetValue(SampleRefinement.SampleLaneOf(h.Lane), out var fixes) && fixes.Confirm.Any(t => Math.Abs(t - h.Time) <= 0.035));
        Hits = hits.Where(h => shown.Contains(SampleRefinement.SampleLaneOf(h.Lane)))
            .Select(h => Confirmed(h) ? h with { Confirmed = true } : h).ToList();
    }

    /// <summary>The transcription's hits, unless the user chose to start with an empty grid (or has not chosen yet).</summary>
    private IReadOnlyList<DrumHit> Detected => V1Hits.Where(h => LaneDetect(SampleRefinement.SampleLaneOf(h.Lane)) == true).ToList();

    /// <summary>The transcription with each autofill applied in turn; earlier windows are never filled over.</summary>
    private List<DrumHit> WithAutofills()
    {
        var hits = Detected.ToList();
        var kept = new List<(double Start, double End)>();
        foreach (var run in Refine.Autofills)
        {
            kept.Add((run.Start, run.End));
            bool Fillable(double t) => !kept.Any(w => t >= w.Start - 0.035 && t <= w.End + 0.035);
            hits = hits.Where(h => !(run.Replaces.Contains(h.Lane) && Fillable(h.Time)))
                .Concat(run.Hits.Where(h => Fillable(h.Time)).Select(h => new DrumHit(h.Lane, h.Time, h.Velocity, h.Confidence) { Flag = h.Flag }))
                .ToList();
        }
        return hits;
    }

    public List<SectionPlan> Plan() => Refine.ToPlan(Grid, Mix.DurationSeconds);

    // ---- Samples -------------------------------------------------------------------------

    /// <summary>What a lane plays: the user's pick for the whole song, else the closest drum one-shot to the lane's hits.</summary>
    public (IReadOnlyList<string> Files, bool Auto) LaneSamples(string lane)
    {
        lock (_gate)
        {
            if (Refine.LaneSamples.TryGetValue(lane, out var files) && files.Count > 0) return (files, false);
            if (Refine.AutoSamples.TryGetValue(lane, out string? fixedPick) && File.Exists(fixedPick)) return ([fixedPick], true);
            return Closest(lane) is { } sample ? ([sample.Path], true) : ([], true);
        }
    }

    /// <summary>Library one-shots for a lane, closest to the lane's typical hit first (none when it has no hits).</summary>
    public List<(SampleShape Sample, float Distance)> RankForLane(string lane, int count)
    {
        lock (_gate)
            return LaneShape(lane) is { } shape ? SampleShapes.Rank(shape, _candidates([lane]), count) : [];
    }

    private SampleShape? Closest(string lane)
    {
        var hits = ReferenceHits(lane);
        string key = $"{hits.Count}:{hits.Sum(h => h.Time):F3}";
        if (_closest.TryGetValue(lane, out var cached) && cached.Key == key) return cached.Sample;
        var shape = LaneShape(lane);
        var sample = shape is null ? null : SampleShapes.Rank(shape, _candidates([lane]), 1).Select(r => r.Sample).FirstOrDefault();
        _closest[lane] = (key, sample);
        return sample;
    }

    /// <summary>
    /// The hits that say what a lane sounds like: its own once it has a few (8), else the transcription's
    /// for that lane (on an empty grid), so the pick does not jump while the first hits are placed.
    /// </summary>
    private List<DrumHit> ReferenceHits(string lane)
    {
        var own = Hits.Where(h => SampleRefinement.SampleLaneOf(h.Lane) == lane && !h.Silent).ToList();
        if (own.Count >= 8) return own;
        var detected = V1Hits.Where(h => SampleRefinement.SampleLaneOf(h.Lane) == lane).ToList();
        return detected.Count > 0 ? detected : own;
    }

    /// <summary>
    /// The lane's typical hit as a sound description: the medoid of up to 150 of its hits, spread
    /// over the song, each described from the drum stem the same way sound groups are.
    /// </summary>
    private float[]? LaneShape(string lane)
    {
        var times = ReferenceHits(lane).Select(h => h.Time).ToList();
        if (times.Count == 0) return null;
        if (times.Count > 150) times = Enumerable.Range(0, 150).Select(i => times[(int)((long)i * times.Count / 150)]).ToList();
        _drumMel ??= MelFeatures.Compute(Drums);
        var shapes = times.Select(t => ClipExtractor.Shape(_drumMel, t)).ToList();
        return shapes[SoundGroups.Describe(-1, Enumerable.Range(0, shapes.Count).ToList(), shapes).Medoid];
    }

    // ---- Files ---------------------------------------------------------------------------

    private void SaveFiles()
    {
        Refine.Save(RefinePath);
        if (Sounds is not null) Sounds.Save(SoundsPath);
        else if (File.Exists(SoundsPath)) File.Delete(SoundsPath);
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
