using System.Buffers;
using System.Globalization;
using AHS.Core.IO;
using static AHS.Core.Audio.LibSndFile;

namespace AHS.Core.Audio;

/// <summary>
/// The sounds AHS renders for a project, kept small: 24-bit FLAC, about a third of a float WAV. Everything calls such a sound
/// x.wav, and x.wav.flac is what lies there; x.wav itself is there from earlier versions, and for what FLAC can't hold.
/// <see cref="AudioFile.Read"/> and <see cref="SoundHeader.Of"/> take the one that is there.
/// FLAC ends at full scale: a louder sound is packed turned down by 2, 4 and so on, and says by how much inside.
/// </summary>
public static class PackedSound
{
    private const string Ending = ".flac";
    /// <summary>In front of what the samples are multiplied by. A FLAC without it is none of these.</summary>
    private const string Mark = "AHS sound, play times ";
    private const int Block = 4096;                 // frames: as many as a piece of the FLAC has
    internal const float Full = 1 << 23;            // full scale in 24 bits

    /// <summary>Whether the sound called <paramref name="path"/> is there, packed or not.</summary>
    // The WAV first: where one gets packed it goes last, so one of the two is always found.
    public static bool Exists(string path) => File.Exists(path) || File.Exists(path + Ending);

    /// <summary>The file the sound called <paramref name="path"/> is in (null: it is not there).</summary>
    public static string? FileOf(string path) => File.Exists(path) ? path : File.Exists(path + Ending) ? path + Ending : null;

    /// <summary>What the sound in a file is called.</summary>
    public static string NameOf(string file) => file.EndsWith(".wav" + Ending, StringComparison.OrdinalIgnoreCase) ? file[..^Ending.Length] : file;

    /// <summary>Deletes the sound, packed or not.</summary>
    public static void Delete(string path)
    {
        File.Delete(path);
        File.Delete(path + Ending);
    }

    /// <summary>Packs a sound to be called <paramref name="path"/>. False: FLAC can't hold it, and nothing is written.</summary>
    public static bool Write(string path, AudioBuffer audio)
    {
        if (GainFor(audio) is not { } gain) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        AtomicFile.Write(path + Ending, temp => Encode(temp, audio, gain, Path.GetFileName(path)));
        return true;
    }

    /// <summary>
    /// Packs a sound that lies there as a WAV. The WAV goes only once the packed one was read back and is the same to half a step
    /// of 24 bits. False: it stays (FLAC can't hold it, or it is no sound).
    /// </summary>
    public static bool Pack(string path)
    {
        AudioBuffer audio;
        try { audio = AudioFile.Read(path); }
        catch (InvalidDataException) { return false; }
        if (GainFor(audio) is not { } gain || !Write(path, audio)) return false;
        bool same = false;
        try { same = SameAsPacked(path, audio, gain / Full / 2); }
        catch (InvalidDataException) { /* it did not reach the disk whole */ }
        File.Delete(same ? path : path + Ending);
        return same;
    }

    /// <summary>What the packed samples are multiplied by to be the sound: 1, or the power of two that takes it below full scale (null: FLAC can't hold it).</summary>
    private static float? GainFor(AudioBuffer audio)
    {
        if (audio.Length == 0 || audio.ChannelCount is < 1 or > 8) return null;
        // Other rates are allowed, but not every player takes them.
        if (audio.SampleRate is < 1000 or > 192000 || audio.SampleRate > 65535 && audio.SampleRate % 10 != 0) return null;
        float peak = 0;
        foreach (float[] channel in audio.Channels)
            foreach (float x in channel)
            {
                if (!float.IsFinite(x)) return null;
                peak = Math.Max(peak, Math.Abs(x));
            }
        float gain = 1;
        while (peak / gain * Full > Full - 1) gain *= 2;
        return gain;
    }

    private static void Encode(string path, AudioBuffer audio, float gain, string name)
    {
        var info = new Info { SampleRate = audio.SampleRate, Channels = audio.ChannelCount, Format = Flac24 };
        IntPtr file = Open(path, Writing, ref info);
        if (file == IntPtr.Zero) throw new IOException($"Could not write {name}: {Error(IntPtr.Zero)}");
        try { Fill(file, audio, Full / gain, name, Mark + gain.ToString("R", CultureInfo.InvariantCulture)); }
        finally { sf_close(file); }
    }

    /// <summary>Writes a sound into an opened 24-bit FLAC.</summary>
    /// <param name="scale">What the samples are multiplied by to be steps of 24 bits.</param>
    /// <param name="comment">A text that goes into the file (null: none).</param>
    internal static void Fill(IntPtr file, AudioBuffer audio, float scale, string name, string? comment = null)
    {
        int channels = audio.ChannelCount;
        int[] samples = ArrayPool<int>.Shared.Rent(Block * channels);
        try
        {
            // The second fastest of nine: the fastest saves a twentieth of the time and makes files a tenth larger, the fifth makes them a sixth smaller in 1.4 times the time.
            double level = 0.125;
            sf_command(file, SetCompression, ref level, sizeof(double));
            if (comment is not null) sf_set_string(file, Comment, comment);
            for (int at = 0; at < audio.Length; at += Block)
            {
                int n = Math.Min(Block, audio.Length - at);
                for (int c = 0; c < channels; c++)
                {
                    float[] from = audio.Channels[c];
                    for (int i = 0, to = c; i < n; i++, to += channels) samples[to] = (int)Math.Clamp(MathF.Round(from[at + i] * scale), -Full, Full - 1) << 8;
                }
                if (sf_writef_int(file, samples, n) != n) throw new IOException($"Could not write {name}: {Error(file)}");
            }
        }
        finally { ArrayPool<int>.Shared.Return(samples); }
    }

    /// <summary>The packed sound called <paramref name="path"/>.</summary>
    /// <exception cref="InvalidDataException">The file is damaged, or none of these.</exception>
    internal static AudioBuffer Read(string path)
    {
        AudioBuffer? sound = null;
        Decode(path, (info, block, at, n) =>
        {
            sound ??= AudioBuffer.Silence(info.SampleRate, info.Channels, (int)info.Frames);
            for (int c = 0; c < info.Channels; c++) block.AsSpan(c * Block, n).CopyTo(sound.Channels[c].AsSpan(at));
            return true;
        });
        return sound!;
    }

    /// <summary>Whether the sound called <paramref name="path"/> is this one, no sample further off than <paramref name="tolerance"/>. It is read only as far as it is.</summary>
    /// <exception cref="InvalidDataException">The file is damaged.</exception>
    public static bool Same(string path, AudioBuffer audio, float tolerance) =>
        File.Exists(path) ? Same(AudioFile.Read(path), audio, tolerance) : SameAsPacked(path, audio, tolerance);

    private static bool SameAsPacked(string path, AudioBuffer audio, float tolerance) => Decode(path, (info, block, at, n) =>
    {
        if (info.SampleRate != audio.SampleRate || info.Channels != audio.ChannelCount || info.Frames != audio.Length) return false;
        for (int c = 0; c < info.Channels; c++)
            if (!Near(block.AsSpan(c * Block, n), audio.Channels[c].AsSpan(at, n), tolerance)) return false;
        return true;
    });

    /// <summary>Whether two sounds are the same, no sample further off than <paramref name="tolerance"/>.</summary>
    public static bool Same(AudioBuffer a, AudioBuffer b, float tolerance) =>
        a.SampleRate == b.SampleRate && a.ChannelCount == b.ChannelCount && a.Length == b.Length
        && a.Channels.Zip(b.Channels).All(c => Near(c.First, c.Second, tolerance));

    private static bool Near(ReadOnlySpan<float> a, ReadOnlySpan<float> b, float tolerance)
    {
        for (int i = 0; i < a.Length; i++) if (!(Math.Abs(a[i] - b[i]) <= tolerance)) return false;
        return true;
    }

    /// <summary>Goes through a packed sound block by block (each channel's samples in a row, <see cref="Block"/> apart) as long as <paramref name="take"/> goes on. Returns whether it came to the end.</summary>
    private static bool Decode(string path, Func<Info, float[], int, int, bool> take)
    {
        var info = new Info();
        IntPtr file = Open(path + Ending, Reading, ref info);
        if (file == IntPtr.Zero) throw new InvalidDataException(Error(IntPtr.Zero));
        int channels = info.Channels;
        int[] samples = ArrayPool<int>.Shared.Rent(Block * channels);
        float[] block = ArrayPool<float>.Shared.Rent(Block * channels);
        try
        {
            if (Text(file, Comment) is not { } text || !text.StartsWith(Mark, StringComparison.Ordinal)
                || !float.TryParse(text.AsSpan(Mark.Length), NumberStyles.Float, CultureInfo.InvariantCulture, out float gain) || !(gain >= 1 && float.IsFinite(gain)))
                throw new InvalidDataException("No sound packed by AHS.");
            // Even silence takes a byte for so many: a length far beyond that is damage, and no reason to ask for the memory.
            if (info.Frames <= 0 || info.Frames > new FileInfo(path + Ending).Length * 1024) throw new InvalidDataException("Its length is damaged.");
            float scale = gain / (Full * 256);
            for (int at = 0; at < info.Frames;)
            {
                int n = (int)sf_readf_int(file, samples, Math.Min(Block, info.Frames - at));
                // Every piece of a FLAC has a checksum: one that is wrong is an error, and one that is not there leaves the sound short.
                if (n <= 0 || sf_error(file) != 0) throw new InvalidDataException($"Damaged after {at} of {info.Frames} samples. {Error(file)}");
                for (int c = 0; c < channels; c++)
                    for (int i = 0, from = c, to = c * Block; i < n; i++, from += channels) block[to + i] = samples[from] * scale;
                if (!take(info, block, at, n)) return false;
                at += n;
            }
            return true;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(block);
            ArrayPool<int>.Shared.Return(samples);
            sf_close(file);
        }
    }
}
