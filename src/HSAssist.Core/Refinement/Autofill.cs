using HSAssist.Core.Drums;
using HSAssist.Core.Sounds;

namespace HSAssist.Core.Refinement;

/// <summary>A hit the user placed (or kept) in the example window, on a sample lane (kick, clap, hat, ...).</summary>
public sealed record Placement(string Lane, double Time);

/// <param name="Neighbours">How many of the closest example sounds vote on each attack.</param>
/// <param name="ToleranceSeconds">An attack within this of a placement is that placement's sound.</param>
/// <param name="UnknownFactor">An attack further from every example than this times the examples' own
/// typical spacing (90th percentile of their nearest-neighbour distances) is a sound the window does not
/// have: autofill leaves the transcription's hits there as they were.</param>
/// <param name="KeepUnmatched">Keep the transcription's hits where the drum stem shows no attack the examples
/// could label (attacks too quiet for the onset picker, or hits under others): autofill then corrects the
/// transcription where it can judge, instead of replacing it.</param>
/// <param name="MinShare">An attack whose winning vote has less than this share of the neighbours' weight is
/// left as the transcription had it, like an unknown sound: autofill only overrules it when the examples agree.</param>
public sealed record AutofillOptions(int Neighbours = 5, double ToleranceSeconds = 0.035, double UnknownFactor = 1.5, int MinExamples = 2,
                                     bool KeepUnmatched = true, double MinShare = 0.9, double AddShare = 0.95, double AddFactor = 1.0);

/// <param name="Hits">The new hits for the filled lanes outside the window (raw attack times, not snapped).</param>
/// <param name="Lanes">Lanes that were filled (those with at least <see cref="AutofillOptions.MinExamples"/> placements).</param>
/// <param name="Replaces">The drum lanes whose hits outside the window these replace.</param>
public sealed record AutofillResult(List<DrumHit> Hits, IReadOnlyList<string> Lanes, IReadOnlyList<DrumLane> Replaces,
                                    int Examples, int Attacks, int Unknown, IReadOnlyDictionary<string, int> PerLane);

/// <summary>
/// Placement, then autofill: the user marks every hit in a short window (20 to 60 s), and the rest of
/// the song is labelled from those examples. Each attack in the drum stem is described as the sound
/// groups do (loudness taken out, so volume automation does not change it) and takes the lanes of its
/// closest example sounds by weighted vote. Attacks in the window the user did not mark are examples
/// of "no hit", so ghost attacks and bleed stay empty. Velocities follow each attack's level against the
/// lane's loud examples, so automation shows. An attack unlike anything in the window keeps whatever
/// the transcription had there.
/// </summary>
public static class Autofill
{
    public static AutofillResult Run(IReadOnlyList<SoundClip> clips, MelSpectrogram drumMel, IReadOnlyList<Placement> placements,
                                     double windowStart, double windowEnd, IReadOnlyList<DrumHit> existing, AutofillOptions? options = null,
                                     IReadOnlyCollection<DrumLane>? keep = null, Func<string, DrumLane>? drumLaneOf = null)
    {
        // Lanes are sample lanes (kick, clap, ...) or, from the editor, project lanes ("kick-2", "perc"),
        // whose drum lane drumLaneOf gives; their new hits carry the project lane.
        options ??= new AutofillOptions();
        double tol = options.ToleranceSeconds;
        bool InWindow(double t) => t >= windowStart - tol && t <= windowEnd + tol;

        // Examples: every attack in the window, labelled with the lanes placed on it ("" = no hit),
        // plus placements the onset picker missed, described at the placement's own time.
        var inside = placements.Where(p => InWindow(p.Time)).ToList();
        var examples = new List<(float[] Shape, string Label, double LevelDb)>();
        var used = new HashSet<Placement>();
        foreach (var clip in clips.Where(c => InWindow(c.Time)))
        {
            var near = inside.Where(p => Math.Abs(p.Time - clip.Time) <= tol).ToList();
            used.UnionWith(near);
            examples.Add((clip.Shape, Label(near.Select(p => p.Lane)), clip.LevelDb));
        }
        foreach (var group in inside.Where(p => !used.Contains(p)).GroupBy(p => Math.Round(p.Time / tol)))
            examples.Add((ClipExtractor.Shape(drumMel, group.Min(p => p.Time)), Label(group.Select(p => p.Lane)), double.NaN));

        var lanes = examples.SelectMany(e => Lanes(e.Label)).GroupBy(l => l)
            .Where(g => g.Count() >= options.MinExamples).Select(g => g.Key).Order().ToList();
        // A lane replaces its own drum lanes outside the window (clap also v1's snares, hat also open hats),
        // except those another instrument owns (`keep`), whose hits are left alone.
        var replaces = drumLaneOf is not null
            ? lanes.Select(drumLaneOf).Distinct().ToList()
            : lanes.SelectMany(lane => SampleRefinement.DrumLanesOf(lane)
                    .Where(d => !lanes.Any(other => other != lane && Own(other) == d) && (keep is null || !keep.Contains(d) || Own(lane) == d)))
                .Distinct().ToList();
        if (lanes.Count == 0)
            return new AutofillResult([], [], [], examples.Count, 0, 0, new Dictionary<string, int>());

        // How far apart examples of the same sound usually are: beyond a multiple of that, an attack is new.
        var nearest = examples.Select((e, i) => examples.Where((_, j) => j != i).Select(o => ClipExtractor.Distance(e.Shape, o.Shape))
            .DefaultIfEmpty(float.MaxValue).Min()).Where(d => d < float.MaxValue).Order().ToList();
        double unknownBeyond = nearest.Count == 0 ? double.MaxValue : nearest[(int)(0.9 * (nearest.Count - 1))] * options.UnknownFactor;

        // Loud level per lane, for velocities (the 90th percentile of the examples' attack levels).
        var loud = lanes.ToDictionary(lane => lane, lane =>
        {
            var levels = examples.Where(e => Lanes(e.Label).Contains(lane) && !double.IsNaN(e.LevelDb)).Select(e => e.LevelDb).Order().ToList();
            return levels.Count == 0 ? 0 : levels[(int)(0.9 * (levels.Count - 1))];
        });

        var hits = new List<DrumHit>();
        var perLane = lanes.ToDictionary(l => l, _ => 0);
        int attacks = 0, unknown = 0;
        var unknownTimes = new List<double>();
        var judged = new List<double>();
        foreach (var clip in clips.Where(c => !InWindow(c.Time)))
        {
            attacks++;
            var closest = examples.Select(e => (e.Label, Distance: ClipExtractor.Distance(clip.Shape, e.Shape)))
                .OrderBy(x => x.Distance).Take(options.Neighbours).ToList();
            if (closest.Count == 0 || closest[0].Distance > unknownBeyond)
            {
                unknown++;
                unknownTimes.Add(clip.Time);
                continue;
            }
            var votes = closest.GroupBy(x => x.Label).Select(g => (Label: g.Key, Weight: g.Sum(x => 1.0 / (x.Distance + 0.01))))
                .OrderByDescending(v => v.Weight).ToList();
            double share = votes[0].Weight / votes.Sum(v => v.Weight);
            if (share < options.MinShare)
            {
                unknown++;
                unknownTimes.Add(clip.Time);
                continue;
            }
            judged.Add(clip.Time);
            foreach (string lane in Lanes(votes[0].Label).Where(lanes.Contains))
            {
                // A hit the transcription did not have needs the examples to agree more, and to be closer.
                bool isNew = !existing.Any(h => Math.Abs(h.Time - clip.Time) <= tol
                                                && (drumLaneOf is null ? SampleRefinement.DrumLanesOf(lane).Contains(h.Lane) : h.Instrument == lane));
                if (isNew && (share < options.AddShare || closest[0].Distance > unknownBeyond / options.UnknownFactor * options.AddFactor)) continue;
                double velocity = Math.Clamp(1 + (clip.LevelDb - loud[lane]) / 36, 0.05, 1);
                hits.Add(new DrumHit(drumLaneOf?.Invoke(lane) ?? SoundBoard.LaneOf(lane), clip.Time, velocity, share)
                         { Flag = "autofill", Instrument = drumLaneOf is null ? null : lane });
                perLane[lane]++;
            }
        }
        // Where the window had nothing like the attack, the transcription's own hits stay; with
        // KeepUnmatched, so do its hits where no attack was judged at all.
        foreach (var hit in existing.Where(h => replaces.Contains(h.Lane) && !InWindow(h.Time)))
        {
            bool atUnknown = unknownTimes.Any(t => Math.Abs(t - hit.Time) <= tol);
            bool atJudged = judged.Any(t => Math.Abs(t - hit.Time) <= tol);
            bool alreadyFilled = hits.Any(h => h.Lane == hit.Lane && Math.Abs(h.Time - hit.Time) <= tol);
            if (!alreadyFilled && (atUnknown || (options.KeepUnmatched && !atJudged))) hits.Add(hit);
        }

        return new AutofillResult(hits.OrderBy(h => h.Time).ThenBy(h => h.Lane).ToList(), lanes, replaces, examples.Count, attacks, unknown, perLane);
    }

    private static string Label(IEnumerable<string> lanes) => string.Join('+', lanes.Select(l => l.ToLowerInvariant()).Distinct().Order());

    private static IEnumerable<string> Lanes(string label) => label.Length == 0 ? [] : label.Split('+');

    /// <summary>The drum lane a sample lane writes its own hits to.</summary>
    private static DrumLane Own(string lane) => SoundBoard.LaneOf(lane);
}
