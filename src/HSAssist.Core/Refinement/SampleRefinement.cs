using System.Text.Json;
using System.Text.Json.Serialization;
using HSAssist.Core.Audio;
using HSAssist.Core.Drums;
using HSAssist.Core.Separation;

namespace HSAssist.Core.Refinement;

/// <summary>The user's corrections for one lane, in seconds of the original audio.</summary>
public sealed class LaneCorrections
{
    [JsonPropertyName("add")] public List<double> Add { get; init; } = [];
    [JsonPropertyName("reject")] public List<double> Reject { get; init; } = [];
    /// <summary>A threshold the user set by hand (relative to the lane's loud hits); null = calibrated from the fixes.</summary>
    [JsonPropertyName("threshold")] public double? Threshold { get; init; }
}

/// <summary>Per-song corrections, keyed by lane name (kick, snare, clap, hat, openhat, crash, ride, tom).</summary>
public sealed class SongCorrections : Dictionary<string, LaneCorrections>
{
    public SongCorrections() : base(StringComparer.OrdinalIgnoreCase) { }

    public static SongCorrections Load(string path) =>
        JsonSerializer.Deserialize<SongCorrections>(File.ReadAllText(path)) ?? new SongCorrections();
}

/// <summary>What the refinement did to one lane, for the run report.</summary>
public sealed record LaneRefinementReport(string Lane, string Stem, int Templates, int V1Hits, int RefinedHits,
                                          int Added, int Rejected, double Threshold);

/// <summary>
/// v2's sample-guided stage. For each lane the user gave samples for, the samples' templates are
/// fitted (semi-adaptive NMFD) to that lane's own kit stem, starting from v1's hits on the lane; the
/// lane's hits are then the fit's peaks plus the user's locks. Hit times are refined to the attack
/// in the kit stem, and loudness comes from the fit. Lanes without samples keep v1's hits untouched.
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

    public static IReadOnlyCollection<string> LaneNames => LaneSetup.Keys;

    /// <param name="samples">Lane name to one or more sample files (several = layers, all fitted together).</param>
    /// <param name="pitchBankSemitones">For the kick: extra pitch-shifted copies of each sample (e.g. -4, -2, 2, 4 for 808s).</param>
    public static (List<DrumHit> Hits, List<LaneRefinementReport> Report) Refine(
        DrumTranscriptionInput input, IReadOnlyList<DrumHit> v1Hits,
        IReadOnlyDictionary<string, IReadOnlyList<string>> samples, SongCorrections? corrections = null,
        IReadOnlyList<double>? pitchBankSemitones = null, NmfdOptions? options = null, CancellationToken cancellationToken = default)
    {
        var kit = input.Kit ?? throw new ArgumentException("Refinement needs the kit split.", nameof(input));
        var kept = v1Hits.ToList();          // v1 hits no sampled lane has taken over
        var refinedAll = new List<DrumHit>();
        var report = new List<LaneRefinementReport>();

        foreach (var (laneName, files) in samples)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!LaneSetup.TryGetValue(laneName, out var setup))
                throw new ArgumentException($"Unknown lane '{laneName}'. Lanes: {string.Join(", ", LaneSetup.Keys)}.");
            if (!kit.Contains(setup.Stem))
                throw new ArgumentException($"The kit split has no '{setup.Stem}' stem for lane '{laneName}'.");

            var stem = kit[setup.Stem];
            var templates = BuildTemplates(laneName, files, laneName.Equals("kick", StringComparison.OrdinalIgnoreCase) ? pitchBankSemitones : null);
            var refiner = new LaneRefiner(laneName, templates, setup.MinGapFrames);

            var laneHits = v1Hits.Where(h => setup.Replaces.Contains(h.Lane)).ToList();
            refiner.Fit(MelFeatures.Compute(stem), options, laneHits.Select(h => MelFeatures.FrameOf(h.Time)).ToList());

            var fixes = corrections?.GetValueOrDefault(laneName);
            if (fixes is not null)
            {
                foreach (double t in fixes.Reject) refiner.Reject(MelFeatures.FrameOf(t));
                foreach (double t in fixes.Add) refiner.Add(MelFeatures.FrameOf(t));
                if (fixes.Threshold is { } threshold) refiner.Threshold = threshold;
                else refiner.Calibrate();
            }

            var evidence = new StemEvidence(stem);
            var refined = refiner.Hits().Select(h => ToDrumHit(h, setup, laneHits, evidence)).ToList();
            kept.RemoveAll(h => setup.Replaces.Contains(h.Lane));
            refinedAll.AddRange(refined);
            report.Add(new LaneRefinementReport(laneName, setup.Stem, templates.Count, laneHits.Count, refined.Count,
                fixes?.Add.Count ?? 0, fixes?.Reject.Count ?? 0, Math.Round(refiner.Threshold, 3)));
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
    /// A refined hit as a drum hit: the attack start in the kit stem, and the lane and loudness of a v1
    /// hit on the same attack when there is one (it knows open/closed and tom pitch); otherwise the
    /// lane's first drum and a loudness from the fit.
    /// </summary>
    private static DrumHit ToDrumHit(RefinedHit hit, Setup setup, List<DrumHit> v1, StemEvidence evidence)
    {
        double time = evidence.AttackStart(hit.Time);
        var match = v1.Where(h => Math.Abs(h.Time - time) <= 0.030).MinBy(h => Math.Abs(h.Time - time));
        double velocity = Math.Clamp(1 + 20 * Math.Log10(Math.Max(hit.Score, 1e-6)) / 36, 0.05, 1);
        var lane = setup.KeepV1Lane && match is not null ? match.Lane : setup.Replaces[0];
        return new DrumHit(lane, time, match?.Velocity ?? velocity, Math.Clamp(hit.Score, 0, 1))
        {
            Flag = hit.Locked ? "user-added" : match is null ? "sample-only" : null,
        };
    }
}
