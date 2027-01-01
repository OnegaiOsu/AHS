using AHS.Core.Audio;

namespace AHS.Osu;

/// <summary>
/// Checks on one sample file from the ranking criteria: at least 25 ms long, its peak within
/// 5 ms of the start, and a silent file only as the 44-byte file the criteria name.
/// </summary>
public static class SampleChecks
{
    public const double MinLengthMs = 25;
    public const double MaxPeakDelayMs = 5;
    public const int SilentFileBytes = 44;

    /// <summary>Problems found, in plain words (none when the file is fine).</summary>
    public static IReadOnlyList<string> Check(string path)
    {
        AudioBuffer audio;
        try
        {
            audio = AudioFile.Read(path);
        }
        catch (Exception ex)
        {
            return [$"can't be read ({ex.Message})"];
        }

        var problems = new List<string>();
        double lengthMs = 1000.0 * audio.Length / audio.SampleRate;
        float peak = 0;
        for (int c = 0; c < audio.ChannelCount; c++)
        {
            var data = audio.Channels[c];
            for (int i = 0; i < data.Length; i++)
                if (Math.Abs(data[i]) > peak) peak = Math.Abs(data[i]);
        }

        if (peak == 0)
        {
            long bytes = new FileInfo(path).Length;
            if (bytes != SilentFileBytes)
                problems.Add($"silent, but {bytes} bytes. The ranking criteria want {SilentFileBytes}");
            return problems;
        }
        if (lengthMs < MinLengthMs)
            problems.Add($"{lengthMs:F0} ms long, shorter than {MinLengthMs:F0} ms");
        if (FirstPeakMs(audio) is { } peakMs && peakMs > MaxPeakDelayMs)
            problems.Add($"peaks at {peakMs:F1} ms, later than {MaxPeakDelayMs:F0} ms");
        return problems;
    }

    /// <summary>
    /// How much of a sound is stereo: the side (L-R) level against the middle (L+R), 0 for mono or
    /// centred, 1 for one channel only. Over 0.05 (-26 dB) a mono file audibly loses its pan or width.
    /// </summary>
    public static double StereoShare(AudioBuffer audio)
    {
        if (audio.ChannelCount < 2) return 0;
        double mid = 0, side = 0;
        float[] l = audio.Channels[0], r = audio.Channels[1];
        for (int i = 0; i < l.Length; i++)
        {
            double m = l[i] + r[i], d = l[i] - r[i];
            mid += m * m; side += d * d;
        }
        return mid <= 1e-12 ? (side > 1e-12 ? 1 : 0) : Math.Sqrt(side / mid);
    }

    /// <summary>
    /// When the sound's first peak comes: the first sample at half the file's loudest or more (a
    /// kick's click counts, not the body that may be louder later). Null for a silent file.
    /// </summary>
    public static double? FirstPeakMs(AudioBuffer audio)
    {
        float max = 0;
        foreach (var data in audio.Channels) foreach (float x in data) max = Math.Max(max, Math.Abs(x));
        if (max == 0) return null;
        int first = int.MaxValue;
        foreach (var data in audio.Channels)
            for (int i = 0; i < Math.Min(data.Length, first); i++)
                if (Math.Abs(data[i]) >= max * 0.5f) { first = i; break; }
        return 1000.0 * first / audio.SampleRate;
    }

    /// <summary>How many samples the export cuts from a sound's start: all but 1 ms before its first peak when that is later than <see cref="MaxPeakDelayMs"/>, else none.</summary>
    public static int LateCut(AudioBuffer audio) => FirstPeakMs(audio) is { } ms ? LateCut(ms, audio.SampleRate) : 0;

    /// <summary>The same for a sound whose first peak comes at <paramref name="firstPeakMs"/>.</summary>
    public static int LateCut(double firstPeakMs, double rate) => firstPeakMs > MaxPeakDelayMs ? CutBefore(firstPeakMs, rate) : 0;

    private static int CutBefore(double peakMs, double rate) => Math.Max(0, (int)((peakMs - 1) / 1000 * rate));

    /// <summary>The sound with what comes before its first peak cut to 1 ms (a 0.5 ms fade in, no click).</summary>
    public static AudioBuffer TrimToPeak(AudioBuffer audio)
    {
        if (FirstPeakMs(audio) is not { } ms) return audio;
        int cut = CutBefore(ms, audio.SampleRate);
        int fade = Math.Max(1, audio.SampleRate / 2000);
        var channels = audio.Channels.Select(data =>
        {
            var kept = data.Skip(cut).ToArray();
            for (int i = 0; i < Math.Min(fade, kept.Length); i++) kept[i] *= (float)i / fade;
            return kept;
        }).ToArray();
        return new AudioBuffer(audio.SampleRate, channels);
    }
}
