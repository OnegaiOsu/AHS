using System.Buffers.Binary;
using NAudio.Codecs;

namespace HSAssist.Core.Audio;

/// <summary>
/// Reads the WAVs that are not plain samples in the short form (<see cref="SoundKind.OtherWav"/>): the long form, and the
/// compressed kinds sample packs come with (A-law, mu-law, and the ADPCM of Microsoft and of IMA). A sound is
/// as long as the samples in the file, also when its header gives another length.
/// </summary>
internal static class WavReader
{
    private const int Pcm = 1, MsAdpcm = 2, Float = 3, ALaw = 6, MuLaw = 7, ImaAdpcm = 0x11, Gsm = 0x31, Mp3 = 0x55, LongForm = 0xFFFE;
    /// <summary>More in one file is a mistake: over an hour in stereo at 96 kHz.</summary>
    public const long MostSamples = 3600L * 96000 * 2;
    public const int MostChannels = 1024;

    /// <summary>What a WAV says about its samples.</summary>
    /// <param name="Tag">What they are; in the long form, what that says.</param>
    /// <param name="Frame">Bytes of a compressed block.</param>
    /// <param name="Block">Samples per channel in a block (0: it does not say).</param>
    /// <param name="Counted">Samples per channel in the file, for a compressed one (0: it does not say).</param>
    /// <param name="At">Where they begin, and how many <paramref name="Bytes"/> are there.</param>
    internal readonly record struct Format(int Tag, bool Long, int Channels, int Rate, long PerSecond, int Frame, int Bits, int Block, long Counted, long At, long Bytes)
    {
        public bool Plain => !Long && Tag is Pcm or Float;
        public bool IsMp3 => !Long && Tag == Mp3;
        /// <summary>One of those this class reads, or that of old mobile phones, which Windows does.</summary>
        public bool Known => Tag is Pcm or MsAdpcm or Float or ALaw or MuLaw or ImaAdpcm or Gsm;
    }

    /// <summary>A WAV whose samples are of a kind AHS has no reader for. The message is for the user.</summary>
    internal sealed class UnknownKindException(int tag) : Exception($"The sound in it is compressed in a way AHS does not know (WAV type {tag}). Save it as a normal WAV first.");

    /// <summary>The stream is just behind "WAVE", and at the first sample after. Null: no WAV with samples in it.</summary>
    internal static Format? FormatOf(FileStream stream)
    {
        Span<byte> chunk = stackalloc byte[8], format = stackalloc byte[40];
        int known = 0;
        long counted = 0;
        for (int i = 0; i < 64; i++)
        {
            if (stream.ReadAtLeast(chunk, 8, false) < 8) return null;
            long size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]), at = stream.Position, next = at + size + (size & 1);
            if (chunk.StartsWith("fmt "u8))
            {
                if (size < 16) return null;
                format.Clear();
                known = stream.ReadAtLeast(format[..(int)Math.Min(size, 40)], 16, false);
                if (known < 16) return null;
            }
            else if (chunk.StartsWith("fact"u8))
            {
                if (stream.ReadAtLeast(chunk[..4], 4, false) < 4) return null;
                counted = BinaryPrimitives.ReadUInt32LittleEndian(chunk);
            }
            else if (chunk.StartsWith("data"u8))
            {
                if (known == 0) return null;
                int Two(ReadOnlySpan<byte> from) => BinaryPrimitives.ReadUInt16LittleEndian(from);
                int tag = Two(format), channels = Two(format[2..]), rate = BinaryPrimitives.ReadInt32LittleEndian(format[4..]);
                long perSecond = BinaryPrimitives.ReadUInt32LittleEndian(format[8..]);
                bool longForm = tag == LongForm;
                if (longForm) tag = known == 40 && IsKind(format[28..]) ? Two(format[24..]) : LongForm;
                if (perSecond == 0 || channels == 0 || rate <= 0) return null;
                // A size the file does not have (still being written, or over 4 GB): what is there counts.
                return new(tag, longForm, channels, rate, perSecond, Two(format[12..]), Two(format[14..]), longForm ? 0 : Two(format[18..]), counted, at, Math.Min(size, stream.Length - at));
            }
            if (next >= stream.Length) return null;
            stream.Position = next;
        }
        return null;
    }

    /// <summary>The long form names what the samples are with 16 bytes: the short form's number, and these (the second for sound that surrounds).</summary>
    private static bool IsKind(ReadOnlySpan<byte> rest) =>
        rest.StartsWith((ReadOnlySpan<byte>)[0, 0, 0x10, 0, 0x80, 0, 0, 0xAA, 0, 0x38, 0x9B, 0x71]) || rest.StartsWith((ReadOnlySpan<byte>)[0x21, 0x07, 0xD3, 0x11, 0x86, 0x44, 0xC8, 0xC1, 0xCA, 0, 0, 0]);

    /// <summary>Throws if a file is a WAV of a kind that is not known.</summary>
    public static void Check(string path)
    {
        using var stream = File.OpenRead(path);
        if (Open(stream) is { Known: false, IsMp3: false } format) throw new UnknownKindException(format.Tag);
    }

    private static Format? Open(FileStream stream)
    {
        Span<byte> head = stackalloc byte[12];
        return stream.ReadAtLeast(head, 12, false) == 12 && (head.StartsWith("RIFF"u8) || head.StartsWith("RF64"u8)) && head[8..].SequenceEqual("WAVE"u8) ? FormatOf(stream) : null;
    }

    /// <summary>Null: it is one for Windows to read (GSM).</summary>
    public static AudioBuffer? Read(string path)
    {
        using var stream = File.OpenRead(path);
        if (Open(stream) is not { } format) throw new InvalidDataException("No WAV.");
        if (!format.Known) throw new UnknownKindException(format.Tag);
        if (format.Tag == Gsm) return null;
        if (format.Channels > MostChannels) throw new InvalidDataException($"{format.Channels} channels.");
        return format.Tag is MsAdpcm or ImaAdpcm ? Blocks(stream, format) : Samples(stream, format);
    }

    /// <summary>The sound with nothing in it yet: as long as its bytes make it.</summary>
    private static AudioBuffer Silence(Format format, long frames) =>
        frames * format.Channels <= MostSamples ? AudioBuffer.Silence(format.Rate, format.Channels, (int)frames) : throw new InvalidDataException("Too long for a sound.");

    // ---- one sample after the other ---------------------------------------------------------

    private static AudioBuffer Samples(FileStream stream, Format format)
    {
        // A-law and mu-law have a byte for a sample, whatever number of bits the header gives (some give 16, what it decodes to).
        int bytes = format.Tag is ALaw or MuLaw ? 1 : (format.Bits + 7) / 8, channels = format.Channels, frame = bytes * channels;
        Func<byte[], int, float> value = (format.Tag, bytes) switch
        {
            (Pcm, 1) => (b, at) => (b[at] - 128) / 128f,
            (Pcm, 2) => (b, at) => BitConverter.ToInt16(b, at) / 32768f,
            (Pcm, 3) => (b, at) => (b[at] << 8 | b[at + 1] << 16 | b[at + 2] << 24) / 2147483648f,
            (Pcm, 4) => (b, at) => BitConverter.ToInt32(b, at) / 2147483648f,
            (Float, 4) => (b, at) => BitConverter.ToSingle(b, at),
            (Float, 8) => (b, at) => (float)BitConverter.ToDouble(b, at),
            (ALaw, 1) => (b, at) => ALawDecoder.ALawToLinearSample(b[at]) / 32768f,
            (MuLaw, 1) => (b, at) => b[at] == 0x7F ? 0 : MuLawDecoder.MuLawToLinearSample(b[at]) / 32768f,       // (its table has -1 for this one, which is silence)
            _ => throw new InvalidDataException($"{format.Bits} bits for a sample."),
        };
        var sound = Silence(format, format.Bytes / frame);
        var block = new byte[frame * Math.Max(1, 65536 / frame)];
        for (int at = 0; at < sound.Length;)
        {
            int n = Math.Min(block.Length / frame, sound.Length - at);
            stream.ReadExactly(block, 0, n * frame);
            for (int c = 0; c < channels; c++)
            {
                float[] to = sound.Channels[c];
                for (int i = 0, from = c * bytes; i < n; i++, from += frame) to[at + i] = value(block, from);
            }
            at += n;
        }
        return sound;
    }

    // ---- ADPCM: blocks, each with a head to start from and then half a byte for a sample, which says how far the next one is ----

    private static AudioBuffer Blocks(FileStream stream, Format format)
    {
        bool ima = format.Tag == ImaAdpcm;
        int channels = format.Channels, head = (ima ? 4 : 7) * channels;
        if (channels > 2 || format.Bits != 4 || format.Frame <= head) throw new InvalidDataException("Damaged: its blocks can't be so.");
        // By its bytes, not by what it says a block holds: that may be less, never more.
        int Holds(long bytes) => bytes < head ? 0 : ima ? 1 + (int)(bytes - head) / head * 8 : 2 + (int)(bytes - head) * 2 / channels;
        int holds = Holds(format.Frame);
        if (format.Block > 0) holds = Math.Min(holds, format.Block);
        long whole = format.Bytes / format.Frame;
        var sound = Silence(format, whole * holds + Math.Min(holds, Holds(format.Bytes % format.Frame)));
        var block = new byte[format.Frame];
        for (int at = 0; at < sound.Length;)
        {
            int n = Math.Min(holds, sound.Length - at);
            stream.ReadAtLeast(block, block.Length, false);
            for (int c = 0; c < channels; c++)
                if (ima) Ima(block, channels, c, sound.Channels[c].AsSpan(at, n));
                else Ms(block, channels, c, sound.Channels[c].AsSpan(at, n));
            at += n;
        }
        return sound;
    }

    private static readonly int[] ImaIndex = [-1, -1, -1, -1, 2, 4, 6, 8];
    private static readonly int[] ImaStep =
    [
        7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31, 34, 37, 41, 45, 50, 55, 60, 66, 73, 80, 88, 97, 107, 118, 130, 143, 157, 173, 190, 209, 230, 253, 279, 307, 337, 371, 408, 449,
        494, 544, 598, 658, 724, 796, 876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066, 2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358, 5894, 6484, 7132, 7845, 8630, 9493,
        10442, 11487, 12635, 13899, 15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767,
    ];

    /// <summary>One channel of a block: four bytes of each channel in turn, the lower half of a byte first.</summary>
    private static void Ima(byte[] block, int channels, int channel, Span<float> to)
    {
        int value = BitConverter.ToInt16(block, channel * 4), index = Math.Min((int)block[channel * 4 + 2], ImaStep.Length - 1);
        to[0] = value / 32768f;
        for (int i = 1; i < to.Length; i++)
        {
            int half = i - 1, b = block[4 * channels + half / 8 * 4 * channels + channel * 4 + half % 8 / 2], code = half % 2 == 0 ? b & 15 : b >> 4;
            int step = ImaStep[index], by = (step >> 3) + ((code & 1) != 0 ? step >> 2 : 0) + ((code & 2) != 0 ? step >> 1 : 0) + ((code & 4) != 0 ? step : 0);
            value = Math.Clamp(value + ((code & 8) != 0 ? -by : by), short.MinValue, short.MaxValue);
            index = Math.Clamp(index + ImaIndex[code & 7], 0, ImaStep.Length - 1);
            to[i] = value / 32768f;
        }
    }

    private static readonly int[] MsAdapt = [230, 230, 230, 230, 307, 409, 512, 614, 768, 614, 512, 409, 307, 230, 230, 230];
    private static readonly (int Last, int Before)[] MsWeights = [(256, 0), (512, -256), (0, 0), (192, 64), (240, 0), (460, -208), (392, -232)];

    /// <summary>One channel of a block: the channels take turns by half a byte, the upper half first.</summary>
    private static void Ms(byte[] block, int channels, int channel, Span<float> to)
    {
        var weights = MsWeights[block[channel] < MsWeights.Length ? block[channel] : 0];
        int Two(int nth) => BitConverter.ToInt16(block, channels + (nth * channels + channel) * 2);
        int step = Two(0), last = Two(1), before = Two(2);
        to[0] = before / 32768f;
        if (to.Length > 1) to[1] = last / 32768f;
        for (int i = 2; i < to.Length; i++)
        {
            int half = (i - 2) * channels + channel, b = block[7 * channels + half / 2], code = half % 2 == 0 ? b >> 4 : b & 15;
            int value = Math.Clamp((code >= 8 ? code - 16 : code) * step + (last * weights.Last + before * weights.Before >> 8), short.MinValue, short.MaxValue);
            step = Math.Max((int)(short)(MsAdapt[code] * step >> 8), 16);
            (before, last) = (last, value);
            to[i] = value / 32768f;
        }
    }
}
