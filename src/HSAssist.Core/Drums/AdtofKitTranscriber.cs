using HSAssist.Core.Models;

namespace HSAssist.Core.Drums;

/// <summary>
/// The stem-first design from "Enhanced ADT via drum stem separation" (2025): ADTOF, run on the
/// drum stem, decides which drum classes are hit and when; the kit split supplies what ADTOF
/// cannot: the exact attack time, loudness, ride versus crash, open versus closed hi-hat, and
/// which tom.
/// <list type="bullet">
/// <item>An ADTOF onset with a kit onset of a matching lane within 35 ms takes the kit onset.</item>
/// <item>An ADTOF onset with no kit match is kept at ADTOF's time (10 ms frames) and flagged
/// "model-only" for review.</item>
/// <item>A kit onset ADTOF did not confirm is kept only when it is loud and clear for its stem
/// (flagged "stem-only"); otherwise it is treated as separation bleed and dropped.</item>
/// </list>
/// </summary>
public sealed class AdtofKitTranscriber : IDrumTranscriber
{
    private const double MatchWindowSeconds = 0.035;
    private const double StemOnlyMinConfidence = 0.85;
    private const double StemOnlyMinVelocity = 0.75;

    private readonly AdtofModel _adtof;

    public AdtofKitTranscriber(AdtofModel adtof) => _adtof = adtof;

    public ModelInfo Info { get; } = new("adtof_kit", "ADTOF Frame_RNN confirmed by kit onsets",
        "CC BY-NC-SA 4.0 (ADTOF weights)", "https://github.com/MZehren/ADTOF");

    public IReadOnlyList<DrumHit> Transcribe(DrumTranscriptionInput input, CancellationToken cancellationToken = default)
    {
        var kit = input.Kit is null ? [] : KitOnsets.Detect(input, cancellationToken);
        var model = _adtof.Onsets(input.DrumStem);
        var used = new bool[kit.Count];
        var hits = new List<DrumHit>();

        foreach (var onset in model)
        {
            var lanes = LanesOf(_adtof.Classes[onset.ClassIndex]);
            int match = -1;
            for (int i = 0; i < kit.Count; i++)
            {
                if (used[i] || !lanes.Contains(kit[i].Lane)) continue;
                double distance = Math.Abs(kit[i].Onset.Time - onset.Time);
                if (distance <= MatchWindowSeconds && (match < 0 || distance < Math.Abs(kit[match].Onset.Time - onset.Time)))
                    match = i;
            }

            if (match >= 0)
            {
                used[match] = true;
                hits.Add(kit[match].ToHit() with { Confidence = Math.Max(kit[match].Confidence, onset.Activation) });
            }
            else
            {
                hits.Add(new DrumHit(lanes[0], onset.Time, Velocity: Math.Clamp(onset.Activation, 0.3, 1), onset.Activation)
                {
                    Flag = "model-only",
                });
            }
        }

        for (int i = 0; i < kit.Count; i++)
            if (!used[i] && kit[i].Confidence >= StemOnlyMinConfidence && kit[i].Velocity >= StemOnlyMinVelocity)
                hits.Add(kit[i].ToHit("stem-only"));

        return hits.OrderBy(h => h.Time).ThenBy(h => h.Lane).ToList();
    }

    public void Dispose() => _adtof.Dispose();

    /// <summary>Lanes each ADTOF class can confirm; the first is used when no kit onset matches.</summary>
    private static DrumLane[] LanesOf(string adtofClass) => adtofClass switch
    {
        "kick" => [DrumLane.Kick],
        "snare" => [DrumLane.Snare, DrumLane.Clap],
        "tom" => [DrumLane.MidTom, DrumLane.LowTom, DrumLane.HighTom],
        "hihat" => [DrumLane.ClosedHat, DrumLane.OpenHat],
        "cymbal" => [DrumLane.Crash, DrumLane.Ride],
        _ => throw new NotSupportedException($"Unknown ADTOF class '{adtofClass}'."),
    };
}
