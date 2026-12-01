using HSAssist.Core.Audio;
using HSAssist.Core.Models;

namespace HSAssist.Core.Drums;

/// <summary>An onset found in one kit stem, already given a lane, velocity and confidence.</summary>
public sealed record KitOnset(string Stem, Onset Onset, DrumLane Lane, double Velocity, double Confidence)
{
    public DrumHit ToHit(string? flag = null) => new(Lane, Onset.Time, Velocity, Confidence) { Flag = flag };
}

/// <summary>
/// Rule-based transcription over a kit split: onsets are found in each kit stem separately, then
/// sorted into lanes. On its own it is the baseline transcriber; the ADTOF transcriber uses it
/// for exact timing, loudness and cymbal type.
/// <para>Rules, all tunable and all guesses until checked by ear on the test songs:</para>
/// <list type="bullet">
/// <item>Hits quieter than 30 dB below a stem's loud hits are dropped as noise.</item>
/// <item>Hits more than 30 dB below the whole drum stem at that moment are dropped: they are
/// separation leftovers (e.g. synths leaking into the ride stem in a breakdown).</item>
/// <item>Bleed: a hit is dropped when another stem has a hit within 20 ms that is 12 dB louder,
/// unless the hit is also loud for its own stem (separation leaves quiet copies in other stems).</item>
/// <item>Hi-hat: open when it rings 20 dB down in more than 150 ms, otherwise closed.</item>
/// <item>Toms: split into low, mid and high by attack brightness when the song uses clearly different toms.</item>
/// <item>A 4-stem kit (one cymbals stem): long rings become crashes, the rest hi-hats.</item>
/// </list>
/// </summary>
public sealed class KitOnsetTranscriber : IDrumTranscriber
{
    public ModelInfo Info { get; } = new("kit_onsets", "Onsets per kit stem (rules)", "n/a", "HSAssist");

    public IReadOnlyList<DrumHit> Transcribe(DrumTranscriptionInput input, CancellationToken cancellationToken = default) =>
        KitOnsets.Detect(input, cancellationToken).Select(o => o.ToHit()).ToList();

    public void Dispose() { }
}

public static class KitOnsets
{
    private const double NoiseFloorDb = 30;
    private const double MinShareOfDrumsDb = -30;
    private const double BleedWindowSeconds = 0.020;
    private const double BleedMarginDb = 12;
    private const double OpenHatDecaySeconds = 0.150;
    private const double CrashDecaySeconds = 0.400;

    private static readonly Dictionary<string, OnsetOptions> StemOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["kick"] = new(MinGapSeconds: 0.050),
        ["snare"] = new(MinGapSeconds: 0.040),
        ["toms"] = new(MinGapSeconds: 0.040),
        ["hh"] = new(MinGapSeconds: 0.030),
        ["ride"] = new(MinGapSeconds: 0.040),
        ["crash"] = new(MinGapSeconds: 0.100),
        ["cymbals"] = new(MinGapSeconds: 0.030),
    };

    public static List<KitOnset> Detect(DrumTranscriptionInput input, CancellationToken cancellationToken = default)
    {
        var kit = input.Kit ?? throw new ArgumentException("This transcriber needs a kit split of the drum stem.", nameof(input));

        var drumMono = input.DrumStem.ToMono();
        var drumEnvelope = OnsetDetector.Envelope(drumMono, input.DrumStem.SampleRate);

        // 1. Onsets and loudness reference per stem.
        var stems = new List<StemOnsets>();
        foreach (string name in kit.Names)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var audio = kit[name];
            var options = StemOptions.GetValueOrDefault(name, new OnsetOptions());
            var onsets = OnsetDetector.Detect(audio.ToMono(), audio.SampleRate, options);
            if (onsets.Count == 0) continue;
            double reference = OnsetDetector.Percentile(onsets.Select(o => (float)o.PeakDb).ToList(), 0.95);
            var real = onsets
                .Where(o => o.PeakDb >= reference - NoiseFloorDb)
                .Where(o => ShareOfDrumsDb(o, drumEnvelope, input.DrumStem.SampleRate) >= MinShareOfDrumsDb)
                .ToList();
            stems.Add(new StemOnsets(name, real, reference));
        }

        // 2. Drop bleed, then 3. assign lanes.
        var result = new List<KitOnset>();
        foreach (var stem in stems)
        {
            var kept = stem.Onsets.Where(o => !IsBleed(o, stem, stems)).ToList();
            result.AddRange(AssignLanes(stem.Name, kept, stem.ReferenceDb));
        }
        return result.OrderBy(o => o.Onset.Time).ThenBy(o => o.Lane).ToList();
    }

    /// <summary>The onset's peak relative to the drum stem's envelope peak over the same 30 ms.</summary>
    private static double ShareOfDrumsDb(Onset onset, float[] drumEnvelope, int sampleRate)
    {
        int from = Math.Clamp((int)(onset.Time * sampleRate), 0, drumEnvelope.Length - 1);
        int to = Math.Min(drumEnvelope.Length, from + sampleRate * 30 / 1000);
        float drums = 0;
        for (int s = from; s < to; s++) drums = Math.Max(drums, drumEnvelope[s]);
        return 20 * Math.Log10(Math.Max(onset.Peak, 1e-9) / Math.Max(drums, 1e-9));
    }

    private sealed record StemOnsets(string Name, List<Onset> Onsets, double ReferenceDb);

    private static bool IsBleed(Onset onset, StemOnsets own, List<StemOnsets> all)
    {
        if (onset.PeakDb >= own.ReferenceDb - BleedMarginDb)
            return false;   // loud for its own stem: a real hit even if another stem is louder
        foreach (var other in all)
        {
            if (other == own) continue;
            foreach (var o in other.Onsets)
                if (Math.Abs(o.Time - onset.Time) <= BleedWindowSeconds && o.PeakDb >= onset.PeakDb + BleedMarginDb)
                    return true;
        }
        return false;
    }

    private static IEnumerable<KitOnset> AssignLanes(string stem, List<Onset> onsets, double referenceDb)
    {
        Func<Onset, DrumLane> lane = stem.ToLowerInvariant() switch
        {
            "kick" => _ => DrumLane.Kick,
            "snare" => _ => DrumLane.Snare,
            "ride" => _ => DrumLane.Ride,
            "crash" => _ => DrumLane.Crash,
            "hh" => o => o.DecaySeconds > OpenHatDecaySeconds ? DrumLane.OpenHat : DrumLane.ClosedHat,
            "cymbals" => o => o.DecaySeconds > CrashDecaySeconds ? DrumLane.Crash
                : o.DecaySeconds > OpenHatDecaySeconds ? DrumLane.OpenHat : DrumLane.ClosedHat,
            "toms" => TomClassifier(onsets),
            _ => throw new NotSupportedException($"No drum lane for kit stem '{stem}'."),
        };

        foreach (var o in onsets)
        {
            // Velocity is linear in dB over the 36 dB below the stem's loud hits.
            double velocity = Math.Clamp(1 + (o.PeakDb - referenceDb) / 36, 0.05, 1);
            double confidence = Math.Clamp((o.PeakDb - (referenceDb - NoiseFloorDb)) / NoiseFloorDb, 0, 1);
            yield return new KitOnset(stem, o, lane(o), velocity, confidence);
        }
    }

    /// <summary>
    /// Splits toms by attack brightness (log spectral centroid) into up to three groups using
    /// 1-D k-means. Groups closer than 4 semitones are merged, so a song with one tom stays on one lane.
    /// </summary>
    private static Func<Onset, DrumLane> TomClassifier(List<Onset> toms)
    {
        if (toms.Count < 3) return _ => DrumLane.MidTom;
        var pitch = toms.Select(t => 12 * Math.Log2(Math.Max(t.CentroidHz, 20))).ToArray();

        double[] centres = [Quantile(pitch, 0.15), Quantile(pitch, 0.5), Quantile(pitch, 0.85)];
        for (int iteration = 0; iteration < 20; iteration++)
        {
            var groups = pitch.GroupBy(p => Nearest(centres, p)).ToDictionary(g => g.Key, g => g.Average());
            centres = centres.Select((c, i) => groups.GetValueOrDefault(i, c)).ToArray();
        }
        var distinct = new List<double>();
        foreach (double c in centres.Order())
            if (distinct.Count == 0 || c - distinct[^1] >= 4) distinct.Add(c);

        DrumLane[] lanes = distinct.Count switch
        {
            1 => [DrumLane.MidTom],
            2 => [DrumLane.LowTom, DrumLane.HighTom],
            _ => [DrumLane.LowTom, DrumLane.MidTom, DrumLane.HighTom],
        };
        var final = distinct.ToArray();
        return o => lanes[Nearest(final, 12 * Math.Log2(Math.Max(o.CentroidHz, 20)))];
    }

    private static int Nearest(double[] centres, double value)
    {
        int best = 0;
        for (int i = 1; i < centres.Length; i++)
            if (Math.Abs(centres[i] - value) < Math.Abs(centres[best] - value)) best = i;
        return best;
    }

    private static double Quantile(double[] values, double q)
    {
        var sorted = values.Order().ToArray();
        return sorted[(int)Math.Round(q * (sorted.Length - 1))];
    }
}
