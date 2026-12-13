using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Separation;

namespace HSAssist.Core.Refinement;

/// <summary>
/// Suggests where the song changes drum sounds, as cuts on bar lines. A heuristic, meant as a
/// starting point the user moves, splits and merges:
/// <list type="number">
/// <item>Each bar gets a fingerprint from the kit stems: loudness and brightness of every stem, and
/// how many hits each drum group has in it.</item>
/// <item>The novelty before bar b is the distance between the average fingerprint of the two bars
/// before it and the two bars from it (features standardised over the song).</item>
/// <item>Peaks of novelty that stand out (above mean + 1 standard deviation) become cuts, at least
/// 4 bars apart, with a preference for bar 1, 9, 17... (8-bar phrases) and then 4-bar phrases.</item>
/// </list>
/// </summary>
public static class SectionSuggester
{
    private const int MinSectionBars = 4;

    public static SongSections Suggest(BeatGrid grid, StemSet kit, IReadOnlyList<DrumHit> hits, double durationSeconds)
    {
        int bars = Math.Max(1, (int)Math.Ceiling(grid.BeatPosition(durationSeconds) / grid.BeatsPerBar));
        if (bars < 2 * MinSectionBars)
            return SongSections.Whole(bars);

        var features = BarFeatures(grid, kit, hits, bars);
        Standardise(features);

        var novelty = new double[bars + 1];          // novelty[b] = change before bar b (1-based)
        for (int b = 3; b <= bars - 1; b++)
        {
            var before = Mean(features, b - 3, b - 2);   // bars b-2, b-1 (0-based rows)
            var after = Mean(features, b - 1, Math.Min(bars - 1, b));
            double distance = Math.Sqrt(before.Zip(after, (x, y) => (x - y) * (x - y)).Sum());
            double phrase = (b - 1) % 8 == 0 ? 1.25 : (b - 1) % 4 == 0 ? 1.1 : 1.0;
            novelty[b] = distance * phrase;
        }

        var values = novelty.Skip(3).Take(bars - 3).ToArray();
        double threshold = values.Average() + StandardDeviation(values);
        var cuts = new List<int>();
        foreach (int b in Enumerable.Range(3, bars - 3).Where(b => novelty[b] > threshold).OrderByDescending(b => novelty[b]))
        {
            if (b - 1 < MinSectionBars || bars - b + 1 < MinSectionBars) continue;
            if (cuts.Any(c => Math.Abs(c - b) < MinSectionBars)) continue;
            cuts.Add(b);
        }
        cuts.Sort();

        var sections = new List<Section>();
        int first = 1;
        foreach (int cut in cuts.Append(bars + 1))
        {
            sections.Add(new Section(first, cut - 1, $"Section {sections.Count + 1}"));
            first = cut;
        }
        return new SongSections(sections);
    }

    /// <summary>[bar][feature]: per kit stem, loudness (dB) and brightness (mel centroid); per drum group, hit count.</summary>
    private static double[][] BarFeatures(BeatGrid grid, StemSet kit, IReadOnlyList<DrumHit> hits, int bars)
    {
        var rows = Enumerable.Range(0, bars).Select(_ => new List<double>()).ToArray();
        foreach (string stem in kit.Names.Order())
        {
            var mel = MelFeatures.Compute(kit[stem]);
            for (int bar = 0; bar < bars; bar++)
            {
                int from = Math.Clamp(MelFeatures.FrameOf(grid.TimeAt(bar * grid.BeatsPerBar)), 0, mel.Frames);
                int to = Math.Clamp(MelFeatures.FrameOf(grid.TimeAt((bar + 1) * grid.BeatsPerBar)), from, mel.Frames);
                double energy = 0, weighted = 0;
                for (int b = 0; b < mel.Bands; b++)
                    for (int t = from; t < to; t++)
                    {
                        double e = mel[b, t] * (double)mel[b, t];
                        energy += e;
                        weighted += e * b;
                    }
                int frames = Math.Max(1, to - from);
                rows[bar].Add(10 * Math.Log10(energy / frames + 1e-12));
                rows[bar].Add(energy > 0 ? weighted / energy : 0);
            }
        }
        // Onsets per kit group (kick, snare and clap, toms, hats, cymbals) per bar.
        static int GroupOf(DrumLane lane) => lane switch
        {
            DrumLane.Kick => 0,
            DrumLane.Snare or DrumLane.Clap => 1,
            DrumLane.LowTom or DrumLane.MidTom or DrumLane.HighTom => 2,
            DrumLane.ClosedHat or DrumLane.OpenHat => 3,
            _ => 4,
        };
        for (int group = 0; group < 5; group++)
        {
            var counts = new double[bars];
            foreach (var hit in hits.Where(h => GroupOf(h.Lane) == group))
            {
                int bar = (int)Math.Floor(grid.BeatPosition(hit.Time) / grid.BeatsPerBar);
                if (bar >= 0 && bar < bars) counts[bar]++;
            }
            for (int bar = 0; bar < bars; bar++) rows[bar].Add(counts[bar]);
        }
        return rows.Select(r => r.ToArray()).ToArray();
    }

    private static void Standardise(double[][] rows)
    {
        int columns = rows[0].Length;
        for (int c = 0; c < columns; c++)
        {
            var column = rows.Select(r => r[c]).ToArray();
            double mean = column.Average(), sd = StandardDeviation(column);
            foreach (var row in rows) row[c] = sd > 1e-9 ? (row[c] - mean) / sd : 0;
        }
    }

    private static double[] Mean(double[][] rows, int from, int to)
    {
        var mean = new double[rows[0].Length];
        for (int r = from; r <= to; r++)
            for (int c = 0; c < mean.Length; c++) mean[c] += rows[r][c] / (to - from + 1);
        return mean;
    }

    private static double StandardDeviation(double[] values)
    {
        double mean = values.Average();
        return Math.Sqrt(values.Sum(v => (v - mean) * (v - mean)) / Math.Max(1, values.Length - 1));
    }
}
