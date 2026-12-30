namespace HSAssist.Core.Audio;

/// <summary>
/// Planar floating-point audio: <c>Channels[channel][sample]</c>, nominally in [-1, 1].
/// Every channel has the same length.
/// </summary>
public sealed class AudioBuffer
{
    public AudioBuffer(int sampleRate, float[][] channels)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentNullException.ThrowIfNull(channels);
        if (channels.Length == 0)
            throw new ArgumentException("Audio needs at least one channel.", nameof(channels));
        int length = channels[0].Length;
        if (channels.Any(c => c.Length != length))
            throw new ArgumentException("All channels must have the same length.", nameof(channels));

        SampleRate = sampleRate;
        Channels = channels;
    }

    public int SampleRate { get; }
    public float[][] Channels { get; }
    public int ChannelCount => Channels.Length;
    public int Length => Channels[0].Length;
    public double DurationSeconds => (double)Length / SampleRate;

    public static AudioBuffer Silence(int sampleRate, int channelCount, int length)
    {
        var channels = new float[channelCount][];
        for (int c = 0; c < channelCount; c++)
            channels[c] = new float[length];
        return new AudioBuffer(sampleRate, channels);
    }

    /// <summary>Returns stereo audio: mono is duplicated, extra channels are dropped.</summary>
    public AudioBuffer ToStereo()
    {
        return ChannelCount switch
        {
            2 => this,
            1 => new AudioBuffer(SampleRate, [Channels[0], (float[])Channels[0].Clone()]),
            _ => new AudioBuffer(SampleRate, [Channels[0], Channels[1]]),
        };
    }

    /// <summary>Arithmetic-mean downmix to one channel.</summary>
    public float[] ToMono()
    {
        var mono = new float[Length];
        float scale = 1f / ChannelCount;
        foreach (var channel in Channels)
            for (int i = 0; i < mono.Length; i++)
                mono[i] += channel[i] * scale;
        return mono;
    }

    /// <summary>
    /// Copies <paramref name="length"/> samples starting at <paramref name="start"/>.
    /// Positions outside the buffer (negative or past the end) read as silence.
    /// </summary>
    public float[][] CopyRegion(long start, int length)
    {
        var region = new float[ChannelCount][];
        long srcFrom = Math.Max(0, start);
        long srcTo = Math.Min(Length, start + length);
        for (int c = 0; c < ChannelCount; c++)
        {
            region[c] = new float[length];
            if (srcTo > srcFrom)
                Array.Copy(Channels[c], srcFrom, region[c], srcFrom - start, srcTo - srcFrom);
        }
        return region;
    }

    public float Peak()
    {
        float peak = 0;
        foreach (var channel in Channels)
            foreach (var s in channel)
                peak = Math.Max(peak, Math.Abs(s));
        return peak;
    }
}
