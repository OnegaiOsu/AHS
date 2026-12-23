using System.Buffers.Binary;
using System.Text;

namespace HSAssist.Core.Audio;

/// <summary>How long a WAV is, from its header alone: a few hundred bytes read, whatever its size.</summary>
public static class WavLength
{
    /// <summary>Its length in seconds (null: not a WAV, or it cannot be read).</summary>
    public static double? Of(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 512);
            Span<byte> head = stackalloc byte[12];
            if (stream.ReadAtLeast(head, 12, false) < 12 || Tag(head) is not ("RIFF" or "RF64") || Encoding.ASCII.GetString(head[8..]) != "WAVE") return null;
            uint perSecond = 0;
            Span<byte> chunk = stackalloc byte[8], format = stackalloc byte[16];
            for (int i = 0; i < 64; i++)
            {
                if (stream.ReadAtLeast(chunk, 8, false) < 8) return null;
                long size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]), next = stream.Position + size + (size & 1);
                if (Tag(chunk) == "fmt ")
                {
                    if (size < 16 || stream.ReadAtLeast(format, 16, false) < 16) return null;
                    perSecond = BinaryPrimitives.ReadUInt32LittleEndian(format[8..]);
                }
                // A size the file does not have (still being written, or over 4 GB): what is there counts.
                else if (Tag(chunk) == "data") return perSecond == 0 ? null : Math.Min(size, stream.Length - stream.Position) / (double)perSecond;
                if (next >= stream.Length) return null;
                stream.Position = next;
            }
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string Tag(ReadOnlySpan<byte> at) => Encoding.ASCII.GetString(at[..4]);

    /// <summary>"0.24 s", "3.1 s", "12 s", "2:05".</summary>
    public static string Text(double seconds) =>
        seconds < 1 ? FormattableString.Invariant($"{seconds:0.00} s") : seconds < 9.95 ? FormattableString.Invariant($"{seconds:0.0} s")
        : seconds < 59.5 ? FormattableString.Invariant($"{seconds:0} s") : FormattableString.Invariant($"{(int)Math.Round(seconds) / 60}:{(int)Math.Round(seconds) % 60:00}");
}
