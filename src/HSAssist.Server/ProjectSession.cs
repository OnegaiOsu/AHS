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
/// One open song: its audio, stems, beat grid, v1 hits, and the user's sections, samples and fixes
/// (saved as refine.json in the song's output folder). Every edit refits only what it touches and
/// saves at once, so the project survives closing the app.
/// </summary>
public sealed class ProjectSession
{
    private readonly object _gate = new();

    private ProjectSession(string audioPath, string outDir, DrumPipelineResult result, RefineFile refine)
    {
        AudioPath = audioPath;
        OutDir = outDir;
        Mix = result.Mix;
        Grid = result.Alignment.Grid;
        Drums = result.DrumStem;
        Kit = result.Kit;
        V1Hits = result.TranscribedHits;
        Refine = refine;
        _baseHits = result.Hits.ToList();
        string soundsPath = Path.Combine(outDir, SoundBoardFile.DefaultName);
        if (File.Exists(soundsPath)) Sounds = SoundBoard.Load(soundsPath, Drums);
        if (Refine.Sections is not { Count: > 0 })
            Refine.Sections = result.SuggestedSections.Items.Select(s => new SectionEntry
            {
                Name = s.Name, FirstBar = s.FirstBar, LastBar = s.LastBar,
                Samples = new(Refine.Samples ?? [], StringComparer.OrdinalIgnoreCase),
            }).ToList();
        Refine.Samples = null;     // per-section from here on
        _baseHits = SampleRefinement.ApplyManualCorrections(_baseHits, Refine.Corrections, Plan());
        Compose();
    }

    private List<DrumHit> _baseHits;

    public string AudioPath { get; }
    public string OutDir { get; }
    public AudioBuffer Mix { get; }
    public BeatGrid Grid { get; }
    public AudioBuffer Drums { get; }
    public StemSet Kit { get; }
    public IReadOnlyList<DrumHit> V1Hits { get; }
    public RefineFile Refine { get; }
    /// <summary>The song's hits: v1/v2's, with every lane a sound group is named for taken from the groups.</summary>
    public List<DrumHit> Hits { get; private set; } = [];

    /// <summary>The drum hits grouped by sound, once the user has opened the Sounds view.</summary>
    public SoundBoard? Sounds { get; private set; }
    public string SoundsPath => Path.Combine(OutDir, SoundBoardFile.DefaultName);
    public string RefinePath => Path.Combine(OutDir, RefineFile.DefaultName);

    /// <summary>Runs the pipeline (reusing saved stems when they exist) and opens the result.</summary>
    public static ProjectSession Open(string audioPath, string outDir, DrumPipeline pipeline, IProgress<PipelineProgress> progress, CancellationToken ct)
    {
        Directory.CreateDirectory(outDir);
        var mix = AudioFile.Read(audioPath);
        string refinePath = Path.Combine(outDir, RefineFile.DefaultName);
        var refine = File.Exists(refinePath) ? RefineFile.Load(refinePath) : new RefineFile();
        var stems = LoadStems(outDir);
        var result = pipeline.Run(mix, progress, refine, stems, ct);
        if (stems is null) SaveStems(outDir, result);
        if (stems?.TranscribedHits is null) TranscribedHitsFile.Write(Path.Combine(outDir, TranscribedHitsFile.Name), result.TranscribedHits);
        var session = new ProjectSession(audioPath, outDir, result, refine);
        session.Save();
        return session;
    }

    // ---- Sections ------------------------------------------------------------------------

    public void SetSections(IReadOnlyList<SectionEntry> sections)
    {
        lock (_gate)
        {
            _ = new SongSections(sections.Select(s => new Section(s.FirstBar, s.LastBar, s.Name)));   // validates
            Refine.Sections = sections.ToList();
            RefitAll();
        }
    }

    public void SetSamples(int section, string lane, IReadOnlyList<string> files)
    {
        lock (_gate)
        {
            var entry = Refine.Sections![section];
            if (files.Count == 0) entry.Samples.Remove(lane);
            else entry.Samples[lane] = files.ToList();
            RefitOne(section, lane);
        }
    }

    public void SetThreshold(int section, string lane, double? threshold)
    {
        lock (_gate)
        {
            var entry = Refine.Sections![section];
            if (threshold is null) entry.Thresholds.Remove(lane);
            else entry.Thresholds[lane] = threshold.Value;
            RefitOne(section, lane);
        }
    }

    // ---- Fixes ---------------------------------------------------------------------------

    /// <summary>Adds a hit at <paramref name="time"/> on a sample lane (kick, snare, clap, hat, ...).</summary>
    public void AddHit(string lane, double time) => Correct(lane, time, add: true);

    /// <summary>Rejects the hit nearest <paramref name="time"/> on a sample lane.</summary>
    public void RejectHit(string lane, double time) => Correct(lane, time, add: false);

    private void Correct(string lane, double time, bool add)
    {
        lock (_gate)
        {
            if (!Refine.Corrections.TryGetValue(lane, out var fixes))
                Refine.Corrections[lane] = fixes = new LaneCorrections();
            var (keep, drop) = add ? (fixes.Add, fixes.Reject) : (fixes.Reject, fixes.Add);
            drop.RemoveAll(t => Math.Abs(t - time) <= 0.035);
            if (!keep.Any(t => Math.Abs(t - time) <= 0.035)) keep.Add(time);
            RefitOne(SectionIndexAt(time), lane);
        }
    }

    // ---- Refitting -----------------------------------------------------------------------

    private void RefitAll()
    {
        var input = new DrumTranscriptionInput(Drums, Kit);
        var plan = Plan();
        var (hits, _) = SampleRefinement.Refine(input, V1Hits, plan, Refine.Corrections, Refine.KickPitchBank);
        hits = SampleRefinement.ApplyManualCorrections(hits, Refine.Corrections, plan);
        _baseHits = GridQuantizer.Snap(hits, Grid);
        Compose();
        Save();
    }

    /// <summary>Refits one lane in one section and swaps its hits in; everything else stays as it is.</summary>
    private void RefitOne(int section, string lane)
    {
        var plan = Plan();
        var target = plan[section];
        var lanes = SampleRefinement.DrumLanesOf(lane);
        bool InTarget(DrumHit h) => lanes.Contains(h.Lane) && h.Time >= target.Start && h.Time < target.End;

        List<DrumHit> fresh;
        if (target.Samples.TryGetValue(lane, out var files) && files.Count > 0)
        {
            var onlyThis = target with { Samples = new Dictionary<string, IReadOnlyList<string>> { [lane] = files } };
            var (refined, _) = SampleRefinement.Refine(new DrumTranscriptionInput(Drums, Kit), V1Hits, [onlyThis],
                Refine.Corrections, Refine.KickPitchBank);
            fresh = refined.Where(InTarget).ToList();
        }
        else
        {
            // No sample here: v1's hits with the user's fixes.
            fresh = SampleRefinement.ApplyManualCorrections(V1Hits, Refine.Corrections, plan).Where(InTarget).ToList();
        }
        _baseHits = _baseHits.Where(h => !InTarget(h)).Concat(GridQuantizer.Snap(fresh, Grid)).OrderBy(h => h.OutputTime).ToList();
        Compose();
        Save();
    }

    // ---- Sound groups ----------------------------------------------------------------------

    /// <summary>
    /// Groups the drum stem's hits by sound (first time only; later the saved groups are used) and
    /// gives each group the closest library one-shot unless the user picked one.
    /// </summary>
    public SoundBoard EnsureSounds(IReadOnlyList<SampleShape> library)
    {
        lock (_gate)
        {
            if (Sounds is null)
            {
                Sounds = SoundBoard.Build(Drums);
                Sounds.AutoPickSamples(library);
                Sounds.Save(SoundsPath);
                Compose();
                Save();
            }
            return Sounds;
        }
    }

    /// <summary>Applies one change to the sound groups, then rebuilds the hits and saves.</summary>
    public void ChangeSounds(Action<SoundBoard> change, IReadOnlyList<SampleShape> library)
    {
        lock (_gate)
        {
            change(EnsureSounds(library));
            Sounds!.AutoPickSamples(library);
            Sounds.Save(SoundsPath);
            Compose();
            Save();
        }
    }

    /// <summary>Hits = the base hits, except lanes named by a sound group, which come from the groups (snapped to the grid).</summary>
    private void Compose()
    {
        if (Sounds is null || Sounds.NamedLanes().Count == 0)
        {
            Hits = _baseHits.ToList();
            return;
        }
        var replaced = Sounds.NamedLanes().SelectMany(SampleRefinement.DrumLanesOf).ToHashSet();
        Hits = _baseHits.Where(h => !replaced.Contains(h.Lane))
            .Concat(GridQuantizer.Snap(Sounds.ToHits(), Grid))
            .OrderBy(h => h.OutputTime).ThenBy(h => h.Lane).ToList();
    }

    public List<SectionPlan> Plan() => Refine.ToPlan(Grid, Mix.DurationSeconds);

    public int SectionIndexAt(double time)
    {
        var plan = Plan();
        for (int i = 0; i < plan.Count; i++)
            if (time >= plan[i].Start && time < plan[i].End) return i;
        return plan.Count - 1;
    }

    // ---- Files ---------------------------------------------------------------------------

    public void Save()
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
            var render = MixRenderer.Render(mode, Mix, Drums, Hits, Plan(), levels);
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

    private static void SaveStems(string outDir, DrumPipelineResult result)
    {
        AudioFile.WriteWav(Path.Combine(outDir, "drums.wav"), result.DrumStem);
        foreach (string stem in result.Kit.Names)
            AudioFile.WriteWav(Path.Combine(outDir, $"kit_{stem}.wav"), result.Kit[stem]);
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
