using System.Text.Json;
using AHS.Core.Audio;
using AHS.Core.Beats;
using AHS.Core.Drums;
using AHS.Core.Midi;
using AHS.Core.Pipeline;
using AHS.Core.Refinement;

namespace AHS.Server;

/// <summary>
/// One open song and its project: the audio, stems and beat grid, plus everything the user decides
/// (saved in the song's output folder as refine.json). Every hit is placed by the user; the hits are
/// worked out from the saved state every time, so undoing a step (the app's <c>ProjectHistory</c>,
/// over every file of the project) is putting the files back and calling <see cref="ReloadFromDisk"/>.
/// </summary>
public sealed partial class ProjectSession
{
    private readonly object _gate = new();
    private readonly StemCache _cache;
    private ProjectSession(string audioPath, string outDir, DrumPipelineResult result, RefineFile refine, StemCache cache, string hash, bool unsaved = false)
    {
        Damaged = ProjectFormat.DamagedParts(outDir);      // before anything is written
        _cache = cache;
        Hash = hash;
        AudioPath = audioPath;
        OutDir = outDir;
        Mix = result.Mix;
        DetectedGrid = result.Alignment.Grid;
        // The stems stay in the shared cache and are read when a feature needs one (a project without
        // stems has none: the song stands in for the drums).
        // Stems that could not be saved stay in memory; what the cache has is from before.
        bool cached = !unsaved && cache.Has(hash);
        _unsavedDrums = unsaved ? result.DrumStem : null;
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
        KeptSamples.Mend(outDir, Refine);
        Timing = LoadTiming() ?? LiftOsuTiming();
        Grid = Timing?.ToBeatGrid(Mix.DurationSeconds) ?? DetectedGrid;
        if (Timing is not null) SaveTiming();
        if (Refine.Sections is not { Count: > 0 }) Refine.Sections = SectionsOfTheMap();
        Migrate();
        DropRetiredFiles();
        Recompute();
    }

    private static Func<string, AudioBuffer> FromKit(AHS.Core.Separation.StemSet kit) => name => kit[name];

    /// <summary>The key of the song's stems in the shared cache: SHA-256 of its file, and "-osu" where it starts elsewhere than it did before (<see cref="RefineFile.StartsAsOsu"/>).</summary>
    public string Hash { get; }

    public string AudioPath { get; }
    /// <summary>Where the song was imported from, if AHS looks there (<see cref="AHS.Core.IO.PathRule"/>).</summary>
    public string? SourcePath => AHS.Core.IO.PathRule.Allows(Refine.SourcePath, OutDir) ? Refine.SourcePath : null;
    /// <summary>What the project refers to that this computer does not have (samples, plug-ins), for the message after opening.</summary>
    public IReadOnlyList<string> OpenNotes { get; private set; } = [];
    /// <summary>The files it was opened without, as they were damaged (<see cref="ProjectFormat.About"/>).</summary>
    public IReadOnlyList<DamagedPart> Damaged { get; }
    /// <summary>The song's folder in the shared stem cache (its stems, and the waveform peaks made from them).</summary>
    public string StemFolder => _cache.Folder(Hash);
    /// <summary>A stem's file in the shared cache and the factor that restores its level ("drums", "kit_snare"); null when it is not cached.</summary>
    public (string Path, double Gain)? StemFile(string name) => _cache.FileOf(Hash, name);
    public string OutDir { get; }
    public AudioBuffer Mix { get; }
    /// <summary>The grid the editor shows and snaps to while drawing and dragging: the project's timing, else the detected beats.</summary>
    public BeatGrid Grid { get; private set; }
    /// <summary>The beat grid detected in the song (checked against the drum attacks).</summary>
    public BeatGrid DetectedGrid { get; }
    /// <summary>The project's timing in osu!'s terms, or null while it follows the detected beats.</summary>
    public TimingMap? Timing { get; private set; }
    internal const string TimingName = "timing.json";
    public string TimingPath => Path.Combine(OutDir, TimingName);
    private readonly Func<AudioBuffer> _drums;
    /// <summary>The drum stem when it could not be saved: it is nowhere else.</summary>
    private readonly AudioBuffer? _unsavedDrums;
    /// <summary>The drum stem, decoded when read (see <see cref="LazyStems"/>).</summary>
    public AudioBuffer Drums => _drums();
    public LazyStems Kit { get; }
    /// <summary>The kit stems' onsets (for projects from before placed-only hits: the old transcription, read by their upgrade).</summary>
    public IReadOnlyList<DrumHit> V1Hits { get; }
    public RefineFile Refine { get; private set; }
    /// <summary>The song's hits: every lane's placed hits, each with its lane and note.</summary>
    public List<DrumHit> Hits { get; private set; } = [];
    public string RefinePath => Path.Combine(OutDir, RefineFile.DefaultName);

    /// <summary>What the latest edit was ("Move kick hit"); null before the first since the project opened.</summary>
    public string? LastEdit { get; private set; }

    /// <summary>Runs the pipeline (reusing saved stems when they exist) and opens the result.</summary>
    public static ProjectSession Open(string audioPath, string outDir, DrumPipeline pipeline, IProgress<PipelineProgress> progress,
                                      StemCache cache, CancellationToken ct) =>
        Open(audioPath, outDir, pipeline.SplitsKit, (mix, stems, separate, grid) => pipeline.Run(mix, progress, stems, ct, separate: separate, knownGrid: grid), progress, cache);

    /// <param name="run">The pipeline: the song, its saved stems, whether to separate it without them, its known grid.</param>
    internal static ProjectSession Open(string audioPath, string outDir, bool splitsKit, Func<AudioBuffer, PrecomputedStems?, bool, BeatGrid?, DrumPipelineResult> run,
                                        IProgress<PipelineProgress> progress, StemCache cache)
    {
        Directory.CreateDirectory(outDir);
        progress.Report(new PipelineProgress("Read the song", 0));
        string refinePath = Path.Combine(outDir, RefineFile.DefaultName);
        bool existed = File.Exists(refinePath);
        var refine = existed ? RefineFile.Load(refinePath) : new RefineFile { FormatVersion = ProjectFormat.Current };
        var (mix, moved) = refine.StartsAsOsu ? AudioFile.ReadSong(audioPath) : (AudioFile.Read(audioPath), false);
        progress.Report(new PipelineProgress("Read the song", 1));
        if (existed) ProjectFormat.Prepare(outDir, refine);
        refine.AudioHash ??= HashOf(audioPath);
        // The same song may start elsewhere in a project from before: what is made from it is kept apart.
        string hash = refine.AudioHash + (moved ? "-osu" : "");
        progress.Report(new PipelineProgress("Read the stems", 0));
        // Names only when the transcription and grid are saved too (nothing to work out again): the
        // stems are decoded later, one at a time, when something reads them.
        var stems = cache.TryLoadNames(hash, needKit: splitsKit) ?? cache.TryLoad(hash, needKit: splitsKit);
        progress.Report(new PipelineProgress("Read the stems", 1, stems is null ? "not separated yet" : null));
        // A project imported without stems separates nothing (stems already in the shared cache are
        // still used: they cost nothing), and leaves the cache without stems; its grid is kept.
        var result = run(mix, stems, !refine.NoStems, stems is null ? cache.LoadGrid(hash) : null);
        // What can't be saved there is made again the next time: the song opens all the same.
        string? unsaved = null;
        if (stems is null && !refine.NoStems)
            try { cache.Save(hash, result.DrumStem, result.Kit, result.TranscribedHits); }
            catch (Exception e)
            {
                unsaved = $"Stems not saved{(e is IOException or UnauthorizedAccessException ? $" ({e.Message.TrimEnd('.', ' ')})" : "")}. The song is separated again next time.";
            }
        try
        {
            if (stems?.Grid is null) cache.SaveGrid(hash, result.Alignment.Grid);
            else if (stems.TranscribedHits is null)
                TranscribedHitsFile.Write(Path.Combine(cache.Folder(hash), TranscribedHitsFile.Name), result.TranscribedHits);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* worked out again the next time */ }
        progress.Report(new PipelineProgress("Project", 0));
        var session = new ProjectSession(audioPath, outDir, result, refine, cache, hash, unsaved is not null);
        if (moved) session.NeedsFormat(ProjectFormat.WithOsuStart);
        if (existed) session.KeepSamples();
        string? missing = existed ? ProjectFormat.MissingSamples(outDir, session.Refine) : null;
        session.OpenNotes = [.. new[] { unsaved, missing, session.Carried?.Note, session.CarriedVolumes?.Note }.OfType<string>()];
        session.SaveFiles();
        progress.Report(new PipelineProgress("Project", 1));
        return session;
    }

    /// <summary>The project's copies of its samples: those it lacks are made, and replaced ones go. It opens whatever comes of that.</summary>
    internal void KeepSamples()
    {
        try
        {
            KeptSamples.KeepAll(this);
            // Open in another window of the app: undo may need them there.
            if (!ProjectHold.IsHeld(OutDir)) KeptSamples.DropReplaced(this);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { /* the next time it opens */ }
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
    public bool HasDrums => Kit.Names.Count > 0 || _unsavedDrums is not null || StemFile("drums") is not null;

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

    /// <summary>
    /// Reads the project's files again (the app's undo put an earlier state back): the refine file
    /// with its levels, and the timing; the hits are worked out again.
    /// </summary>
    public void ReloadFromDisk()
    {
        lock (_gate)
        {
            var (asOsu, format) = (Refine.StartsAsOsu, Refine.FormatVersion);
            Refine = RefineFile.Load(RefinePath);
            Refine.SongPath = AudioPath;
            Refine.StartsAsOsu = asOsu;         // as the song was read
            KeptSamples.Mend(OutDir, Refine);
            Timing = LoadTiming();
            Grid = Timing?.ToBeatGrid(Mix.DurationSeconds) ?? DetectedGrid;
            // The files of a backup from before.
            if (Refine.FormatVersion < 2) CarryPlayedTimes();
            if (Refine.FormatVersion < 3) CarryPlayedVolumes();
            Recompute();
            if (format == ProjectFormat.WithOsuStart) Refine.FormatVersion = format;
            Refine.Save(RefinePath);
            HitsFile.Write(Path.Combine(OutDir, "hits.json"), Hits);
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
    }

    public string ExportMidi()
    {
        lock (_gate)
        {
            string path = Path.Combine(OutDir, "drums.mid");
            DrumMidiWriter.Write(path, [.. Hits.Select(h => h with { Velocity = 1 })], Grid);     // drum hits have no velocity: all full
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
        AHS.Core.IO.AtomicFile.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(hits.Select(h => new Entry(h.Lane, h.Time, h.Velocity, h.Confidence, h.Flag))));

    public static List<DrumHit> Read(string path) =>
        (System.Text.Json.JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(path)) ?? [])
            .Select(e => new DrumHit(e.Lane, e.Time, e.Velocity, e.Confidence) { Flag = e.Flag }).ToList();
}

/// <summary>hits.json, as the CLI writes it.</summary>
public static class HitsFile
{
    /// <summary>Kept: what they learn of a type is learned once.</summary>
    private static readonly System.Text.Json.JsonSerializerOptions Json = new() { WriteIndented = true };

    public static void Write(string path, IEnumerable<DrumHit> hits) =>
        AHS.Core.IO.AtomicFile.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(hits.Select(h => new
        {
            lane = h.Lane.ToString(),
            time = Math.Round(h.Time, 4),
            snapped = h.SnappedTime is null ? (double?)null : Math.Round(h.SnappedTime.Value, 4),
            velocity = Math.Round(h.Velocity, 3),
            confidence = Math.Round(h.Confidence, 3),
            h.Flag,
        }), Json));
}
