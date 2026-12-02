using HSAssist.Core.Audio;
using HSAssist.Core.Dsp;
using HSAssist.Core.Refinement;

namespace HSAssist.Core.Evaluation;

/// <summary>One noise condition: where in the spectrum the noise sits, and how loud it is against the drums.</summary>
public sealed record NoiseCondition(string Name, double LowHz, double HighHz, double SlopeDbPerOctave, double NoiseOverDrumsDb);

public sealed record SweepResult(NoiseCondition Condition, IReadOnlyDictionary<string, double> FMeasure);

/// <summary>
/// A controlled test of the sample fit: a known drum pattern is rendered from the given samples,
/// noise is added one band at a time across the spectrum (and as white, pink and brown noise), and
/// each lane's hits are scored against the pattern. It shows which frequency regions, at which
/// levels, stop the fit from finding each drum. The fit runs on the mix directly, with the lane
/// samples as exact templates, so only the noise varies.
/// </summary>
public static class NoiseSweep
{
    internal const int SampleRate = 44100;
    internal const double Bpm = 128;
    internal const int Bars = 16;

    /// <summary>Octave bands from 63 Hz to 16 kHz, then full-band white, pink and brown noise, each at three levels.</summary>
    public static IReadOnlyList<NoiseCondition> DefaultConditions()
    {
        var conditions = new List<NoiseCondition> { new("no noise", 20, 20000, 0, double.NegativeInfinity) };
        double[] levels = [0, 6, 12];
        foreach (double centre in new double[] { 63, 125, 250, 500, 1000, 2000, 4000, 8000, 16000 })
            foreach (double level in levels)
                conditions.Add(new($"{FormatHz(centre)} band", centre / Math.Sqrt(2), Math.Min(centre * Math.Sqrt(2), 21000), 0, level));
        foreach (var (name, slope) in new[] { ("white", 0.0), ("pink", -3.0), ("brown", -6.0) })
            foreach (double level in levels)
                conditions.Add(new($"{name} noise", 20, 20000, slope, level));
        return conditions;
    }

    /// <param name="samples">Lane name to one-shot file, e.g. kick, snare, hat.</param>
    public static List<SweepResult> Run(IReadOnlyDictionary<string, string> samples, IReadOnlyList<NoiseCondition> conditions,
                                        int seed = 1, IProgress<double>? progress = null)
    {
        var random = new Random(seed);
        var oneShots = samples.ToDictionary(kv => kv.Key, kv => Resampler.Resample(AudioFile.Read(kv.Value).ToMono(), AudioFile.Read(kv.Value).SampleRate, SampleRate));
        var (drums, truth) = RenderPattern(oneShots, random);
        double drumsRms = Rms(drums);

        var results = new List<SweepResult>();
        for (int i = 0; i < conditions.Count; i++)
        {
            var condition = conditions[i];
            var mix = (float[])drums.Clone();
            if (!double.IsNegativeInfinity(condition.NoiseOverDrumsDb))
            {
                var noise = ShapedNoise(drums.Length, condition, random);
                double gain = drumsRms * Math.Pow(10, condition.NoiseOverDrumsDb / 20) / Math.Max(Rms(noise), 1e-12);
                for (int s = 0; s < mix.Length; s++) mix[s] += (float)(noise[s] * gain);
            }
            results.Add(new SweepResult(condition, Score(mix, samples, truth)));
            progress?.Report((i + 1.0) / conditions.Count);
        }
        return results;
    }

    /// <summary>Fits every lane's template jointly (as the prototype does) and scores each lane's hits.</summary>
    private static Dictionary<string, double> Score(float[] mix, IReadOnlyDictionary<string, string> samples, Dictionary<string, List<double>> truth)
    {
        var lanes = samples.Keys.ToList();
        var templates = lanes.Select(l => DrumTemplate.FromSample(l, AudioFile.Read(samples[l]))).ToList();
        var mel = MelFeatures.Compute(new AudioBuffer(SampleRate, [mix]));
        var fit = Nmfd.Fit(mel, templates);

        var scores = new Dictionary<string, double>();
        for (int k = 0; k < lanes.Count; k++)
        {
            var activation = fit.Activations[k];
            int gap = lanes[k] is "hat" or "openhat" ? 3 : 5;
            var peaks = LaneRefiner.Peaks(activation, 1e-12, gap).Select(t => (double)activation[t]).OrderDescending().Take(15).ToList();
            double reference = peaks.Count == 0 ? 1 : peaks.Order().ElementAt(peaks.Count / 2);
            var hits = LaneRefiner.Peaks(activation, 0.3 * reference, gap).Select(MelFeatures.TimeOf).ToList();
            scores[lanes[k]] = FMeasure(truth[lanes[k]], hits);
        }
        return scores;
    }

    /// <summary>
    /// 16 bars at 128 BPM: kick on every beat plus some off-beat sixteenths, snare on 2 and 4 with
    /// quiet ghost notes, hats on eighths with random sixteenths. Velocities vary per hit.
    /// </summary>
    /// <param name="gainAt">Optional volume automation: linear gain at a time in the pattern.</param>
    internal static (float[] Audio, Dictionary<string, List<double>> Truth) RenderPattern(Dictionary<string, float[]> oneShots, Random random,
                                                                                         Func<double, double>? gainAt = null)
    {
        double step = 60.0 / Bpm / 4;
        var audio = new float[(int)((Bars * 16 * step + 1.5) * SampleRate)];
        var truth = oneShots.Keys.ToDictionary(k => k, _ => new List<double>());
        void Place(string lane, double time, double velocity)
        {
            if (!oneShots.TryGetValue(lane, out var shot)) return;
            int start = (int)Math.Round((0.5 + time) * SampleRate);
            double gain = velocity * (gainAt?.Invoke(time) ?? 1);
            for (int i = 0; i < shot.Length && start + i < audio.Length; i++) audio[start + i] += (float)(gain * shot[i]);
            truth[lane].Add(0.5 + time);
        }
        for (int bar = 0; bar < Bars; bar++)
            for (int s = 0; s < 16; s++)
            {
                double t = (bar * 16 + s) * step;
                if (s % 4 == 0) Place("kick", t, 0.85 + 0.15 * random.NextDouble());
                else if (s is 10 or 14 && random.NextDouble() < 0.3) Place("kick", t, 0.7);
                if (s is 4 or 12) Place("snare", t, 0.85 + 0.15 * random.NextDouble());
                else if (s is 7 or 15 && random.NextDouble() < 0.25) Place("snare", t, 0.35);
                if (s % 2 == 0) Place("hat", t, 0.6 + 0.3 * random.NextDouble());
                else if (random.NextDouble() < 0.35) Place("hat", t, 0.35);
            }
        float peak = audio.Max(Math.Abs);
        if (peak > 0) for (int i = 0; i < audio.Length; i++) audio[i] = audio[i] / peak * 0.5f;
        return (audio, truth);
    }

    /// <summary>Noise with a flat or sloped spectrum between two frequencies, made in the frequency domain.</summary>
    internal static float[] ShapedNoise(int length, NoiseCondition condition, Random random)
    {
        int n = 1;
        while (n < length) n <<= 1;
        var re = new double[n];
        var im = new double[n];
        for (int k = 1; k < n / 2; k++)
        {
            double hz = (double)k * SampleRate / n;
            if (hz < condition.LowHz || hz > condition.HighHz) continue;
            double octavesAbove1k = Math.Log2(hz / 1000);
            double amplitude = Math.Pow(10, condition.SlopeDbPerOctave * octavesAbove1k / 20);
            double phase = 2 * Math.PI * random.NextDouble();
            re[k] = amplitude * Math.Cos(phase);
            im[k] = amplitude * Math.Sin(phase);
            re[n - k] = re[k];
            im[n - k] = -im[k];
        }
        Fft.ForSize(n).Inverse(re, im);
        var noise = new float[length];
        for (int i = 0; i < length; i++) noise[i] = (float)re[i];
        return noise;
    }

    internal static double Rms(float[] x) => Math.Sqrt(x.Average(v => (double)v * v));

    internal static double FMeasure(List<double> truth, List<double> estimate)
    {
        var used = new bool[truth.Count];
        int matched = 0;
        foreach (double e in estimate)
        {
            int best = -1;
            for (int j = 0; j < truth.Count; j++)
                if (!used[j] && Math.Abs(truth[j] - e) <= DrumScore.Window && (best < 0 || Math.Abs(truth[j] - e) < Math.Abs(truth[best] - e)))
                    best = j;
            if (best >= 0) { used[best] = true; matched++; }
        }
        double precision = estimate.Count == 0 ? 0 : (double)matched / estimate.Count;
        double recall = truth.Count == 0 ? 0 : (double)matched / truth.Count;
        return precision + recall == 0 ? 0 : 2 * precision * recall / (precision + recall);
    }

    private static string FormatHz(double hz) => hz >= 1000 ? $"{hz / 1000:0.#} kHz" : $"{hz:0} Hz";
}
