namespace AHS.Core.Audio;

/// <summary>
/// The Xing/Info header that LAME and FFmpeg write into the first MP3 frame. It holds the
/// number of audio frames and the encoder delay and padding, which a gapless decoder trims
/// so that sample 0 of the decoded audio is sample 0 of the original recording.
/// Samples, and the songs of projects from before <see cref="AudioFile.ReadSong"/>, start by this.
/// </summary>
public sealed record Mp3GaplessInfo(int? FrameCount, int EncoderDelay, int Padding)
{
    /// <summary>Samples every MPEG-1 Layer III decoder outputs before the first real sample.</summary>
    public const int DecoderDelay = 529;

    public static Mp3GaplessInfo? Read(string path)
    {
        var head = new byte[16384];
        int read;
        using (var stream = File.OpenRead(path))
        {
            // Skip an ID3v2 tag first: with cover art it can be far larger than the read buffer.
            var id3 = new byte[10];
            if (stream.ReadAtLeast(id3, id3.Length, throwOnEndOfStream: false) < id3.Length) return null;
            stream.Position = Id3Size(id3);
            read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        }

        int frame = FindFrameSync(head, 0, read);
        if (frame < 0) return null;

        // Side-information size decides where the Xing tag sits (MPEG-1: 32 bytes stereo, 17 mono).
        bool mono = (head[frame + 3] >> 6) == 3;
        int tag = frame + 4 + (mono ? 17 : 32);
        if (tag + 8 > read) return null;
        string id = System.Text.Encoding.ASCII.GetString(head, tag, 4);
        if (id is not ("Xing" or "Info")) return null;

        int flags = BigEndian(head, tag + 4);
        if ((flags & 1) != 0 && tag + 12 > read) return null;
        int at = tag + 8;
        int? frames = null;
        if ((flags & 1) != 0) { frames = BigEndian(head, at); at += 4; }
        if ((flags & 2) != 0) at += 4;       // byte count
        if ((flags & 4) != 0) at += 100;     // seek table
        if ((flags & 8) != 0) at += 4;       // quality

        // LAME extension: 9-byte encoder string, then delay/padding at offset 21 (12 bits each).
        int delayAt = at + 21;
        if (delayAt + 3 > read) return new Mp3GaplessInfo(frames, 0, 0);
        int delay = (head[delayAt] << 4) | (head[delayAt + 1] >> 4);
        int padding = ((head[delayAt + 1] & 0x0F) << 8) | head[delayAt + 2];
        return new Mp3GaplessInfo(frames, delay, padding);
    }

    private static int Id3Size(byte[] b)
    {
        if (b[0] != 'I' || b[1] != 'D' || b[2] != '3') return 0;
        int size = (b[6] << 21) | (b[7] << 14) | (b[8] << 7) | b[9];
        bool footer = (b[5] & 0x10) != 0;
        return 10 + size + (footer ? 10 : 0);
    }

    private static int FindFrameSync(byte[] b, int from, int length)
    {
        for (int i = Math.Max(0, from); i < length - 4; i++)
            if (b[i] == 0xFF && (b[i + 1] & 0xE0) == 0xE0)
                return i;
        return -1;
    }

    private static int BigEndian(byte[] b, int i) => (b[i] << 24) | (b[i + 1] << 16) | (b[i + 2] << 8) | b[i + 3];
}
