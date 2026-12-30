using HSAssist.Core.Beats;

namespace HSAssist.Core.Drums;

public sealed record GridAlignment(BeatGrid Grid, double OffsetSeconds, int Evidence, string Note);

/// <summary>
/// Cross-checks the beat grid (found on the full mix) against the drum transients. Beat This!
/// places beats a few milliseconds after the attack of the kick and snare; if loud kick and
/// snare hits near the beats agree on a consistent offset, the grid is moved onto them, so
/// snapped notes land on the attacks rather than slightly after them.
/// </summary>
public static class GridAligner
{
    private const double SearchWindow = 0.040;    // hits further from a beat than this are not evidence
    private const double MaxOffset = 0.035;       // larger offsets mean something else is wrong: leave the grid
    private const double MaxSpread = 0.012;       // median absolute deviation the offsets may have
    private const int MinEvidence = 16;

    public static GridAlignment AlignToHits(BeatGrid grid, IReadOnlyList<DrumHit> hits)
    {
        var offsets = new List<double>();
        foreach (var hit in hits)
        {
            if (hit.Lane is not (DrumLane.Kick or DrumLane.Snare or DrumLane.Clap) || hit.Velocity < 0.5) continue;
            double position = grid.BeatPosition(hit.Time);
            int beat = (int)Math.Round(position);
            if (beat < 0 || beat >= grid.BeatTimes.Count) continue;
            if (!(grid.SegmentOf(beat)?.Steady ?? false)) continue;
            double offset = hit.Time - grid.BeatTimes[beat];
            if (Math.Abs(offset) <= SearchWindow) offsets.Add(offset);
        }

        if (offsets.Count < MinEvidence)
            return new GridAlignment(grid, 0, offsets.Count, "not enough kick/snare hits on steady beats; grid unchanged");

        double median = Median(offsets);
        double spread = Median(offsets.Select(o => Math.Abs(o - median)).ToList());
        if (Math.Abs(median) > MaxOffset || spread > MaxSpread)
            return new GridAlignment(grid, 0, offsets.Count,
                $"drum offsets disagree (median {median * 1000:F1} ms, spread {spread * 1000:F1} ms); grid unchanged, worth a manual look");

        return new GridAlignment(grid.Shifted(median), median, offsets.Count,
            $"grid moved {median * 1000:+0.0;-0.0} ms onto {offsets.Count} kick/snare attacks (spread {spread * 1000:F1} ms)");
    }

    private static double Median(List<double> values)
    {
        var sorted = values.Order().ToArray();
        int mid = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[mid] : 0.5 * (sorted[mid - 1] + sorted[mid]);
    }
}
