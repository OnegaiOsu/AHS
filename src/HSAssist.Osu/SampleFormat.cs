namespace HSAssist.Osu;

/// <summary>
/// How hitsound files are written: WAV (16-bit) or Ogg Vorbis at a sample rate, in mono or as they
/// are; or MP3 at a bit rate. MP3 starts every file with the encoder's silence (about 25 ms), which
/// breaks the ranking rule that a hitsound's peak comes within 5 ms, and the criteria ask for .wav
/// or .ogg. Vorbis keeps the timing (<see cref="OggQuality"/>: 0 to 1, 0.4 about 128 kbps stereo).
/// </summary>
public sealed record SampleFormat(string Kind = "wav", int SampleRate = 0, bool Mono = false, int Mp3Kbps = 192, double OggQuality = 0.4)
{
    public static SampleFormat Default { get; } = new();

    /// <summary>The file as it is (a lone source copied, mixes at their own rate).</summary>
    public bool Untouched => Kind == "wav" && SampleRate == 0 && !Mono;

    public string Extension => Kind switch { "mp3" => ".mp3", "ogg" => ".ogg", _ => ".wav" };

    /// <summary>Vorbis's nominal bit rate at a quality, per channel pair at 44.1 kHz (libvorbis's table).</summary>
    public static double OggKbps(double quality) =>
        Interpolate(quality, [(0, 64), (0.1, 80), (0.2, 96), (0.3, 112), (0.4, 128), (0.5, 160), (0.6, 192), (0.7, 224), (0.8, 256), (0.9, 320), (1.0, 500)]);

    private static double Interpolate(double x, (double X, double Y)[] table)
    {
        if (x <= table[0].X) return table[0].Y;
        for (int i = 1; i < table.Length; i++)
            if (x <= table[i].X) return table[i - 1].Y + (table[i].Y - table[i - 1].Y) * (x - table[i - 1].X) / (table[i].X - table[i - 1].X);
        return table[^1].Y;
    }

    /// <summary>About how many bytes a sound of this length, rate and channel count takes.</summary>
    public long EstimateBytes(double seconds, int sourceRate, int sourceChannels)
    {
        int channels = Mono ? 1 : Math.Min(2, sourceChannels);
        if (Kind == "mp3") return (long)(Mp3Kbps * 1000 / 8.0 * (seconds + 0.05)) + 400;
        int rate = SampleRate > 0 ? SampleRate : sourceRate;
        if (Kind == "ogg")
        {
            // Measured on hitsounds (short, decaying: fewer bits than the nominal rate): mono kbps at
            // 44.1 kHz by quality; stereo takes about 1.8 times that, a lower rate proportionally
            // fewer; every file carries ~4 KB of headers (its codebooks).
            double kbps = Interpolate(OggQuality, [(0, 31), (0.2, 45), (0.4, 59), (0.6, 78), (0.8, 97), (1.0, 150)])
                          * (channels == 1 ? 1 : 1.8) * Math.Min(1, rate / 44100.0);
            return (long)(kbps * 1000 / 8.0 * seconds) + 4200;
        }
        return 44 + (long)(seconds * rate) * channels * 2;
    }
}
