using System.Globalization;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Refinement;

namespace HSAssist.Server;

/// <summary>What keeping an older project's hits where they played changed (times in milliseconds).</summary>
/// <param name="Hits">Hits looked at.</param>
/// <param name="Pulled">Hits that were kept in one place and played in another.</param>
/// <param name="Fine">Of those, the ones put exactly on a finer line of the grid (1/6, 1/12, 1/16, or a triplet in a straight bar) and pulled off it.</param>
/// <param name="Joined">Of the pulled hits, the ones that played at the very time of another hit of their lane.</param>
public sealed record PlayedTimes(int Hits, int Pulled, int Fine, int Joined, double MedianMs, double LargestMs, double LargestFineMs)
{
    /// <summary>A hit this close to a grid line (seconds) was put on it by the grid, not by hand.</summary>
    private const double OnLine = 0.0001;

    /// <summary>For the message after opening; null when no hit was pulled off a line it was put on.</summary>
    public string? Note => Fine == 0 ? null
        : $"{Fine} hit{(Fine == 1 ? " was" : "s were")} drawn on a finer grid line but played up to {LargestFineMs.ToString("0", CultureInfo.InvariantCulture)} ms beside it. "
          + $"{(Fine == 1 ? "It still plays" : "They still play")} there, so the project sounds as before: drag {(Fine == 1 ? "it" : "them")} back if you want the line. New hits now stay where you put them.";

    /// <summary>Gives every hit of these lanes the time it played at.</summary>
    public static PlayedTimes Carry(SongCorrections corrections, IEnumerable<string> lanes, BeatGrid grid)
    {
        // All lanes together: a bar's hits chose its grid between them.
        var all = new List<DrumHit>();
        foreach (string lane in lanes)
            if (corrections.TryGetValue(lane, out var own))
                for (int i = 0; i < own.Hits.Count; i++) all.Add(new DrumHit(default, own.Hits[i].Time, own.Hits[i].Velocity, 1) { Instrument = lane, Note = i });
        var by = new List<double>();
        int fine = 0, joined = 0;
        double largestFine = 0;
        foreach (var hit in GridQuantizer.Snap([.. all.OrderBy(h => h.Time)], grid))
        {
            var own = corrections[hit.Instrument!].Hits;
            own[hit.Note!.Value] = own[hit.Note.Value] with { Time = hit.OutputTime };
            double moved = Math.Abs(hit.OutputTime - hit.Time);
            if (moved <= 0.0005) continue;
            by.Add(moved * 1000);
            if (!IsOnLine(hit.Time, grid)) continue;
            fine++;
            largestFine = Math.Max(largestFine, moved * 1000);
        }
        foreach (string lane in lanes)
            if (corrections.TryGetValue(lane, out var own)) joined += own.Hits.GroupBy(h => h.Time).Sum(g => g.Count() - 1);
        by.Sort();
        return new(all.Count, by.Count, fine, joined, by.Count == 0 ? 0 : by[by.Count / 2], by.Count == 0 ? 0 : by[^1], largestFine);
    }

    /// <summary>Whether a time is on a line of the finest straight or triplet grid the app draws.</summary>
    private static bool IsOnLine(double time, BeatGrid grid)
    {
        double beat = grid.BeatPosition(time);
        return new[] { 16, 24 }.Any(steps => Math.Abs(grid.TimeAt(Math.Round(beat * steps) / steps) - time) <= OnLine);
    }
}
