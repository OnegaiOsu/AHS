using System.Text.Json;
using HSAssist.Core.Audio;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Midi;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Refinement;

namespace HSAssist.Server;

/// <summary>
/// One open song and its project: the audio, stems and beat grid, plus everything the user decides
/// (saved in the song's output folder as refine.json, with the undo history in history.json). Every
/// hit is placed by the user; the hits are worked out from the saved state every time, so undoing a
/// step is restoring the saved state before it.
/// </summary>
public sealed partial class ProjectSession
{
    /// <summary>The session's own steps are used by the checks; the app's undo is its <c>ProjectHistory</c>, over every file.</summary>
    private const int MaxHistory = 20;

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
        // The stems stay in the shared cache and are read when a feature needs one (a project without
        // stems has none: the song stands in for the drums).
        bool cached = cache.Has(hash);
        var drums = new WeakReference<AudioBuffer>(result.DrumStem);
        _drums = () =>
        {
            lock (drums)
            {
                if (drums.TryGetTarget(out var known) && known.Length > 1) return known;
                var read = cached ? cache.ReadStem(hash, "drums") : Mix;
                drums.SetTarget(read);
                return read;
            }
        };
        // Only stems that are not in the cache are held through the pipeline's result: a lambda that named the result kept
        // every separated stem (hundreds of MB) for as long as the project was open.
        Kit = new LazyStems([.. result.Kit.Names], cached ? name => cache.ReadStem(hash, "kit_" + name) : FromKit(result.Kit));
        V1Hits = result.TranscribedHits;
        Refine = refine;
        Refine.SongPath = audioPath;
        Timing = LoadTiming() ?? LiftOsuTiming();
        Grid = Timing?.ToBeatGrid(Mix.DurationSeconds) ?? DetectedGrid;
        if (Timing is not null) SaveTiming();
        if (Refine.Sections is not { Count: > 0 })
            Refine.Sections = result.SuggestedSections.Value.Items
                .Select(s => new SectionEntry { Name = s.Name, FirstBar = s.FirstBar, LastBar = s.LastBar }).ToList();
        LoadHistory();
        Migrate();
        DropRetiredFiles();
        Recompute();
    }

    private static Func<string, AudioBuffer> FromKit(HSAssist.Core.Separation.StemSet kit) => name => kit[name];

    /// <summary>SHA-256 of the song's file: the key of its stems in the shared cache.</summary>
    public string Hash { get; }

    public string AudioPath { get; }
    /// <summary>What the project refers to that this computer does not have (samples, plug-ins), for the message after opening.</summary>
    public IReadOnlyList<string> OpenNotes { get; private set; } = [];
    /// <summary>The song's folder in the shared stem cache (its stems, and the waveform peaks made from them).</summary>
    public string StemFolder => _cache.Folder(Hash);
    /// <summary>A stem's file in the shared cache and the factor that restores its level ("drums", "kit_snare"); null when it is not cached.</summary>
    public (string Path, double Gain)? StemFile(string name) => _cache.FileOf(Hash, name);
    public string OutDir { get; }
    public AudioBuffer Mix { get; }
    /// <summary>The grid the editor shows and hits snap to: the project's timing, else the detected beats.</summary>
    public BeatGrid Grid { get; private set; }
    /// <summary>The beat grid detected in the song (checked against the drum attacks).</summary>
    public BeatGrid DetectedGrid { get; }
    /// <summary>The project's timing in osu!'s terms, or null while it follows the detected beats.</summary>
    public TimingMap? Timing { get; private set; }
    public string TimingPath => Path.Combine(OutDir, "timing.json");
    private readonly Func<AudioBuffer> _drums;
    /// <summary>The drum stem, decoded when read (see <see cref="LazyStems"/>).</summary>
    public AudioBuffer Drums => _drums();
    public LazyStems Kit { get; }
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
        progress.Report(new PipelineProgress("Read the song", 0));
        var mix = AudioFile.Read(audioPath);
        progress.Report(new PipelineProgress("Read the song", 1));
        string refinePath = Path.Combine(outDir, RefineFile.DefaultName);
        bool existed = File.Exists(refinePath);
        var refine = existed ? RefineFile.Load(refinePath) : new RefineFile { FormatVersion = ProjectFormat.Current };
        if (existed) ProjectFormat.Prepare(outDir, refine);
        var notes = existed ? ProjectFormat.MissingThings(outDir, refine) : [];
        refine.AudioHash ??= HashOf(audioPath);
        string hash = refine.AudioHash;
        progress.Report(new PipelineProgress("Read the stems", 0));
        // Names only when the transcription and grid are saved too (nothing to work out again): the
        // stems are decoded later, one at a time, when something reads them. A project without
        // sections still needs them all (its sections are suggested from them).
        bool needAudio = !File.Exists(refinePath) || refine.Sections is not { Count: > 0 };
        var stems = (needAudio ? null : cache.TryLoadNames(hash, needKit: pipeline.SplitsKit)) ?? cache.TryLoad(hash, needKit: pipeline.SplitsKit);
        progress.Report(new PipelineProgress("Read the stems", 1, stems is null ? "not separated yet" : null));
        // A project imported without stems separates nothing (stems already in the shared cache are
        // still used: they cost nothing), and leaves the cache without stems; its grid is kept.
        var result = pipeline.Run(mix, progress, stems, ct, separate: !refine.NoStems, knownGrid: stems is null ? cache.LoadGrid(hash) : null);
        if (stems is null && !refine.NoStems) cache.Save(hash, result.DrumStem, result.Kit, result.TranscribedHits);
        if (stems?.Grid is null) cache.SaveGrid(hash, result.Alignment.Grid);
        else if (stems.TranscribedHits is null)
            TranscribedHitsFile.Write(Path.Combine(cache.Folder(hash), TranscribedHitsFile.Name), result.TranscribedHits);
        progress.Report(new PipelineProgress("Project", 0));
        var session = new ProjectSession(audioPath, outDir, result, refine, cache, hash);
        session.OpenNotes = notes;
        session.SaveFiles();
        progress.Report(new PipelineProgress("Project", 1));
        return session;
    }

    /// <summary>A session over a result already worked out, with no models run (tests).</summary>
    internal static ProjectSession FromResult(string audioPath, string outDir, DrumPipelineResult result, RefineFile refine, StemCache cache) =>
        new(audioPath, outDir, result, refine, cache, refine.AudioHash ?? "test");

    public static string HashOf(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    }

    /// <summary>
    /// A file the player streams (song, nodrums, drums, kit_*) and the factor that restores its level:
    /// FLAC in the shared stem cache.
    /// </summary>
    public (string Path, double Gain)? PlaybackAudio(string name)
    {
        // Without a drum stem the song plays whole: none to take out or play (nor a cache under this song).
        if (name is "nodrums" or "drums" && !HasDrums) return name == "nodrums" ? PlaybackAudio("song") : null;
        Func<AudioBuffer>? make = name switch
        {
            "song" => () => Mix,
            "nodrums" => () => Subtract(Mix, Drums),
            "drums" => () => Drums,
            _ when name.StartsWith("kit_") && Kit.Names.Contains(name[4..], StringComparer.OrdinalIgnoreCase) => () => Kit[name[4..]],
            _ => null,
        };
        if (make is null) return null;
        // Songs that are not at the stems' 44.1 kHz were cached with the drums taken out at the wrong places: another name, made anew.
        if (name == "nodrums" && Mix.SampleRate != StemRate)
        {
            _cache.Drop(Hash, "nodrums");
            name = $"nodrums-{Mix.SampleRate}";
        }
        return _cache.Playback(Hash, name, make);
    }

    /// <summary>The rate every separation model works at, so every stem's.</summary>
    private const int StemRate = 44100;

    /// <summary>The song has a drum stem (separated with or without the kit split).</summary>
    public bool HasDrums => Kit.Names.Count > 0 || StemFile("drums") is not null;

    /// <summary>
    /// What the engine plays as the song ("song", or "nodrums" without its drums), made from what is in memory:
    /// a name for it that changes when it does, and how to make it. No FLAC is written and read back for it.
    /// </summary>
    public (string Key, Func<AudioBuffer> Make) SongAudio(string name) =>
        name == "nodrums" && HasDrums
            ? ($"nodrums|{Hash}|{Mix.Length}|{Mix.SampleRate}|{(StemFile("drums") is { } file ? new FileInfo(file.Path).LastWriteTimeUtc.Ticks : 0)}", () => Subtract(Mix, Drums))
            : ($"song|{Hash}|{Mix.Length}|{Mix.SampleRate}", () => Mix);

    /// <summary>The song without its drum stem; the stem is brought to the song's sample rate first (stems are always 44.1 kHz).</summary>
    internal static AudioBuffer Subtract(AudioBuffer mix, AudioBuffer drums)
    {
        var stereo = mix.ToStereo();
        var d = Resampler.Resample(drums, stereo.SampleRate).ToStereo();
        return new AudioBuffer(stereo.SampleRate, stereo.Channels.Select((ch, c) =>
        {
            var left = (float[])ch.Clone();
            var drum = d.Channels[c];
            for (int i = 0, n = Math.Min(left.Length, drum.Length); i < n; i++) left[i] -= drum[i];
            return left;
        }).ToArray());
    }

    // ---- Undo ----------------------------------------------------------------------------

    /// <summary>Just before an edit of the project's hits, lanes or sections (the app's history closes the step before it).</summary>
    public event Action? BeforeEdit;

    public bool Undo() => Step(_undo, _redo);

    public bool Redo() => Step(_redo, _undo);

    /// <summary>
    /// Reads the project's files again (the app's undo put an earlier state back): the refine file
    /// with its levels, and the timing; the hits are worked out again.
    /// </summary>
    public void ReloadFromDisk()
    {
        lock (_gate)
        {
            Refine = RefineFile.Load(RefinePath);
            Refine.SongPath = AudioPath;
            _undo.Clear();      // its own steps no longer match the files
            _redo.Clear();
            Timing = LoadTiming();
            Grid = Timing?.ToBeatGrid(Mix.DurationSeconds) ?? DetectedGrid;
            Recompute();
            Refine.Save(RefinePath);
            HitsFile.Write(Path.Combine(OutDir, "hits.json"), Hits);
        }
    }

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
        Refine.FormatVersion = ProjectFormat.Current;       // steps saved before versions existed carry none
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
        HSAssist.Core.IO.AtomicFile.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(hits.Select(h => new Entry(h.Lane, h.Time, h.Velocity, h.Confidence, h.Flag))));

    public static List<DrumHit> Read(string path) =>
        (System.Text.Json.JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(path)) ?? [])
            .Select(e => new DrumHit(e.Lane, e.Time, e.Velocity, e.Confidence) { Flag = e.Flag }).ToList();
}

/// <summary>hits.json, as the CLI writes it.</summary>
public static class HitsFile
{
    public static void Write(string path, IEnumerable<DrumHit> hits) =>
        HSAssist.Core.IO.AtomicFile.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(hits.Select(h => new
        {
            lane = h.Lane.ToString(),
            time = Math.Round(h.Time, 4),
            snapped = h.SnappedTime is null ? (double?)null : Math.Round(h.SnappedTime.Value, 4),
            velocity = Math.Round(h.Velocity, 3),
            confidence = Math.Round(h.Confidence, 3),
            h.Flag,
        }), new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
}
