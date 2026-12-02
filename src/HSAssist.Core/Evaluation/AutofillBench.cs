using HSAssist.Core.Audio;
using HSAssist.Core.Drums;

namespace HSAssist.Core.Evaluation;

/// <summary>
/// A song with known drum hits for testing placement and autofill: an EDM-style arrangement at 128 BPM
/// rendered from real one-shots (kick, clap, closed hat), with the things that trip transcription up:
/// volume automation (build-ups that rise from -30 dB, a quiet breakdown, a sidechain-style pump),
/// pitched sub-bass notes on the off-beats, and pink noise under everything.
/// </summary>
public static class AutofillBench
{
    public const int SampleRate = 44100;
    public const double Bpm = 128;
    public static double BarSeconds => 4 * 60 / Bpm;
    public static readonly string[] Lanes = ["kick", "clap", "hat"];

    /// <summary>Which drum lanes of a transcription count as each truth lane (v1 hears claps as snares).</summary>
    public static IReadOnlyList<DrumLane> Counts(string lane) => lane switch
    {
        "kick" => [DrumLane.Kick],
        "clap" => [DrumLane.Clap, DrumLane.Snare],
        _ => [DrumLane.ClosedHat, DrumLane.OpenHat],
    };

    /// <summary>The arrangement, 8 bars per part: (name, kick, clap, hat, gain over the part's bars).</summary>
    private static readonly (string Name, bool Kick, string Clap, bool Hat, string Automation)[] Parts =
    [
        ("intro", true, "none", true, "flat"),
        ("build", false, "roll", true, "rise"),
        ("drop", true, "backbeat", true, "pump"),
        ("drop", true, "backbeat", true, "pump"),
        ("breakdown", false, "backbeat", true, "quiet"),
        ("build", false, "roll", false, "rise"),
        ("drop 2", true, "backbeat", true, "pump"),
        ("drop 2", true, "backbeat", true, "pump"),
        ("outro", true, "none", true, "fall"),
    ];

    public static (AudioBuffer Song, Dictionary<string, List<double>> Truth) Render(IReadOnlyDictionary<string, string> samples, int seed = 7)
    {
        var shots = samples.ToDictionary(kv => kv.Key, kv =>
        {
            var audio = AudioFile.Read(kv.Value);
            return Resampler.Resample(audio.ToMono(), audio.SampleRate, SampleRate);
        });
        var random = new Random(seed);
        double step = 60.0 / Bpm / 4;
        int bars = Parts.Length * 8;
        double lead = 1.0;
        var audio = new float[(int)((lead + bars * BarSeconds + 3) * SampleRate)];
        var truth = Lanes.ToDictionary(l => l, _ => new List<double>());

        void Add(float[] shot, double time, double gain)
        {
            int start = (int)Math.Round(time * SampleRate);
            for (int i = 0; i < shot.Length && start + i < audio.Length; i++) audio[start + i] += (float)(gain * shot[i]);
        }
        void Hit(string lane, double time, double velocity, double automation)
        {
            Add(shots[lane], time, velocity * automation);
            truth[lane].Add(time);
        }

        for (int p = 0; p < Parts.Length; p++)
        {
            var part = Parts[p];
            for (int bar = 0; bar < 8; bar++)
                for (int s = 0; s < 16; s++)
                {
                    double t = lead + ((p * 8 + bar) * 16 + s) * step;
                    double progress = (bar * 16 + s) / 128.0;
                    double db = part.Automation switch
                    {
                        "rise" => -30 + 30 * progress,
                        "quiet" => -18,
                        "fall" => -24 * progress,
                        "pump" => s % 4 == 0 ? 0 : -6 + 2 * (s % 4),   // ducks after each beat, recovers
                        _ => 0,
                    };
                    double g = Math.Pow(10, db / 20);
                    double Vel(double low) => low + (1 - low) * random.NextDouble();
                    if (part.Kick && s % 4 == 0) Hit("kick", t, Vel(0.85), g);
                    if (part.Clap == "backbeat" && s is 4 or 12) Hit("clap", t, Vel(0.85), g);
                    if (part.Clap == "roll" && (bar < 4 ? s % 4 == 0 : bar < 6 ? s % 2 == 0 : true)) Hit("clap", t, Vel(0.7), g);
                    if (part.Hat && s % 4 == 2) Hit("hat", t, Vel(0.6), g);
                    else if (part.Hat && s % 2 == 1 && random.NextDouble() < 0.25) Hit("hat", t, 0.35, g);
                    // Sub-bass note on the off-beats (pitched, so it is not a drum but sits under them).
                    if (part.Kick && s % 4 == 2) AddBass(audio, t, 45 + 10 * ((p + bar) % 3), 0.35 * g);
                }
        }

        // Pink noise 18 dB under the drums, everywhere.
        var rms = Math.Sqrt(audio.Average(v => (double)v * v));
        var noise = NoiseSweep.ShapedNoise(audio.Length, new NoiseCondition("pink", 20, 20000, -3, -18), random);
        double ng = rms * Math.Pow(10, -18 / 20.0) / Math.Max(NoiseSweep.Rms(noise), 1e-12);
        for (int i = 0; i < audio.Length; i++) audio[i] += (float)(noise[i] * ng);

        float peak = audio.Max(Math.Abs);
        for (int i = 0; i < audio.Length; i++) audio[i] = audio[i] / peak * 0.7f;
        return (new AudioBuffer(SampleRate, [audio, (float[])audio.Clone()]), truth);
    }

    private static void AddBass(float[] audio, double time, double hz, double gain)
    {
        int start = (int)(time * SampleRate), length = (int)(0.18 * SampleRate);
        for (int i = 0; i < length && start + i < audio.Length; i++)
        {
            double env = Math.Min(1, i / (0.005 * SampleRate)) * Math.Exp(-i / (0.08 * SampleRate));
            audio[start + i] += (float)(gain * env * Math.Sin(2 * Math.PI * hz * i / SampleRate));
        }
    }

    /// <summary>F-measure at 50 ms over the hits outside [windowStart, windowEnd].</summary>
    public static (double F, int Truth, int Estimate, int Matched) Score(IEnumerable<double> truth, IEnumerable<double> estimate,
                                                                            double windowStart, double windowEnd)
    {
        bool Outside(double t) => t < windowStart - 0.05 || t > windowEnd + 0.05;
        var t1 = truth.Where(Outside).Order().ToList();
        var e1 = estimate.Where(Outside).Order().ToList();
        var used = new bool[e1.Count];
        int matched = 0;
        foreach (double t in t1)
        {
            int best = -1;
            double bestGap = 0.05;
            for (int j = 0; j < e1.Count; j++)
                if (!used[j] && Math.Abs(e1[j] - t) <= bestGap) { best = j; bestGap = Math.Abs(e1[j] - t); }
            if (best >= 0) { used[best] = true; matched++; }
        }
        double precision = e1.Count == 0 ? 0 : (double)matched / e1.Count, recall = t1.Count == 0 ? 0 : (double)matched / t1.Count;
        double f = precision + recall == 0 ? 0 : 2 * precision * recall / (precision + recall);
        return (f, t1.Count, e1.Count, matched);
    }
}
