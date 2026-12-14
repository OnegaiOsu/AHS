using System.Text.Json;
using HSAssist.Core.Drums;

namespace HSAssist.Server;

/// <summary>
/// Pattern ghost hits for a project (design doc "Pattern ghost hits"): found from the lanes' own
/// hits (each bar you filled is a seed) and the kit stems, kept apart from the hits. What the user
/// dismissed stays dismissed (ghosts.json). Accepting ghosts adds them as hits, one undo step.
/// </summary>
public static class Ghosts
{
    private sealed record GhostFile(List<DismissedBar>? Bars = null, List<DismissedHit>? Hits = null);
    public sealed record DismissedBar(string Lane, int Bar);
    public sealed record DismissedHit(string Lane, long Ms);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly object Gate = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ProjectSession, Dictionary<string, StemEvidence>> Evidence = new();

    public static string PathOf(ProjectSession p) => Path.Combine(p.OutDir, "ghosts.json");

    private static GhostFile Load(ProjectSession p)
    {
        try { return File.Exists(PathOf(p)) ? JsonSerializer.Deserialize<GhostFile>(File.ReadAllText(PathOf(p)), Json) ?? new() : new(); }
        catch (JsonException) { return new(); }
    }

    /// <summary>The kit stem a lane type is heard in (perc: the whole drum stem).</summary>
    public static string? StemOf(ProjectSession p, string laneType)
    {
        string[] wanted = laneType switch
        {
            "kick" => ["kick"],
            "snare" or "clap" => ["snare"],
            "hat" or "openhat" => ["hh", "hihat", "hat"],
            "tom" => ["toms", "tom"],
            "ride" => ["ride", "cymbals"],
            "crash" => ["crash", "cymbals"],
            _ => [],
        };
        return wanted.FirstOrDefault(w => p.Kit.Names.Contains(w, StringComparer.OrdinalIgnoreCase)) ?? (wanted.Length == 0 ? "drums" : null);
    }

    /// <summary>Ghosts for every lane with hits (stem envelopes are made once per project and kept).</summary>
    public static GhostResult Find(ProjectSession p)
    {
        var cache = Evidence.GetOrCreateValue(p);
        var file = Load(p);
        var hits = p.Lanes.ToDictionary(l => l.Id, l => p.Hits.Where(h => !h.Silent && string.Equals(h.Instrument, l.Id, StringComparison.OrdinalIgnoreCase)).Select(h => h.OutputTime).ToList(),
                                        StringComparer.OrdinalIgnoreCase);
        PatternGhosts.Evidence? StemFor(string lane)
        {
            var entry = p.Lanes.FirstOrDefault(l => string.Equals(l.Id, lane, StringComparison.OrdinalIgnoreCase));
            if (entry is null || StemOf(p, entry.Type) is not { } stem) return null;
            StemEvidence evidence;
            lock (cache)
                if (!cache.TryGetValue(stem, out evidence!))
                    cache[stem] = evidence = new StemEvidence(stem == "drums" ? p.Drums : p.Kit[stem]);
            return evidence.At;
        }
        var bars = (file.Bars ?? []).Select(b => (b.Lane, b.Bar)).ToHashSet();
        var times = (file.Hits ?? []).Select(h => (h.Lane, h.Ms)).ToHashSet();
        return PatternGhosts.Find(p.Grid, hits, StemFor, p.Mix.DurationSeconds, bars, times);
    }

    /// <summary>Dismisses ghosts: whole bars of a lane, or single ghosts by time.</summary>
    public static void Dismiss(ProjectSession p, IEnumerable<(string Lane, int Bar)> bars, IEnumerable<(string Lane, double Time)> ghosts)
    {
        lock (Gate)
        {
            var file = Load(p);
            var b = (file.Bars ?? []).Concat(bars.Select(x => new DismissedBar(x.Lane, x.Bar))).Distinct().ToList();
            var h = (file.Hits ?? []).Concat(ghosts.Select(x => new DismissedHit(x.Lane, (long)Math.Round(x.Time * 1000)))).Distinct().ToList();
            File.WriteAllText(PathOf(p), JsonSerializer.Serialize(new GhostFile(b, h), Json));
        }
    }

    /// <summary>Accepted ghosts become hits, one undo step.</summary>
    public static int Accept(ProjectSession p, IEnumerable<GhostHit> ghosts)
    {
        var lanes = ghosts.GroupBy(g => g.Lane, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Select(x => x.Time).ToList(), StringComparer.OrdinalIgnoreCase);
        int n = lanes.Sum(kv => kv.Value.Count);
        return n == 0 ? 0 : p.AddTake(lanes, $"Accept {n} ghost hit{(n == 1 ? "" : "s")}");
    }
}
