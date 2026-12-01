namespace HSAssist.Core.Beats;

/// <summary>Beat and downbeat times in seconds, as detected (before any grid fitting).</summary>
public sealed record DetectedBeats(double[] Beats, double[] Downbeats);

/// <summary>
/// Beat This!'s "minimal" post-processing: local maxima within ±3 frames whose logit is
/// above 0, adjacent peaks merged, downbeats snapped to the nearest beat. One addition:
/// each isolated peak is refined below the 20 ms frame step by fitting a parabola through
/// the logits around it, because the drum grid later needs millisecond accuracy.
/// </summary>
public static class BeatPicker
{
    private const int PeakRadius = 3;

    public static DetectedBeats Pick(BeatActivations activations)
    {
        double fps = activations.FramesPerSecond;
        var beats = PeakTimes(activations.Beat, fps);
        var downbeats = PeakTimes(activations.Downbeat, fps);

        if (beats.Length > 0)
        {
            for (int i = 0; i < downbeats.Length; i++)
                downbeats[i] = beats.MinBy(b => Math.Abs(b - downbeats[i]));
            downbeats = downbeats.Distinct().Order().ToArray();
        }
        return new DetectedBeats(beats, downbeats);
    }

    private static double[] PeakTimes(float[] logits, double fps)
    {
        var peaks = new List<int>();
        for (int t = 0; t < logits.Length; t++)
        {
            if (logits[t] <= 0) continue;
            bool isMax = true;
            for (int k = Math.Max(0, t - PeakRadius); k <= Math.Min(logits.Length - 1, t + PeakRadius) && isMax; k++)
                isMax = logits[k] <= logits[t];
            if (isMax) peaks.Add(t);
        }

        // Merge runs of adjacent peak frames (a flat top) into their mean position.
        var times = new List<double>();
        for (int i = 0; i < peaks.Count;)
        {
            int j = i;
            while (j + 1 < peaks.Count && peaks[j + 1] - peaks[j] <= 1) j++;
            double frame = j > i ? peaks.Skip(i).Take(j - i + 1).Average() : Refine(logits, peaks[i]);
            times.Add(frame / fps);
            i = j + 1;
        }
        return times.ToArray();
    }

    /// <summary>Vertex of the parabola through the logits at t-1, t, t+1.</summary>
    private static double Refine(float[] logits, int t)
    {
        if (t == 0 || t == logits.Length - 1) return t;
        double a = logits[t - 1], b = logits[t], c = logits[t + 1];
        double denominator = a - 2 * b + c;
        if (denominator >= 0) return t;   // not a strict maximum
        double offset = 0.5 * (a - c) / denominator;
        return t + Math.Clamp(offset, -0.5, 0.5);
    }
}
