using HSAssist.Core.Audio;
using HSAssist.Core.Sounds;

namespace HSAssist.Core.Evaluation;

/// <summary>How the clip grouping did under one condition, at one cut height.</summary>
/// <param name="EventsFound">Share of true drum events (hits within 30 ms count as one event) that got a clip.</param>
/// <param name="ExtraClips">Clips with no true event within 30 ms.</param>
/// <param name="Purity">Share of clips whose group's most common label is their own label.</param>
/// <param name="FMeasure">Per lane, after labelling each group once by its most common label (as the user would).</param>
public sealed record SoundBenchResult(string Condition, double CutHeight, int Events, double EventsFound, int Clips, int ExtraClips,
                                      int Groups, int BigGroups, double Purity, IReadOnlyDictionary<string, double> FMeasure);

/// <summary>
/// A controlled test of clip grouping: the noise sweep's drum pattern, rendered from the given samples
/// with volume automation (4-bar ramps from -30 dB up to full level, like build-ups) and with or
/// without added noise. Drums that hit together form combined labels ("hat+kick"), because their
/// clips sound like both. The test reports whether each group holds one kind of sound, and how well
/// each lane comes out if the user names every group once.
/// </summary>
public static class SoundBench
{
    public static readonly double[] CutHeights = [0.05, 0.075, 0.1, 0.125, 0.15, 0.175, 0.2, 0.25, 0.3];

    public static List<SoundBenchResult> Run(IReadOnlyDictionary<string, string> samples, int seed = 1)
    {
        var oneShots = samples.ToDictionary(kv => kv.Key, kv =>
        {
            var audio = AudioFile.Read(kv.Value);
            return Resampler.Resample(audio.ToMono(), audio.SampleRate, NoiseSweep.SampleRate);
        });
        double barSeconds = 4 * 60 / NoiseSweep.Bpm;
        double Ramp(double t) => Math.Pow(10, (-30 + 30 * (t % (4 * barSeconds)) / (4 * barSeconds)) / 20);

        var conditions = new (string Name, Func<double, double>? Gain, NoiseCondition? Noise)[]
        {
            ("plain", null, null),
            ("volume ramps", Ramp, null),
            ("ramps + pink noise -12 dB", Ramp, new NoiseCondition("pink", 20, 20000, -3, -12)),
            ("ramps + pink noise -6 dB", Ramp, new NoiseCondition("pink", 20, 20000, -3, -6)),
        };

        var results = new List<SoundBenchResult>();
        foreach (var (name, gain, noise) in conditions)
        {
            var random = new Random(seed);
            var (drums, truth) = NoiseSweep.RenderPattern(oneShots, random, gain);
            var mix = (float[])drums.Clone();
            if (noise is not null)
            {
                var n = NoiseSweep.ShapedNoise(drums.Length, noise, random);
                double g = NoiseSweep.Rms(drums) * Math.Pow(10, noise.NoiseOverDrumsDb / 20) / Math.Max(NoiseSweep.Rms(n), 1e-12);
                for (int s = 0; s < mix.Length; s++) mix[s] += (float)(n[s] * g);
            }

            var clips = ClipExtractor.Extract(new AudioBuffer(NoiseSweep.SampleRate, [mix]));
            var events = Events(truth);
            var labels = clips.Select(c =>
            {
                var near = events.Where(e => Math.Abs(e.Time - c.Time) <= 0.030).ToList();
                return near.Count == 0 ? "none" : near.MinBy(e => Math.Abs(e.Time - c.Time)).Label!;
            }).ToList();
            int found = events.Count(e => clips.Any(c => Math.Abs(c.Time - e.Time) <= 0.030));
            var shapes = clips.Select(c => c.Shape).ToList();
            var tree = SoundTree.Build(shapes);

            foreach (double cut in CutHeights)
            {
                var groups = tree.Cut(cut).Select(node => tree.ClipsUnder(node).ToList()).ToList();
                int pure = 0;
                var named = new List<(List<int> Clips, string Label)>();
                foreach (var g in groups)
                {
                    var top = g.GroupBy(i => labels[i]).MaxBy(x => x.Count())!;
                    pure += top.Count();
                    named.Add((g, top.Key));
                }
                var f = truth.Keys.ToDictionary(lane => lane, lane =>
                {
                    var estimate = named.Where(n => n.Label.Split('+').Contains(lane))
                        .SelectMany(n => n.Clips).Select(i => clips[i].Time).ToList();
                    return NoiseSweep.FMeasure(truth[lane], estimate);
                });
                results.Add(new SoundBenchResult(name, cut, events.Count, (double)found / events.Count, clips.Count,
                    labels.Count(l => l == "none"), groups.Count, groups.Count(g => g.Count >= 3),
                    clips.Count == 0 ? 0 : (double)pure / clips.Count, f));
            }
        }
        return results;
    }

    /// <summary>All hits of all lanes, with hits closer than 30 ms merged into one event labelled by its lanes.</summary>
    private static List<(double Time, string? Label)> Events(Dictionary<string, List<double>> truth)
    {
        var all = truth.SelectMany(kv => kv.Value.Select(t => (Time: t, Lane: kv.Key))).OrderBy(x => x.Time).ToList();
        var events = new List<(double, string?)>();
        for (int i = 0; i < all.Count;)
        {
            int j = i;
            while (j + 1 < all.Count && all[j + 1].Time - all[i].Time <= 0.030) j++;
            var lanes = all.Skip(i).Take(j - i + 1).Select(x => x.Lane).Distinct().Order();
            events.Add((all[i].Time, string.Join("+", lanes)));
            i = j + 1;
        }
        return events;
    }
}
