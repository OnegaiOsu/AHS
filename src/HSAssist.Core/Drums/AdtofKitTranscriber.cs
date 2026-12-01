using HSAssist.Core.Models;

namespace HSAssist.Core.Drums;

/// <summary>
/// The stem-first design from "Enhanced ADT via drum stem separation" (2025): ADTOF, run on the
/// drum stem, decides which drum classes are hit and when; the kit split supplies what ADTOF
/// cannot: the exact attack time, loudness, ride versus crash, open versus closed hi-hat, and
/// which tom.
/// <list type="bullet">
/// <item>Kick, snare, tom: an ADTOF onset takes the time and loudness of a matching kit onset
/// within 35 ms; without one it is kept at ADTOF's time and flagged "model-only".</item>
/// <item>Hi-hat and cymbal: ADTOF over-reports these on separated stems (sibilants and pick
/// noise leak into the drum stem and look like hats), so each one must also show a real attack
/// in the hi-hat, ride or crash stem (<see cref="StemEvidence"/>). The stem with the strongest
/// attack picks the lane: a "cymbal" that is really in the hi-hat stem becomes an open hat.</item>
/// <item>Nothing is added that ADTOF did not report: the kit stems only confirm and refine.</item>
/// <item>Hits of one lane closer than the lane's minimum spacing are merged, keeping the louder.</item>
/// </list>
/// </summary>
public sealed class AdtofKitTranscriber : IDrumTranscriber
{
    private const double MatchWindowSeconds = 0.035;
    // An attack must rise this far above what was ringing just before it, and come within
    // 30 dB of the stem's loud hits. Hats need the larger rise: weak hat "attacks" were the
    // over-hitting heard in testing (a 6 dB rise drops about the weakest 10 to 20 % of hats).
    private const double MinHatRiseDb = 6;
    // ADTOF's own hi-hat threshold (0.22, on the activation minus its local average) lets through
    // faint hat-like noise; a hat must also reach this raw activation.
    private const double MinHatActivation = 0.35;
    private const double MinCymbalRiseDb = 4;
    private const double MinCymbalLevelDb = -30;

    private static readonly Dictionary<DrumLane, double> MinSpacingSeconds = new()
    {
        [DrumLane.ClosedHat] = 0.045,
        [DrumLane.OpenHat] = 0.090,
        [DrumLane.Ride] = 0.080,
        [DrumLane.Crash] = 0.150,
    };

    private readonly AdtofModel _adtof;

    public AdtofKitTranscriber(AdtofModel adtof) => _adtof = adtof;

    public ModelInfo Info { get; } = new("adtof_kit", "ADTOF Frame_RNN confirmed by kit stems",
        "CC BY-NC-SA 4.0 (ADTOF weights)", "https://github.com/MZehren/ADTOF");

    public IReadOnlyList<DrumHit> Transcribe(DrumTranscriptionInput input, CancellationToken cancellationToken = default)
    {
        var kit = input.Kit is null ? [] : KitOnsets.Detect(input, cancellationToken);
        var cymbalStems = CymbalStems(input);
        var used = new bool[kit.Count];
        var hits = new List<DrumHit>();

        foreach (var onset in _adtof.Onsets(input.DrumStem))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string adtofClass = _adtof.Classes[onset.ClassIndex];
            var hit = adtofClass is "hihat" or "cymbal"
                ? CymbalHit(onset, adtofClass, kit, used, cymbalStems)
                : DrumHit(onset, LanesOf(adtofClass), kit, used);
            if (hit is not null) hits.Add(hit);
        }
        return EnforceSpacing(hits).OrderBy(h => h.Time).ThenBy(h => h.Lane).ToList();
    }

    public void Dispose() => _adtof.Dispose();

    private static DrumHit DrumHit(AdtofOnset onset, DrumLane[] lanes, List<KitOnset> kit, bool[] used)
    {
        int match = NearestUnused(kit, used, onset.Time, lanes);
        if (match >= 0)
        {
            used[match] = true;
            return kit[match].ToHit() with { Confidence = Math.Max(kit[match].Confidence, onset.Activation) };
        }
        return new DrumHit(lanes[0], onset.Time, Math.Clamp(onset.Activation, 0.3, 1), onset.Activation) { Flag = "model-only" };
    }

    /// <summary>A hi-hat or cymbal hit, only if a hat/ride/crash stem shows a real attack there.</summary>
    private static DrumHit? CymbalHit(AdtofOnset onset, string adtofClass, List<KitOnset> kit, bool[] used,
                                     IReadOnlyList<(DrumLane Lane, StemEvidence Evidence)> stems)
    {
        if (adtofClass == "hihat" && onset.Activation < MinHatActivation) return null;

        // ADTOF's "hihat" can only be a hat; its "cymbal" can be any of them (open hats included).
        var candidates = stems
            .Where(s => adtofClass == "cymbal" || s.Lane is DrumLane.ClosedHat)
            .Select(s => (s.Lane, Evidence: s.Evidence.At(onset.Time)))
            .Where(s => s.Evidence.RiseDb >= (s.Lane == DrumLane.ClosedHat ? MinHatRiseDb : MinCymbalRiseDb)
                        && s.Evidence.LevelDb >= MinCymbalLevelDb)
            .ToList();
        if (candidates.Count == 0) return null;

        var best = candidates.MaxBy(c => c.Evidence.LevelDb);
        DrumLane[] lanes = best.Lane == DrumLane.ClosedHat
            ? (adtofClass == "cymbal" ? [DrumLane.OpenHat, DrumLane.ClosedHat] : [DrumLane.ClosedHat, DrumLane.OpenHat])
            : [best.Lane];

        int match = NearestUnused(kit, used, onset.Time, lanes);
        if (match >= 0)
        {
            used[match] = true;
            return kit[match].ToHit() with { Confidence = Math.Max(kit[match].Confidence, onset.Activation) };
        }
        double velocity = Math.Clamp(1 + best.Evidence.LevelDb / 36, 0.05, 1);
        return new DrumHit(lanes[0], onset.Time, velocity, onset.Activation);
    }

    private static int NearestUnused(List<KitOnset> kit, bool[] used, double time, DrumLane[] lanes)
    {
        int match = -1;
        for (int i = 0; i < kit.Count; i++)
        {
            if (used[i] || !lanes.Contains(kit[i].Lane)) continue;
            double distance = Math.Abs(kit[i].Onset.Time - time);
            if (distance <= MatchWindowSeconds && (match < 0 || distance < Math.Abs(kit[match].Onset.Time - time)))
                match = i;
        }
        return match;
    }

    /// <summary>The kit stems that can confirm a hat or cymbal, with the lane each one stands for.</summary>
    private static List<(DrumLane Lane, StemEvidence Evidence)> CymbalStems(DrumTranscriptionInput input)
    {
        var stems = new List<(DrumLane, StemEvidence)>();
        if (input.Kit is null) return stems;
        foreach (string name in input.Kit.Names)
        {
            DrumLane? lane = name.ToLowerInvariant() switch
            {
                "hh" => DrumLane.ClosedHat,
                "ride" => DrumLane.Ride,
                "crash" or "cymbals" => DrumLane.Crash,
                _ => null,
            };
            if (lane is not null) stems.Add((lane.Value, new StemEvidence(input.Kit[name])));
        }
        return stems;
    }

    private static IEnumerable<DrumHit> EnforceSpacing(List<DrumHit> hits)
    {
        foreach (var lane in hits.GroupBy(h => h.Lane))
        {
            if (!MinSpacingSeconds.TryGetValue(lane.Key, out double spacing))
            {
                foreach (var hit in lane) yield return hit;
                continue;
            }
            DrumHit? kept = null;
            foreach (var hit in lane.OrderBy(h => h.Time))
            {
                if (kept is not null && hit.Time - kept.Time < spacing)
                {
                    if (hit.Velocity > kept.Velocity) kept = hit;
                    continue;
                }
                if (kept is not null) yield return kept;
                kept = hit;
            }
            if (kept is not null) yield return kept;
        }
    }

    /// <summary>Lanes each ADTOF drum class can confirm; the first is used when no kit onset matches.</summary>
    private static DrumLane[] LanesOf(string adtofClass) => adtofClass switch
    {
        "kick" => [DrumLane.Kick],
        "snare" => [DrumLane.Snare, DrumLane.Clap],
        "tom" => [DrumLane.MidTom, DrumLane.LowTom, DrumLane.HighTom],
        _ => throw new NotSupportedException($"Unknown ADTOF class '{adtofClass}'."),
    };
}
