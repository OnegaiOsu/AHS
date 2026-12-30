using HSAssist.Core.Beats;

namespace HSAssist.Core.Drums;

public enum QuantizeMode
{
    /// <summary>Keep every hit where it was heard.</summary>
    Off,
    /// <summary>Snap only inside constant-tempo stretches (programmed music); leave drifting live playing alone.</summary>
    Auto,
    /// <summary>Snap everything.</summary>
    On,
}

/// <param name="MaxShiftSeconds">A hit further than this from every grid slot is left where it is
/// (a flam, a roll or a deliberate push). The window is also capped at 45 % of a slot.</param>
public sealed record QuantizeOptions(QuantizeMode Mode = QuantizeMode.Auto, double MaxShiftSeconds = 0.035);

/// <summary>
/// Snaps hits to the beat grid. Each bar is snapped either to straight sixteenths or to
/// eighth-note triplets, whichever explains its hits better, so a shuffle bar does not get
/// forced onto a straight grid. The original time is always kept on the hit. The app does not move placed hits with it any
/// more; it works out where the hits of an older project played, so its result must not change.
/// </summary>
public static class GridQuantizer
{
    private const int Straight = 4;   // slots per beat
    private const int Triplet = 3;

    public static List<DrumHit> Snap(IReadOnlyList<DrumHit> hits, BeatGrid grid, QuantizeOptions? options = null)
    {
        options ??= new QuantizeOptions();
        if (options.Mode == QuantizeMode.Off)
            return hits.ToList();

        var result = new List<DrumHit>(hits.Count);
        foreach (var bar in hits.GroupBy(h => (int)Math.Floor(grid.BeatPosition(h.Time) / grid.BeatsPerBar)))
        {
            var barHits = bar.ToList();
            int slots = ChooseSubdivision(barHits, grid);
            foreach (var hit in barHits)
            {
                double position = grid.BeatPosition(hit.Time);
                bool steady = grid.SegmentOf((int)Math.Floor(position))?.Steady ?? false;
                if (options.Mode == QuantizeMode.Auto && !steady)
                {
                    result.Add(hit);
                    continue;
                }

                double slot = Math.Round(position * slots) / slots;
                double snapped = grid.TimeAt(slot);
                double slotSeconds = (grid.TimeAt(Math.Floor(position) + 1) - grid.TimeAt(Math.Floor(position))) / slots;
                double window = Math.Min(options.MaxShiftSeconds, 0.45 * slotSeconds);
                result.Add(Math.Abs(snapped - hit.Time) <= window
                    ? hit with { SnappedTime = snapped }
                    : hit with { Flag = hit.Flag ?? "off-grid" });
            }
        }
        return result.OrderBy(h => h.OutputTime).ThenBy(h => h.Lane).ToList();
    }

    /// <summary>Triplets win a bar only when they fit clearly better and some hits sit on triplet-only slots.</summary>
    private static int ChooseSubdivision(List<DrumHit> hits, BeatGrid grid)
    {
        double straightError = 0, tripletError = 0;
        int tripletOnly = 0;
        foreach (var hit in hits)
        {
            double position = grid.BeatPosition(hit.Time);
            double s = Math.Abs(position * Straight - Math.Round(position * Straight)) / Straight;
            double t = Math.Abs(position * Triplet - Math.Round(position * Triplet)) / Triplet;
            straightError += s * s;
            tripletError += t * t;
            double fraction = position - Math.Floor(position);
            if (Math.Abs(fraction - 1.0 / 3) < 0.05 || Math.Abs(fraction - 2.0 / 3) < 0.05)
                tripletOnly++;
        }
        return tripletOnly >= 2 && tripletError < 0.5 * straightError ? Triplet : Straight;
    }
}
