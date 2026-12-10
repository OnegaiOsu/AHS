using HSAssist.Core.Audio;

namespace HSAssist.Osu;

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
            return [$"cannot be decoded ({ex.Message})"];
        }

        var problems = new List<string>();
        double lengthMs = 1000.0 * audio.Length / audio.SampleRate;
        int peakAt = 0;
        float peak = 0;
        for (int c = 0; c < audio.ChannelCount; c++)
        {
            var data = audio.Channels[c];
            for (int i = 0; i < data.Length; i++)
                if (Math.Abs(data[i]) > peak) { peak = Math.Abs(data[i]); peakAt = i; }
        }

        if (peak == 0)
        {
            long bytes = new FileInfo(path).Length;
            if (bytes != SilentFileBytes)
                problems.Add($"silent but {bytes} bytes; the criteria's silent file is {SilentFileBytes} bytes");
            return problems;
        }
        if (lengthMs < MinLengthMs)
            problems.Add($"{lengthMs:F0} ms long, shorter than {MinLengthMs:F0} ms");
        double peakMs = 1000.0 * peakAt / audio.SampleRate;
        if (peakMs > MaxPeakDelayMs)
            problems.Add($"peak at {peakMs:F1} ms, later than {MaxPeakDelayMs:F0} ms after the start");
        return problems;
    }
}
