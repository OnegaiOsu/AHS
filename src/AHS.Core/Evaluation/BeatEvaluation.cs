namespace HSAssist.Core.Evaluation;

/// <summary>Beat-tracking scores in the usual MIR form (mir_eval's F-measure with a ±70 ms window).</summary>
public sealed record BeatScore(
    int ReferenceCount,
    int EstimateCount,
    int Matched,
    double FMeasure,
    double MeanErrorMs,
    double MedianAbsErrorMs,
    double P95AbsErrorMs,
    double WithinTenMsShare)
{
    public static BeatScore Compare(IReadOnlyList<double> reference, IReadOnlyList<double> estimate, double window = 0.07)
    {
        // Greedy one-to-one matching in time order is exact here, because both lists are
        // sorted and beats are much further apart than twice the window.
        var errors = new List<double>();
        int j = 0;
        foreach (double r in reference)
        {
            while (j < estimate.Count && estimate[j] < r - window) j++;
            if (j < estimate.Count && Math.Abs(estimate[j] - r) <= window)
            {
                errors.Add(estimate[j] - r);
                j++;
            }
        }

        int matched = errors.Count;
        double precision = estimate.Count == 0 ? 0 : (double)matched / estimate.Count;
        double recall = reference.Count == 0 ? 0 : (double)matched / reference.Count;
        double f = precision + recall == 0 ? 0 : 2 * precision * recall / (precision + recall);
        var abs = errors.Select(Math.Abs).Order().ToArray();
        return new BeatScore(
            reference.Count, estimate.Count, matched, f,
            matched == 0 ? double.NaN : errors.Average() * 1000,
            matched == 0 ? double.NaN : abs[abs.Length / 2] * 1000,
            matched == 0 ? double.NaN : abs[(int)Math.Min(abs.Length - 1, Math.Ceiling(0.95 * abs.Length) - 1)] * 1000,
            reference.Count == 0 ? 0 : (double)abs.Count(e => e <= 0.010) / reference.Count);
    }
}
