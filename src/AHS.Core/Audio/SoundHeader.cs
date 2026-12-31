using System.Buffers.Binary;
using System.Text;

namespace AHS.Core.Audio;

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
/// <param name="At">Where in the file it begins, for an OGG inside a WAV, and an OGG or FLAC behind a tag.</param>
public sealed record SoundHeader(SoundKind Kind, double Seconds, int Rate, int Channels, long At = 0)
{
    /// <summary>How many bits a sample of a plain WAV has (0: it is something else).</summary>
    public int Bits { get; init; }

    /// <summary>The largest an OGG page can be: the last one begins within so many bytes of the end.</summary>
    private const int OggPage = 27 + 255 + 255 * 255;

    /// <summary>Null: no WAV (of a kind AHS knows), OGG Vorbis, MP3 or FLAC, or it cannot be read. A rendered sound of a project may be packed (<see cref="PackedSound"/>).</summary>
    public static SoundHeader? Of(string path)
    {
        try
        {
            using var stream = new FileStream(PackedSound.FileOf(path) ?? path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 512);
            Span<byte> head = stackalloc byte[12];
            if (stream.ReadAtLeast(head, 12, false) < 12) return null;
            if (Is(head, "RIFF") || Is(head, "RF64")) return Is(head[8..], "WAVE") ? Wav(stream) : null;
            if (Is(head, "OggS")) return Ogg(stream, 0);
            return AfterTags(stream, head) is not { } at ? null : Is(head, "fLaC") ? Flac(stream, at) : Is(head, "OggS") ? Ogg(stream, at) : IsOther(stream, at, head) ? null : Mp3(stream, at);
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
        if (WavReader.FormatOf(stream) is not { } wav) return null;
        Span<byte> first = stackalloc byte[4];
        stream.Position = wav.At;
        if (Is(first[..stream.ReadAtLeast(first, 4, false)], "OggS")) return Ogg(stream, wav.At);
        double seconds = wav.Bytes / (double)wav.PerSecond;
        if (wav.Plain) return new(SoundKind.Wav, seconds, wav.Rate, wav.Channels) { Bits = wav.Bits };
        if (!wav.Long && wav.Counted > 0) seconds = wav.Counted / (double)wav.Rate;
        return wav.IsMp3 ? new(SoundKind.Mp3, seconds, wav.Rate, wav.Channels) : wav.Known ? new(SoundKind.OtherWav, seconds, wav.Rate, wav.Channels) : null;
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
        return rate == 0 ? null : new(SoundKind.Flac, samples / (double)rate, rate, channels, at);
    }

    /// <summary>Where the file goes on after its tags (title, cover), which come before an MP3 as a rule: some files have two. Null: there is nothing more.</summary>
    /// <param name="head">Its first 12 bytes, then those found there.</param>
    private static long? AfterTags(FileStream stream, Span<byte> head)
    {
        long at = 0;
        for (int i = 0; i < 4 && Id3Size(head) is > 0 and var size; i++)
        {
            stream.Position = at += size;
            if (stream.ReadAtLeast(head, 12, false) < 12) return null;
        }
        return at;
    }

    /// <summary>It begins as a sound that is no MP3 (AAC has two pieces in a row, as an MP3 has). In such a file any bytes can look like the start of an MP3's piece.</summary>
    private static bool IsOther(FileStream stream, long at, ReadOnlySpan<byte> head)
    {
        if (Is(head, "OggS") || Is(head, "fLaC") || Is(head, "RIFF") || Is(head, "RF64") || Is(head[4..], "ftyp")) return true;
        static bool Aac(ReadOnlySpan<byte> b) => b[0] == 0xFF && (b[1] & 0xF6) == 0xF0;
        int bytes = (head[3] & 3) << 11 | head[4] << 3 | head[5] >> 5;
        if (!Aac(head) || bytes < 7) return false;
        Span<byte> second = stackalloc byte[2];
        stream.Position = at + bytes;
        return stream.ReadAtLeast(second, 2, false) == 2 && Aac(second);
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
        if (First(read, stream.Length - at) is not ({ } first, var i)) return null;
        long rest = stream.Length - at - i;
        return new(SoundKind.Mp3, Length(read[i..], first) ?? rest / (double)first.PerSecond, first.Rate, first.Channels);
    }

    /// <summary>The first piece of an MP3, and where it is in what was read of it.</summary>
    /// <param name="length">How much there is from where the reading began.</param>
    private static (Frame? Piece, int At) First(ReadOnlySpan<byte> read, long length)
    {
        for (int i = 0; i < read.Length - 4; i++)
        {
            // Two in a row, or it is something that only looks like one.
            if (Frame.At(read[i..]) is not { } first) continue;
            int second = i + first.Bytes;
            if (second + 4 <= read.Length ? Frame.At(read[second..])?.Rate != first.Rate : second < length) continue;
            return (first, i);
        }
        return (null, 0);
    }

    /// <summary>Where osu! starts an MP3.</summary>
    /// <param name="At">Where in the file its first piece with sound begins.</param>
    /// <param name="Skip">How many samples (per channel) osu! leaves out from there on, and at the end.</param>
    /// <param name="Lost">
    /// The most samples its first pieces hold that can't be decoded: a piece may need bytes of those before it, which are gone where a file was
    /// cut out of a longer one. The decoder leaves such pieces out, osu! plays silence for them.
    /// </param>
    /// <param name="Samples">How many there are in all, where some may be lost (at most: that is not known).</param>
    internal readonly record struct Mp3Start(long At, int Skip, int SkipAtEnd, int Lost = 0, long Samples = 0);

    /// <summary>
    /// Where osu! starts an MP3 (null: it is none). It goes by the note of the encoder, if that has a name and says how much
    /// was put around the sound. Without one it leaves nothing out, not even what every decoder adds.
    /// </summary>
    internal static Mp3Start? StartOf(string path)
    {
        if (Start(path) is not { } start) return null;
        var bytes = File.ReadAllBytes(path).AsSpan((int)start.At);
        int lost = 0, kept = 0;
        for (int i = 0; Frame.At(bytes[i..]) is { } piece && i + piece.Bytes <= bytes.Length; i += piece.Bytes)
        {
            int side = i + ((bytes[i + 1] & 1) == 0 ? 6 : 4);
            int needs = piece.Samples == 1152 ? bytes[side] << 1 | bytes[side + 1] >> 7 : bytes[side];
            if (needs <= kept) break;
            lost += piece.Samples;
            kept += i + piece.Bytes - side - piece.Side;
        }
        if (lost == 0) return start;
        long all = 0;
        int at = 0;
        for (; at < bytes.Length && Frame.At(bytes[at..]) is { } piece; at += piece.Bytes) all += piece.Samples;
        // Damaged further on: they can't be counted.
        return start with { Lost = lost, Samples = bytes.Length - at < 65536 ? all : long.MaxValue };
    }

    private static Mp3Start? Start(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> head = stackalloc byte[12];
        if (stream.ReadAtLeast(head, 12, false) < 12 || AfterTags(stream, head) is not { } at || IsOther(stream, at, head)) return null;
        var bytes = new byte[65536];
        stream.Position = at;
        var read = bytes.AsSpan(0, stream.ReadAtLeast(bytes, bytes.Length, false));
        if (First(read, stream.Length - at) is not ({ } first, var i)) return null;
        var piece = read[i..];
        long next = at + i + first.Bytes;
        // This note counts the piece it is in as well.
        if (piece.Length >= 44 && Is(piece[36..], "VBRI")) return new(next, Math.Max(0, BinaryPrimitives.ReadUInt16BigEndian(piece[42..]) - first.Samples), 0);
        if (piece.Length < 12 + first.Side) return new(at + i, 0, 0);
        var note = piece[(4 + first.Side)..];
        if (!Is(note, "Xing") && !Is(note, "Info")) return new(at + i, 0, 0);
        int name = NameAt(note);
        if (note.Length < name + 24 || note[name] == 0) return new(next, 0, 0);
        var (before, after) = Around(note[(name + 21)..]);
        return before == 0 && after == 0 ? new(next, 0, 0) : new(next, before + Mp3GaplessInfo.DecoderDelay, Math.Max(0, after - Mp3GaplessInfo.DecoderDelay));
    }

    /// <summary>
    /// Where the encoder's name is in its note. Before it come the count, the size, a table for seeking and the quality, each if the note says so.
    /// </summary>
    private static int NameAt(ReadOnlySpan<byte> note) =>
        8 + ((note[7] & 1) != 0 ? 4 : 0) + ((note[7] & 2) != 0 ? 4 : 0) + ((note[7] & 4) != 0 ? 100 : 0) + ((note[7] & 8) != 0 ? 4 : 0);

    /// <summary>How many samples an encoder put before and after the sound.</summary>
    private static (int Before, int After) Around(ReadOnlySpan<byte> at) => (at[0] << 4 | at[1] >> 4, (at[1] & 15) << 8 | at[2]);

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
        int around = NameAt(note) + 21;
        long samples = Number(note[8..]) * (long)first.Samples;
        if (note.Length >= around + 3 && Around(note[around..]) is var (before, after)) samples -= before + after;
        return samples > 0 ? samples / (double)first.Rate : null;
    }
}
