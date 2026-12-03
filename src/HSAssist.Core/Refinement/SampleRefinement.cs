using System.Text.Json;
using System.Text.Json.Serialization;
using HSAssist.Core.Audio;
using HSAssist.Core.Drums;
using HSAssist.Core.Separation;

namespace HSAssist.Core.Refinement;

/// <summary>The user's corrections for one lane, in seconds of the original audio (they apply in whichever section holds them).</summary>
public sealed class LaneCorrections
{
    [JsonPropertyName("add")] public List<double> Add { get; init; } = [];
    [JsonPropertyName("reject")] public List<double> Reject { get; init; } = [];
    /// <summary>Detected hits the user confirmed (by their heard time).</summary>
    [JsonPropertyName("confirm")] public List<double> Confirm { get; init; } = [];
}

/// <summary>Per-song corrections, keyed by lane name (kick, snare, clap, hat, openhat, crash, ride, tom).</summary>
public sealed class SongCorrections : Dictionary<string, LaneCorrections>
{
    public SongCorrections() : base(StringComparer.OrdinalIgnoreCase) { }

    public static SongCorrections Load(string path) =>
        JsonSerializer.Deserialize<SongCorrections>(File.ReadAllText(path)) ?? new SongCorrections();
}

/// <summary>What the refinement did to one lane, for the run report.</summary>
public sealed record LaneRefinementReport(string Section, string Lane, string Stem, int Templates, int V1Hits, int RefinedHits,
                                          int Added, int Rejected, double Threshold, double? SampleMatch, int SampleOnly);

/// <summary>One section's span in seconds and the samples (and optional fixed thresholds) its lanes use.</summary>
public sealed record SectionPlan(string Name, double Start, double End,
                                 IReadOnlyDictionary<string, IReadOnlyList<string>> Samples,
                                 IReadOnlyDictionary<string, double>? Thresholds = null);

/// <summary>
/// v2's sample-guided stage. For each lane the user gave samples for, the samples' templates are
/// fitted (semi-adaptive NMFD) to that lane's own kit stem, starting from v1's hits on the lane; the
/// lane's hits are then v1's hits (dropped only where neither the fit nor the stem shows a hit),
/// strong new peaks with a clear attack in the
/// stem (only when the sample sounds like the lane's hits), and the user's locks. Lanes without
/// samples keep v1's hits untouched.
/// </summary>
public static class SampleRefinement
{
    /// <param name="Replaces">v1 lanes this lane takes over (its seeds, and what it replaces).</param>
    /// <param name="KeepV1Lane">Use the lane v1 gave a matching hit (open or closed hat, which tom);
    /// otherwise every hit goes to the first lane in <paramref name="Replaces"/>.</param>
    private sealed record Setup(DrumLane[] Replaces, string Stem, int MinGapFrames, bool KeepV1Lane);

    private static readonly Dictionary<string, Setup> LaneSetup = new(StringComparer.OrdinalIgnoreCase)
    {
        ["kick"] = new([DrumLane.Kick], "kick", 5, false),
        ["snare"] = new([DrumLane.Snare], "snare", 5, false),
        ["clap"] = new([DrumLane.Clap, DrumLane.Snare], "snare", 5, false),   // EDM claps come out of v1 as snares
        ["hat"] = new([DrumLane.ClosedHat, DrumLane.OpenHat], "hh", 3, true),
        ["openhat"] = new([DrumLane.OpenHat], "hh", 5, false),
        ["crash"] = new([DrumLane.Crash], "crash", 8, false),
        ["ride"] = new([DrumLane.Ride], "ride", 3, false),
        ["tom"] = new([DrumLane.MidTom, DrumLane.LowTom, DrumLane.HighTom], "toms", 4, true),
    };

    // A v1 hit with a clear attack (within 12 dB of the stem's loud hits) helps set what a typical hit
    // is; a hit v1 did not find must be that loud and rise 6 dB over what rang before (v1's hat rule).
    private const double ClearLevelDb = -12;
    private const double NewHitRiseDb = 6;
    // A v1 hit stays while its stem shows any real attack there (3 dB rise, within 45 dB of the loud hits).
    private const double KeepRiseDb = 3;
    private const double KeepLevelDb = -45;

    public static IReadOnlyCollection<string> LaneNames => LaneSetup.Keys;

    /// <summary>The drum lanes a sample lane takes over (e.g. "hat" covers closed and open hats).</summary>
    public static IReadOnlyList<DrumLane> DrumLanesOf(string lane) =>
        LaneSetup.TryGetValue(lane, out var setup) ? setup.Replaces : throw new ArgumentException($"Unknown lane '{lane}'.");

    /// <summary>The sample lane a drum lane belongs to when nothing more specific is set (Clap and Snare: "snare").</summary>
    public static string SampleLaneOf(DrumLane lane) => lane switch
    {
        DrumLane.Kick => "kick",
        DrumLane.Snare => "snare",
        DrumLane.Clap => "clap",
        DrumLane.ClosedHat => "hat",
        DrumLane.OpenHat => "openhat",
        DrumLane.Crash => "crash",
        DrumLane.Ride => "ride",
        _ => "tom",
    };

    /// <summary>
    /// The user's fixes on lanes that have no sample in a section: a reject removes the hit within
    /// 35 ms, an add places a hit at that time. (Lanes with samples take their fixes inside the fit.)
    /// </summary>
    public static List<DrumHit> ApplyManualCorrections(IReadOnlyList<DrumHit> hits, SongCorrections corrections, IReadOnlyList<SectionPlan> plan)
    {
        var result = hits.ToList();
        foreach (var (lane, fixes) in corrections)
        {
            if (!LaneSetup.TryGetValue(lane, out var setup)) continue;
            bool Sampled(double t) => plan.Any(s => t >= s.Start && t < s.End && s.Samples.TryGetValue(lane, out var files) && files.Count > 0);
            foreach (double t in fixes.Reject.Where(t => !Sampled(t)))
                result.RemoveAll(h => setup.Replaces.Contains(h.Lane) && Math.Abs(h.Time - t) <= 0.035);
            foreach (double t in fixes.Add.Where(t => !Sampled(t)))
                if (!result.Any(h => setup.Replaces.Contains(h.Lane) && Math.Abs(h.Time - t) <= 0.035))
                    result.Add(new DrumHit(setup.Replaces[0], t, 0.8, 1) { Flag = "user-added" });
        }
        return result.OrderBy(h => h.Time).ThenBy(h => h.Lane).ToList();
    }

    /// <summary>
    /// Refines every section and lane the plan gives samples for. Each one is fitted on its own:
    /// the lane's kit stem cut to the section (with a 0.3 s margin so edge hits keep their context),
    /// seeded with v1's hits in the section, then the user's fixes inside the section are applied.
    /// v1's hits stay wherever a lane has no sample.
    /// </summary>
    /// <param name="pitchBankSemitones">For the kick: extra pitch-shifted copies of each sample (e.g. -4, -2, 2, 4 for 808s).</param>
    public static (List<DrumHit> Hits, List<LaneRefinementReport> Report) Refine(
        DrumTranscriptionInput input, IReadOnlyList<DrumHit> v1Hits, IReadOnlyList<SectionPlan> plan,
        SongCorrections? corrections = null, IReadOnlyList<double>? pitchBankSemitones = null,
        NmfdOptions? options = null, CancellationToken cancellationToken = default)
    {
        const double margin = 0.3;
        var kit = input.Kit ?? throw new ArgumentException("Refinement needs the kit split.", nameof(input));
        var kept = v1Hits.ToList();          // v1 hits that no sampled lane has taken over
        var refinedAll = new List<DrumHit>();
        var report = new List<LaneRefinementReport>();
        var evidence = new Dictionary<string, StemEvidence>();

        foreach (var section in plan)
        foreach (var (laneName, files) in section.Samples)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (files.Count == 0) continue;
            if (!LaneSetup.TryGetValue(laneName, out var setup))
                throw new ArgumentException($"Unknown lane '{laneName}'. Lanes: {string.Join(", ", LaneSetup.Keys)}.");
            if (!kit.Contains(setup.Stem))
                throw new ArgumentException($"The kit split has no '{setup.Stem}' stem for lane '{laneName}'.");

            var stem = kit[setup.Stem];
            double cropStart = Math.Max(0, section.Start - margin);
            double cropEnd = Math.Min(stem.DurationSeconds, section.End + margin);
            if (cropEnd <= cropStart) continue;
            var crop = new AudioBuffer(stem.SampleRate,
                stem.CopyRegion((long)(cropStart * stem.SampleRate), (int)((cropEnd - cropStart) * stem.SampleRate)));
            bool InSection(double t) => t >= section.Start && t < section.End;
            int Frame(double t) => MelFeatures.FrameOf(t - cropStart);

            var templates = BuildTemplates(laneName, files, laneName.Equals("kick", StringComparison.OrdinalIgnoreCase) ? pitchBankSemitones : null);
            if (!evidence.TryGetValue(setup.Stem, out var stemEvidence))
                evidence[setup.Stem] = stemEvidence = new StemEvidence(stem);
            var refiner = new LaneRefiner(laneName, templates, setup.MinGapFrames);
            var laneHits = v1Hits.Where(h => setup.Replaces.Contains(h.Lane) && h.Time >= cropStart && h.Time < cropEnd).ToList();
            var clearHits = laneHits.Where(h => stemEvidence.At(h.Time).LevelDb >= ClearLevelDb).Select(h => Frame(h.Time)).ToList();
            refiner.Fit(MelFeatures.Compute(crop), options, laneHits.Select(h => Frame(h.Time)).ToList(), clearHits);

            var fixes = corrections?.GetValueOrDefault(laneName);
            var adds = fixes?.Add.Where(InSection).ToList() ?? [];
            var rejects = fixes?.Reject.Where(InSection).ToList() ?? [];
            foreach (double t in rejects) refiner.Reject(Frame(t));
            foreach (double t in adds) refiner.Add(Frame(t));
            if (section.Thresholds?.GetValueOrDefault(laneName) is { } threshold and > 0) refiner.Threshold = threshold;
            else if (adds.Count + rejects.Count > 0) refiner.Calibrate();

            bool ClearAttack(int frame)
            {
                var (rise, level) = stemEvidence.At(cropStart + MelFeatures.TimeOf(frame));
                return rise >= NewHitRiseDb && level >= ClearLevelDb;
            }
            bool AnyAttack(int frame)
            {
                var (rise, level) = stemEvidence.At(cropStart + MelFeatures.TimeOf(frame));
                return rise >= KeepRiseDb && level >= KeepLevelDb;
            }
            var matched = new HashSet<DrumHit>(ReferenceEqualityComparer.Instance);
            var refined = refiner.Hits(ClearAttack, AnyAttack)
                .Select(h => ToDrumHit(h, cropStart, setup, laneHits, matched, stemEvidence))
                .Where(h => InSection(h.Time))
                .ToList();
            kept.RemoveAll(h => setup.Replaces.Contains(h.Lane) && InSection(h.Time));
            refinedAll.AddRange(refined);
            report.Add(new LaneRefinementReport(section.Name, laneName, setup.Stem, templates.Count,
                laneHits.Count(h => InSection(h.Time)), refined.Count, adds.Count, rejects.Count, Math.Round(refiner.Threshold, 3),
                refiner.SampleMatch is { } match ? Math.Round(match, 3) : null, refined.Count(h => h.Flag == "sample-only")));
        }
        return (kept.Concat(refinedAll).OrderBy(h => h.Time).ThenBy(h => h.Lane).ToList(), report);
    }

    private static List<DrumTemplate> BuildTemplates(string lane, IReadOnlyList<string> files, IReadOnlyList<double>? bank)
    {
        var templates = new List<DrumTemplate>();
        foreach (string file in files)
        {
            var audio = AudioFile.Read(file);
            templates.Add(DrumTemplate.FromSample($"{lane}:{Path.GetFileName(file)}", audio));
            foreach (double semitones in bank ?? [])
                if (semitones != 0)
                    templates.Add(DrumTemplate.FromSample($"{lane}:{Path.GetFileName(file)}@{semitones:+0;-0}st", audio, semitones: semitones));
        }
        return templates;
    }

    /// <summary>
    /// A refined hit as a drum hit. One that v1 also found keeps v1's time, lane and loudness (v1 timed
    /// it from the kit stem's attack, and knows open/closed and tom pitch). One that v1 did not find
    /// gets the attack start in the kit stem, the lane's first drum, a loudness from the fit, and the
    /// "sample-only" flag for review.
    /// </summary>
    private static DrumHit ToDrumHit(RefinedHit hit, double offset, Setup setup, List<DrumHit> v1, HashSet<DrumHit> matched, StemEvidence evidence)
    {
        double fitTime = offset + hit.Time;
        var match = v1.Where(h => !matched.Contains(h) && Math.Abs(h.Time - fitTime) <= 0.035).MinBy(h => Math.Abs(h.Time - fitTime));
        if (match is not null) matched.Add(match);
        if (match is not null && !hit.Locked)
            return match with { Lane = setup.KeepV1Lane ? match.Lane : setup.Replaces[0], SnappedTime = null };

        double time = evidence.AttackStart(fitTime);
        double velocity = Math.Clamp(1 + 20 * Math.Log10(Math.Max(Math.Min(hit.Score, 1), 1e-6)) / 36, 0.05, 1);
        var lane = setup.KeepV1Lane && match is not null ? match.Lane : setup.Replaces[0];
        return new DrumHit(lane, time, match?.Velocity ?? velocity, Math.Clamp(hit.Score, 0, 1))
        {
            Flag = hit.Locked ? "user-added" : "sample-only",
        };
    }
}
