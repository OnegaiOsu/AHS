namespace HSAssist.Osu;

/// <summary>
/// How hitsound files are written: WAV (16-bit) or Ogg Vorbis at a sample rate, in mono or as they are. Vorbis keeps the
/// timing (<see cref="OggQuality"/>: 0 to 1, 0.4 about 128 kbps stereo). MP3 would not: every file starts with the encoder's
/// silence, about 25 ms, and the ranking criteria want a hitsound's peak within 5 ms and .wav or .ogg.
/// </summary>
public sealed record SampleFormat(string Kind = "wav", int SampleRate = 0, bool Mono = false, double OggQuality = 0.4)
{
    public static SampleFormat Default { get; } = new();

    /// <summary>The same with MP3, which projects from before 0.2.1 may ask for, as Ogg Vorbis: about as small.</summary>
    public SampleFormat WithoutMp3() => Kind == "mp3" ? this with { Kind = "ogg" } : this;

    /// <summary>The file as it is (a lone source copied, mixes at their own rate).</summary>
    public bool Untouched => Kind == "wav" && SampleRate == 0 && !Mono;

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
        int rate = SampleRate > 0 ? SampleRate : sourceRate;
        if (Kind == "ogg")
        {
            // Measured on 900 hitsounds of four mapsets (short, dying away: fewer bits than the nominal rate), in kbps at
            // 44.1 kHz by quality. A lower rate takes proportionally fewer; every file carries ~4 KB of headers (its codebooks).
            double kbps = Math.Min(1, rate / 44100.0) * (channels == 1
                ? Interpolate(OggQuality, [(0, 30), (0.2, 47), (0.4, 60), (0.6, 76), (0.8, 94), (1.0, 166)])
                : Interpolate(OggQuality, [(0, 41), (0.2, 73), (0.4, 106), (0.6, 153), (0.8, 195), (1.0, 357)]));
            return (long)(kbps * 1000 / 8.0 * seconds) + 4200;
        }
        return 44 + (long)(seconds * rate) * channels * 2;
    }

    /// <summary>About how many of them are left in a .osz: a Vorbis file loses half its headers there, a WAV of a sound that dies away 40 % (in mono 45 %).</summary>
    public long EstimatePacked(double seconds, int sourceRate, int sourceChannels) =>
        EstimateBytes(seconds, sourceRate, sourceChannels) is var bytes && Kind == "ogg" ? bytes - 1900 : (long)(bytes * (Mono || sourceChannels == 1 ? 0.55 : 0.6));
}
