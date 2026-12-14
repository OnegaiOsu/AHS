using HSAssist.Core.Beats;

namespace HSAssist.Core.Drums;

/// <summary>A suggested hit: where the seed bar's pattern repeats. Confidence 0..1 comes from the stem's attack there.</summary>
public sealed record GhostHit(string Lane, double Time, double Confidence, int SeedBar, int Bar);

/// <summary>A run of bars that repeat one seed bar's pattern on a lane (its badge: "from bar 5 · bars 9–24").</summary>
public sealed record GhostRun(string Lane, int SeedBar, int FirstBar, int LastBar, int Hits, double Score);

public sealed record GhostResult(List<GhostHit> Ghosts, List<GhostRun> Runs);

/// <summary>
/// Pattern ghost hits (design doc "Pattern ghost hits"): a bar where you placed hits on a lane is a
/// seed; every bar of the song where that lane has none is compared with it, slot by slot on the
/// beat grid, against the kit stem's attacks. Where the stem plays the seed's slots (and little
/// else), the seed's hits are proposed there as ghosts. Nothing is a hit until accepted.
/// </summary>
public static class PatternGhosts
{
    /// <summary>Attack strength in a stem at a time: rise (dB above just before) and level (dB under its loud hits).</summary>
    public delegate (double RiseDb, double LevelDb) Evidence(double time);

    public sealed record Options(double MinRiseDb = 6, double MinLevelDb = -24, double MinCoverage = 0.6, double MinScore = 0.6, double ExtraWeight = 1.0);

    /// <summary>
    /// Ghosts for each lane with hits. <paramref name="hits"/>: lane to its hit times;
    /// <paramref name="evidence"/>: lane to its kit stem's evidence (null: the lane is skipped);
    /// <paramref name="dismissed"/>: (lane, seed bar, bar) runs and (lane, time) ghosts the user dismissed.
    /// </summary>
    public static GhostResult Find(BeatGrid grid, IReadOnlyDictionary<string, List<double>> hits, Func<string, Evidence?> evidence,
                                   double songSeconds, ISet<(string Lane, int Bar)>? dismissedBars = null, ISet<(string Lane, long Ms)>? dismissedTimes = null,
                                   Options? options = null)
    {
        options ??= new Options();
        var ghosts = new List<GhostHit>();
        var runs = new List<GhostRun>();
        int perBar = Math.Max(1, grid.BeatsPerBar);
        int bars = (int)Math.Floor(grid.BeatPosition(songSeconds) / perBar);
        foreach (var (lane, times) in hits)
        {
            if (times.Count == 0 || evidence(lane) is not { } stem) continue;
            // The lane's hits by bar, as slots (16ths, or triplet 8ths when they fit better) with the offset from the slot kept.
            int slots = SlotsPerBeat(grid, times) * perBar;
            var byBar = new Dictionary<int, List<(int Slot, double Offset)>>();
            foreach (double t in times)
            {
                double beats = grid.BeatPosition(t);
                int bar = (int)Math.Floor(beats / perBar);
                double inBar = (beats - bar * perBar) / perBar * slots;
                int slot = (int)Math.Round(inBar);
                if (slot >= slots) { bar++; slot -= slots; }
                double offset = t - SlotTime(grid, bar, slot, slots, perBar);
                if (!byBar.TryGetValue(bar, out var list)) byBar[bar] = list = [];
                list.Add((slot, offset));
            }
            // Each distinct pattern once (its first bar is the seed).
            var seeds = byBar.GroupBy(kv => string.Join(',', kv.Value.Select(x => x.Slot).Distinct().Order()))
                .Select(g => g.OrderBy(kv => kv.Key).First()).Where(kv => kv.Value.Count > 0).ToList();
            var best = new Dictionary<int, (int SeedBar, double Score, double[] Strength)>();
            for (int bar = 0; bar < bars; bar++)
            {
                if (byBar.ContainsKey(bar) || dismissedBars?.Contains((lane, bar)) == true) continue;
                // The stem in each slot of this bar.
                var strength = new double[slots];
                for (int s = 0; s < slots; s++)
                {
                    var (rise, level) = stem(SlotTime(grid, bar, s, slots, perBar));
                    strength[s] = rise >= options.MinRiseDb && level >= options.MinLevelDb ? Math.Clamp((rise - options.MinRiseDb) / 18 + 0.4, 0.4, 1) : 0;
                }
                foreach (var (seedBar, seed) in seeds)
                {
                    var used = seed.Select(x => x.Slot).ToHashSet();
                    double covered = used.Count(s => strength[s] > 0) / (double)used.Count;
                    int empty = slots - used.Count;
                    double extra = empty == 0 ? 0 : Enumerable.Range(0, slots).Count(s => !used.Contains(s) && strength[s] > 0) / (double)empty;
                    double score = covered - options.ExtraWeight * extra;
                    if (covered < options.MinCoverage || score < options.MinScore) continue;
                    if (!best.TryGetValue(bar, out var b) || score > b.Score + 1e-9 || (Math.Abs(score - b.Score) < 1e-9 && Math.Abs(seedBar - bar) < Math.Abs(b.SeedBar - bar)))
                        best[bar] = (seedBar, score, strength);
                }
            }
            // Ghosts, and runs of consecutive bars from one seed.
            GhostRun? run = null;
            foreach (int bar in best.Keys.Order())
            {
                var (seedBar, score, strength) = best[bar];
                int placed = 0;
                foreach (var (slot, offset) in byBar[seedBar])
                {
                    double t = SlotTime(grid, bar, slot, slots, perBar) + offset;
                    if (dismissedTimes?.Contains((lane, (long)Math.Round(t * 1000))) == true) continue;
                    ghosts.Add(new GhostHit(lane, t, strength[slot] > 0 ? strength[slot] : 0.25, seedBar, bar));
                    placed++;
                }
                if (run is { } r && r.SeedBar == seedBar && r.LastBar == bar - 1)
                    run = r with { LastBar = bar, Hits = r.Hits + placed, Score = Math.Min(r.Score, score) };
                else
                {
                    if (run is not null) runs.Add(run);
                    run = new GhostRun(lane, seedBar, bar, bar, placed, score);
                }
            }
            if (run is not null) runs.Add(run);
        }
        return new GhostResult(ghosts, runs);
    }

    /// <summary>A slot's time: bar, slot within it, slots per bar.</summary>
    public static double SlotTime(BeatGrid grid, int bar, int slot, int slots, int perBar) =>
        grid.TimeAt(bar * perBar + slot * (double)perBar / slots);

    /// <summary>4 (16ths) unless the hits sit closer to triplet 8ths (3 a beat).</summary>
    private static int SlotsPerBeat(BeatGrid grid, IReadOnlyList<double> times)
    {
        double Error(int per) => times.Sum(t => { double b = grid.BeatPosition(t) * per; return Math.Abs(b - Math.Round(b)); });
        return Error(3) < Error(4) * 0.5 ? 3 : 4;
    }
}
