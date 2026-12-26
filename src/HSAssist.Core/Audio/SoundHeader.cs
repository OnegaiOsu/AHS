using System.Buffers.Binary;
using System.Text;

namespace HSAssist.Core.Audio;

/// <summary>What a sound file holds, whatever it is called.</summary>
public enum SoundKind
{
    /// <summary>A WAV with plain samples, whole numbers or float: every program plays it.</summary>
    Wav,
    /// <summary>A WAV with something else in it: compressed samples, or plain ones described in the longer form.</summary>
    OtherWav,
    Ogg, Mp3, Flac,
}

/// <summary>What a sound file says about itself: read from its first and last bytes, with nothing decoded, whatever its size.</summary>
/// <param name="Kind">What is in it. An OGG or MP3 inside a WAV counts as what it is.</param>
/// <param name="Seconds">Its length (0: it does not say).</param>
/// <param name="At">Where in the file it begins, for an OGG inside a WAV.</param>
public sealed record SoundHeader(SoundKind Kind, double Seconds, int Rate, int Channels, long At = 0)
{
    /// <summary>The largest an OGG page can be: the last one begins within so many bytes of the end.</summary>
    private const int OggPage = 27 + 255 + 255 * 255;

    /// <summary>Null: no WAV, OGG Vorbis, MP3 or FLAC, or it cannot be read. A rendered sound of a project may be packed (<see cref="PackedSound"/>).</summary>
    public static SoundHeader? Of(string path)
    {
        try
        {
            using var stream = new FileStream(PackedSound.FileOf(path) ?? path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 512);
            Span<byte> head = stackalloc byte[12];
            if (stream.ReadAtLeast(head, 12, false) < 12) return null;
            if (Is(head, "RIFF") || Is(head, "RF64")) return Is(head[8..], "WAVE") ? Wav(stream) : null;
            if (Is(head, "OggS")) return Ogg(stream, 0);
            // A tag (title, cover) may come first, before an MP3 as a rule. Some files have two.
            long at = 0;
            for (int i = 0; i < 4 && Id3Size(head) is > 0 and var size; i++)
            {
                stream.Position = at += size;
                if (stream.ReadAtLeast(head, 12, false) < 12) return null;
            }
            return Is(head, "fLaC") ? Flac(stream, at) : Mp3(stream, at);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { return null; }
    }

    /// <summary>"0.24 s", "3.1 s", "12 s", "2:05" ("" for 0: not known).</summary>
    public static string Text(double seconds) =>
        seconds <= 0 ? "" : seconds < 1 ? FormattableString.Invariant($"{seconds:0.00} s") : seconds < 9.95 ? FormattableString.Invariant($"{seconds:0.0} s")
        : seconds < 59.5 ? FormattableString.Invariant($"{seconds:0} s") : FormattableString.Invariant($"{(int)Math.Round(seconds) / 60}:{(int)Math.Round(seconds) % 60:00}");

    private static bool Is(ReadOnlySpan<byte> at, string tag) => at.Length >= tag.Length && Encoding.ASCII.GetString(at[..tag.Length]) == tag;

    private static SoundHeader? Wav(FileStream stream)
    {
        const int Pcm = 1, Float = 3, Mp3InWav = 0x55;
        int tag = 0, channels = 0, rate = 0;
        long perSecond = 0, samples = 0;
        Span<byte> chunk = stackalloc byte[8], format = stackalloc byte[16];
        for (int i = 0; i < 64; i++)
        {
            if (stream.ReadAtLeast(chunk, 8, false) < 8) return null;
            long size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]), next = stream.Position + size + (size & 1);
            if (Is(chunk, "fmt "))
            {
                if (size < 16 || stream.ReadAtLeast(format, 16, false) < 16) return null;
                (tag, channels) = (BinaryPrimitives.ReadUInt16LittleEndian(format), BinaryPrimitives.ReadUInt16LittleEndian(format[2..]));
                (rate, perSecond) = (BinaryPrimitives.ReadInt32LittleEndian(format[4..]), BinaryPrimitives.ReadUInt32LittleEndian(format[8..]));
            }
            else if (Is(chunk, "fact"))
            {
                if (stream.ReadAtLeast(format[..4], 4, false) < 4) return null;
                samples = BinaryPrimitives.ReadUInt32LittleEndian(format);
            }
            else if (Is(chunk, "data"))
            {
                if (perSecond == 0 || channels == 0 || rate <= 0) return null;
                long at = stream.Position;
                int first = stream.ReadAtLeast(format[..4], 4, false);
                if (Is(format[..first], "OggS")) return Ogg(stream, at);
                // A size the file does not have (still being written, or over 4 GB): what is there counts.
                double seconds = Math.Min(size, stream.Length - at) / (double)perSecond;
                if (tag is Pcm or Float) return new(SoundKind.Wav, seconds, rate, channels);
                if (tag != 0xFFFE && samples > 0) seconds = samples / (double)rate;
                return new(tag == Mp3InWav ? SoundKind.Mp3 : SoundKind.OtherWav, seconds, rate, channels);
            }
            if (next >= stream.Length) return null;
            stream.Position = next;
        }
        return null;
    }

    private static SoundHeader? Ogg(FileStream stream, long at)
    {
        // Its first page holds the header of the sound in it, the last one how many samples there are.
        var bytes = new byte[OggPage];
        stream.Position = at;
        int read = stream.ReadAtLeast(bytes.AsSpan(0, 512), 27, false);
        if (read < 27) return null;
        var vorbis = bytes.AsSpan(0, read)[Math.Min(read, 27 + bytes[26])..];
        if (vorbis.Length < 16 || vorbis[0] != 1 || !Is(vorbis[1..], "vorbis")) return null;
        int channels = vorbis[11], rate = BinaryPrimitives.ReadInt32LittleEndian(vorbis[12..]);
        if (channels == 0 || rate <= 0) return null;
        stream.Position = Math.Max(at, stream.Length - OggPage);
        read = stream.ReadAtLeast(bytes, bytes.Length, false);
        for (int i = read - 14; i >= 0; i--)
            if (bytes[i] == 'O' && Is(bytes.AsSpan(i), "OggS") && bytes[i + 4] == 0 && BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(i + 6)) is >= 0 and var samples)
                return new(SoundKind.Ogg, samples / (double)rate, rate, channels, at);
        return null;
    }

    private static SoundHeader? Flac(FileStream stream, long at)
    {
        Span<byte> info = stackalloc byte[18];
        stream.Position = at + 8;       // "fLaC", and four bytes that say which block this is: the first is always this one
        if (stream.ReadAtLeast(info, 18, false) < 18) return null;
        int rate = info[10] << 12 | info[11] << 4 | info[12] >> 4, channels = (info[12] >> 1 & 7) + 1;
        long samples = (long)(info[13] & 15) << 32 | BinaryPrimitives.ReadUInt32BigEndian(info[14..]);
        return rate == 0 ? null : new(SoundKind.Flac, samples / (double)rate, rate, channels);
    }

    /// <summary>How long a tag at the start of a file is (0: there is none).</summary>
    private static int Id3Size(ReadOnlySpan<byte> b) =>
        !Is(b, "ID3") ? 0 : 10 + ((b[6] & 127) << 21 | (b[7] & 127) << 14 | (b[8] & 127) << 7 | b[9] & 127) + ((b[5] & 0x10) != 0 ? 10 : 0);

    // ---- MP3 --------------------------------------------------------------------------------

    private static readonly int[] Rates = [44100, 48000, 32000];
    private static readonly int[] Kbps = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320], LowKbps = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];

    /// <summary>What the four bytes before each piece of an MP3 say.</summary>
    /// <param name="Samples">How many samples (per channel) it holds, and how many <paramref name="Bytes"/> it has.</param>
    /// <param name="Side">Bytes between them and the note encoders leave in the first piece.</param>
    private readonly record struct Frame(int Rate, int Channels, int Samples, int Bytes, int PerSecond, int Side)
    {
        public static Frame? At(ReadOnlySpan<byte> b)
        {
            if (b.Length < 4 || b[0] != 0xFF || (b[1] & 0xE0) != 0xE0) return null;
            int version = b[1] >> 3 & 3, layer = b[1] >> 1 & 3, kbps = b[2] >> 4, rate = b[2] >> 2 & 3;
            if (version == 1 || layer != 1 || kbps is 0 or 15 || rate == 3) return null;
            bool full = version == 3, mono = b[3] >> 6 == 3;            // MPEG-1, or the lower rates of 2 and 2.5
            int hz = Rates[rate] >> (full ? 0 : version == 2 ? 1 : 2), perSecond = (full ? Kbps : LowKbps)[kbps] * 125, samples = full ? 1152 : 576;
            return new(hz, mono ? 1 : 2, samples, samples * perSecond / hz + (b[2] >> 1 & 1), perSecond, full ? mono ? 17 : 32 : mono ? 9 : 17);
        }
    }

    private static SoundHeader? Mp3(FileStream stream, long at)
    {
        var bytes = new byte[65536];
        stream.Position = at;
        var read = bytes.AsSpan(0, stream.ReadAtLeast(bytes, bytes.Length, false));
        for (int i = 0; i < read.Length - 4; i++)
        {
            // Two in a row, or it is something that only looks like one.
            if (Frame.At(read[i..]) is not { } first) continue;
            int second = i + first.Bytes;
            if (second + 4 <= read.Length ? Frame.At(read[second..])?.Rate != first.Rate : at + second < stream.Length) continue;
            long rest = stream.Length - at - i;
            return new(SoundKind.Mp3, Length(read[i..], first) ?? rest / (double)first.PerSecond, first.Rate, first.Channels);
        }
        return null;
    }

    /// <summary>The length by the note an encoder left in the first piece, which holds no sound then (null: there is none, and every piece is as large as the first).</summary>
    private static double? Length(ReadOnlySpan<byte> frame, Frame first)
    {
        static int Number(ReadOnlySpan<byte> at) => at.Length < 4 ? 0 : BinaryPrimitives.ReadInt32BigEndian(at);
        if (frame.Length < 200) return null;
        if (Is(frame[36..], "VBRI")) return Number(frame[50..]) * (double)first.Samples / first.Rate;
        var note = frame[(4 + first.Side)..];
        if (!Is(note, "Xing") && !Is(note, "Info")) return null;
        int flags = Number(note[4..]);
        if ((flags & 1) == 0) return null;
        // After the count: the size, a table for seeking and the quality, each if it says so, then the encoder's name and what it put around the sound.
        int around = 12 + ((flags & 2) != 0 ? 4 : 0) + ((flags & 4) != 0 ? 100 : 0) + ((flags & 8) != 0 ? 4 : 0) + 21;
        long samples = Number(note[8..]) * (long)first.Samples;
        if (note.Length >= around + 3) samples -= (note[around] << 4 | note[around + 1] >> 4) + ((note[around + 1] & 15) << 8 | note[around + 2]);
        return samples > 0 ? samples / (double)first.Rate : null;
    }
}
