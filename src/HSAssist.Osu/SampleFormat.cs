namespace HSAssist.Osu;

/// <summary>
/// How hitsound files are written: WAV (16-bit) at a sample rate, in mono or as they are; or MP3 at
/// a bit rate. MP3 starts every file with the encoder's silence (about 25 ms), which breaks the
/// ranking rule that a hitsound's peak comes within 5 ms, and the criteria ask for .wav or .ogg.
/// </summary>
public sealed record SampleFormat(string Kind = "wav", int SampleRate = 0, bool Mono = false, int Mp3Kbps = 192)
{
    public static SampleFormat Default { get; } = new();

    /// <summary>The file as it is (a lone source copied, mixes at their own rate).</summary>
    public bool Untouched => Kind == "wav" && SampleRate == 0 && !Mono;

    public string Extension => Kind == "mp3" ? ".mp3" : ".wav";

    /// <summary>About how many bytes a sound of this length, rate and channel count takes.</summary>
    public long EstimateBytes(double seconds, int sourceRate, int sourceChannels)
    {
        int channels = Mono ? 1 : Math.Min(2, sourceChannels);
        if (Kind == "mp3") return (long)(Mp3Kbps * 1000 / 8.0 * (seconds + 0.05)) + 400;
        int rate = SampleRate > 0 ? SampleRate : sourceRate;
        return 44 + (long)(seconds * rate) * channels * 2;
    }
}
