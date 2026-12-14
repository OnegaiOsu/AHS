using HSAssist.Core.Beats;
using HSAssist.Core.Drums;

namespace HSAssist.Tests.Drums;

public sealed class PatternGhostsTests
{
    // 120 BPM, 4/4: a beat every 0.5 s, a bar every 2 s, 16 bars.
    private static readonly BeatGrid Grid = new([.. Enumerable.Range(0, 65).Select(i => i * 0.5)], 4, [new TempoSegment(0, 64, 0.5, true, 0)], 32);

    /// <summary>A stem that plays at these times (and is quiet elsewhere).</summary>
    private static PatternGhosts.Evidence Stem(IEnumerable<double> attacks)
    {
        var list = attacks.ToList();
        return t => list.Any(a => Math.Abs(a - t) < 0.02) ? (18, -3) : (1, -40);
    }

    [Fact]
    public void A_seed_bar_is_proposed_where_the_stem_plays_the_same_slots()
    {
        // The song's kick plays 1 and 3 in bars 0-7, then four on the floor in bars 8-15.
        var attacks = Enumerable.Range(0, 8).SelectMany(b => new[] { b * 2.0, b * 2.0 + 1 })
            .Concat(Enumerable.Range(8, 8).SelectMany(b => Enumerable.Range(0, 4).Select(q => b * 2.0 + q * 0.5))).ToList();
        // You placed bar 1 (1 and 3) and bar 9 (four on the floor), the second a little late (swing kept).
        var hits = new Dictionary<string, List<double>> { ["kick"] = [2.0, 3.0, 18.01, 18.51, 19.01, 19.51] };
        var result = PatternGhosts.Find(Grid, hits, _ => Stem(attacks), 32);

        var early = result.Ghosts.Where(g => g.Bar < 8).ToList();
        Assert.Equal(7 * 2, early.Count);                       // bars 0, 2-7: two each, from seed bar 1
        Assert.All(early, g => Assert.Equal(1, g.SeedBar));
        var late = result.Ghosts.Where(g => g.Bar >= 8).ToList();
        Assert.Equal(7 * 4, late.Count);                         // bars 8, 10-15 from seed bar 9
        Assert.All(late, g => Assert.Equal(9, g.SeedBar));
        Assert.Contains(late, g => Math.Abs(g.Time - 16.01) < 1e-6);   // the seed's 10 ms lateness carried over
        // Runs: bar 0, bars 2-7 (seed 1); bar 8, bars 10-15 (seed 9).
        Assert.Equal(4, result.Runs.Count);
        Assert.Contains(result.Runs, r => r is { SeedBar: 1, FirstBar: 2, LastBar: 7 });
    }

    [Fact]
    public void A_bar_where_the_stem_plays_something_else_gets_no_ghosts_and_dismissed_ones_stay_away()
    {
        // The stem plays 8ths everywhere: a 1-and-3 seed explains too little of it.
        var attacks = Enumerable.Range(0, 64).Select(i => i * 0.125 * 4).Concat(Enumerable.Range(0, 128).Select(i => i * 0.125 * 2)).ToList();
        var hits = new Dictionary<string, List<double>> { ["kick"] = [2.0, 3.0] };
        Assert.Empty(PatternGhosts.Find(Grid, hits, _ => Stem(attacks), 32).Ghosts);

        var clean = Enumerable.Range(0, 16).SelectMany(b => new[] { b * 2.0, b * 2.0 + 1 }).ToList();
        var dismissedBars = new HashSet<(string, int)> { ("kick", 4) };
        var dismissedTimes = new HashSet<(string, long)> { ("kick", 10_000) };   // bar 5's first hit
        var result = PatternGhosts.Find(Grid, hits, _ => Stem(clean), 32, dismissedBars, dismissedTimes);
        Assert.DoesNotContain(result.Ghosts, g => g.Bar == 4);
        Assert.DoesNotContain(result.Ghosts, g => Math.Abs(g.Time - 10.0) < 1e-6);
        Assert.Contains(result.Ghosts, g => Math.Abs(g.Time - 11.0) < 1e-6);
    }
}
