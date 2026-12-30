using HSAssist.Core.Dsp;

namespace HSAssist.Core.Drums;

/// <param name="MinGapSeconds">Closest two onsets in one stem may be (a drummer's fastest roll on that piece).</param>
/// <param name="Sensitivity">Peak-picking threshold above the local mean of the onset curve, as a
/// fraction of the curve's 95th percentile. Lower finds more (and more false) onsets.</param>
/// <param name="MinRiseDb">How much the envelope must rise from just before the onset to its peak.
/// Real hits jump by far more; ringing tails and modulated sustains re-trigger the spectral
/// flux with only a small rise, and this rejects them.</param>
public sealed record OnsetOptions(double MinGapSeconds = 0.04, double Sensitivity = 0.12, double MinRiseDb = 6);

/// <summary>A detected onset in one stem.</summary>
/// <param name="Time">Start of the transient in seconds (refined on the waveform envelope).</param>
/// <param name="Peak">Envelope peak just after the onset (linear amplitude).</param>
/// <param name="DecaySeconds">Time from the peak until the envelope has fallen 20 dB, or until the next onset.</param>
/// <param name="CentroidHz">Spectral centroid of the attack, used to tell toms apart.</param>
public sealed record Onset(double Time, double Peak, double DecaySeconds, double CentroidHz)
{
    public double PeakDb => 20 * Math.Log10(Math.Max(Peak, 1e-9));
}

/// <summary>
/// Finds drum onsets in one separated stem: log-magnitude spectral flux at a 2.9 ms hop for
/// detection, then the waveform envelope for an exact start time, loudness, decay and timbre.
/// </summary>
public static class OnsetDetector
{
    private const int NFft = 1024;
    private const int Hop = 128;

    public static List<Onset> Detect(float[] mono, int sampleRate, OnsetOptions? options = null)
    {
        options ??= new OnsetOptions();
        var stft = new Stft(new StftSettings(NFft, Hop));
        var spec = stft.Forward(mono);
        var flux = SpectralFlux(spec);
        var envelope = Envelope(mono, sampleRate);

        var peakFrames = PickPeaks(flux, sampleRate, options);
        var onsets = new List<Onset>(peakFrames.Count);
        for (int i = 0; i < peakFrames.Count; i++)
        {
            int frame = peakFrames[i];
            // The flux frame is centred on frame * Hop; the transient lies within that window.
            int from = Math.Max(0, frame * Hop - NFft / 2);
            int to = Math.Min(envelope.Length - 1, frame * Hop + NFft / 2 + sampleRate / 50);
            int peakAt = from;
            for (int s = from; s <= to; s++)
                if (envelope[s] > envelope[peakAt]) peakAt = s;
            float peak = envelope[peakAt];
            if (peak <= 0) continue;

            // Walk back from the peak to where the envelope was a quarter of it, or stopped falling:
            // the transient start.
            int start = peakAt;
            int limit = Math.Max(1, peakAt - sampleRate * 30 / 1000);
            while (start > limit && envelope[start] > 0.25f * peak && envelope[start - 1] <= envelope[start]) start--;

            // Rise from the level just before the start (lowest point in the 10 ms before it).
            float before = envelope[start];
            for (int s = Math.Max(0, start - sampleRate / 100); s < start; s++)
                before = Math.Min(before, envelope[s]);
            if (20 * Math.Log10(peak / Math.Max(before, 1e-9f)) < options.MinRiseDb) continue;

            int next = i + 1 < peakFrames.Count ? peakFrames[i + 1] * Hop : envelope.Length;
            double decay = DecayTime(envelope, peakAt, Math.Max(peakAt + 1, Math.Min(next, envelope.Length)), sampleRate);
            onsets.Add(new Onset((double)start / sampleRate, peak, decay, Centroid(spec, frame + 1, sampleRate)));
        }
        return RemoveCloseDuplicates(onsets, options.MinGapSeconds);
    }

    /// <summary>Half-wave rectified frame-to-frame increase of log magnitude, averaged over bins.</summary>
    private static float[] SpectralFlux(Spectrogram spec)
    {
        int frames = spec.Frames, bins = spec.Bins;
        var flux = new float[frames];
        var previous = new float[bins];
        for (int t = 0; t < frames; t++)
        {
            double sum = 0;
            for (int k = 0; k < bins; k++)
            {
                float re = spec.Real[k * frames + t], im = spec.Imag[k * frames + t];
                float log = MathF.Log(1 + 1000 * MathF.Sqrt(re * re + im * im));
                if (t > 0) sum += Math.Max(0, log - previous[k]);
                previous[k] = log;
            }
            flux[t] = (float)(sum / bins);
        }
        return flux;
    }

    /// <summary>Local maxima above a moving-average threshold, at least MinGap apart.</summary>
    private static List<int> PickPeaks(float[] flux, int sampleRate, OnsetOptions options)
    {
        double frameRate = (double)sampleRate / Hop;
        int radius = Math.Max(1, (int)(options.MinGapSeconds * frameRate / 2));
        int meanRadius = (int)(0.1 * frameRate);
        double scale = Percentile(flux, 0.95);
        if (scale <= 0) return [];
        double delta = options.Sensitivity * scale;

        // Prefix sums give the moving mean in O(1) per frame.
        var prefix = new double[flux.Length + 1];
        for (int t = 0; t < flux.Length; t++) prefix[t + 1] = prefix[t] + flux[t];

        var peaks = new List<int>();
        for (int t = 1; t < flux.Length - 1; t++)
        {
            int a = Math.Max(0, t - meanRadius), b = Math.Min(flux.Length, t + meanRadius + 1);
            double mean = (prefix[b] - prefix[a]) / (b - a);
            if (flux[t] < mean + delta) continue;

            bool isMax = true;
            for (int k = Math.Max(0, t - radius); k <= Math.Min(flux.Length - 1, t + radius) && isMax; k++)
                isMax = flux[k] < flux[t] || (flux[k] == flux[t] && k >= t);
            if (isMax) peaks.Add(t);
        }
        return peaks;
    }

    /// <summary>
    /// Peak-hold envelope of the rectified signal: instant attack, 20 ms release. The release is
    /// long enough to bridge the gaps between cycles of a 40 Hz kick, so the envelope does not
    /// dip inside one hit.
    /// </summary>
    internal static float[] Envelope(float[] x, int sampleRate)
    {
        var env = new float[x.Length];
        float release = MathF.Exp(-1f / (0.020f * sampleRate));
        float level = 0;
        for (int i = 0; i < x.Length; i++)
        {
            float a = Math.Abs(x[i]);
            level = a > level ? a : level * release;
            env[i] = level;
        }
        return env;
    }

    private static double DecayTime(float[] envelope, int peakAt, int end, int sampleRate)
    {
        float target = envelope[peakAt] * 0.1f;     // -20 dB
        int maxEnd = Math.Min(end, peakAt + sampleRate);
        for (int s = peakAt; s < maxEnd; s++)
            if (envelope[s] < target)
                return (double)(s - peakAt) / sampleRate;
        return (double)(maxEnd - peakAt) / sampleRate;
    }

    private static double Centroid(Spectrogram spec, int frame, int sampleRate)
    {
        frame = Math.Clamp(frame, 0, spec.Frames - 1);
        double weighted = 0, total = 0;
        for (int k = 1; k < spec.Bins; k++)
        {
            float re = spec.Real[k * spec.Frames + frame], im = spec.Imag[k * spec.Frames + frame];
            double magnitude = Math.Sqrt(re * re + im * im);
            weighted += magnitude * k;
            total += magnitude;
        }
        return total == 0 ? 0 : weighted / total * sampleRate / NFft;
    }

    /// <summary>Two detections of one transient can refine to nearly the same start; keep the louder.</summary>
    private static List<Onset> RemoveCloseDuplicates(List<Onset> onsets, double minGap)
    {
        var kept = new List<Onset>();
        foreach (var onset in onsets.OrderBy(o => o.Time))
        {
            if (kept.Count > 0 && onset.Time - kept[^1].Time < minGap)
            {
                if (onset.Peak > kept[^1].Peak) kept[^1] = onset;
                continue;
            }
            kept.Add(onset);
        }
        return kept;
    }

    internal static double Percentile(IReadOnlyList<float> values, double p)
    {
        if (values.Count == 0) return 0;
        var sorted = values.Order().ToArray();
        return sorted[(int)Math.Clamp(Math.Round(p * (sorted.Length - 1)), 0, sorted.Length - 1)];
    }
}
