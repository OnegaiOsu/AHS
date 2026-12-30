using System.Runtime.InteropServices;

namespace HSAssist.Core.Audio;

/// <summary>libsndfile: writes our OGG files and packs rendered sounds (<see cref="PackedSound"/>). It reads those, and the FLACs Windows can't.</summary>
internal static class LibSndFile
{
    private const string Library = "libsndfile_x64";
    public const int Reading = 0x10, Writing = 0x20;                    // SFM_READ, SFM_WRITE
    public const int OggVorbis = 0x200000 | 0x0060;                     // SF_FORMAT_OGG | SF_FORMAT_VORBIS
    public const int Flac24 = 0x170000 | 0x0003;                        // SF_FORMAT_FLAC | SF_FORMAT_PCM_24
    public const int SetVbrQuality = 0x1300;                            // SFC_SET_VBR_ENCODING_QUALITY
    public const int SetCompression = 0x1301;                           // SFC_SET_COMPRESSION_LEVEL
    public const int Comment = 5;                                       // SF_STR_COMMENT

    [StructLayout(LayoutKind.Sequential)]
    public struct Info
    {
        public long Frames;
        public int SampleRate, Channels, Format, Sections, Seekable;
    }

    [DllImport(Library, CharSet = CharSet.Unicode)] private static extern IntPtr sf_wchar_open(string path, int mode, ref Info info);
    [DllImport(Library)] public static extern int sf_command(IntPtr file, int command, ref double data, int size);
    [DllImport(Library)] public static extern long sf_writef_float(IntPtr file, float[] interleaved, long frames);
    [DllImport(Library)] private static extern long sf_readf_float(IntPtr file, float[] interleaved, long frames);
    [DllImport(Library)] public static extern long sf_writef_int(IntPtr file, int[] interleaved, long frames);
    [DllImport(Library)] public static extern long sf_readf_int(IntPtr file, int[] interleaved, long frames);
    [DllImport(Library)] public static extern int sf_set_string(IntPtr file, int which, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);
    [DllImport(Library)] private static extern IntPtr sf_get_string(IntPtr file, int which);
    [DllImport(Library)] public static extern int sf_error(IntPtr file);
    [DllImport(Library)] public static extern int sf_close(IntPtr file);
    [DllImport(Library)] private static extern IntPtr sf_strerror(IntPtr file);

    /// <summary>Zero: it can't be opened.</summary>
    /// <exception cref="InvalidDataException">To read: it does not begin as a FLAC does.</exception>
    public static IntPtr Open(string path, int mode, ref Info info)
    {
        // Only FLACs are read with it: the other kinds have their own readers (AudioFile).
        if (mode == Reading && !IsFlac(path)) throw new InvalidDataException("No FLAC.");
        return sf_wchar_open(OperatingSystem.IsWindows() ? Whole(Path.GetFullPath(path)) : path, mode, ref info);
    }

    private static bool IsFlac(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            Span<byte> head = stackalloc byte[4];
            return file.ReadAtLeast(head, 4, false) == 4 && head.SequenceEqual("fLaC"u8);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new InvalidDataException(e.Message, e); }
    }

    /// <summary>A full path as Windows takes it from any program, however long it is: past 259 characters it otherwise finds nothing there (.NET does this by itself).</summary>
    internal static string Whole(string path) =>
        path.Length < 250 || path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

    /// <summary>What went wrong with a file, or (zero) with opening the last one.</summary>
    public static string? Error(IntPtr file) => Marshal.PtrToStringAnsi(sf_strerror(file));

    /// <summary>A text in the file (null: it has none of that kind).</summary>
    public static string? Text(IntPtr file, int which) => Marshal.PtrToStringUTF8(sf_get_string(file, which));

    /// <summary>Reads a whole FLAC.</summary>
    public static AudioBuffer Read(string path)
    {
        var info = new Info();
        IntPtr file = Open(path, Reading, ref info);
        if (file == IntPtr.Zero) throw new InvalidDataException(Error(IntPtr.Zero));
        try
        {
            var channels = new List<float>[info.Channels];
            for (int c = 0; c < channels.Length; c++) channels[c] = [];
            var block = new float[8192 * info.Channels];
            for (long read, all = 0; (read = sf_readf_float(file, block, 8192)) > 0;)
            {
                if ((all += read * info.Channels) > WavReader.MostSamples) throw new InvalidDataException("Too long for a sound.");
                for (int c = 0; c < channels.Length; c++)
                    for (int i = 0; i < read; i++) channels[c].Add(block[i * info.Channels + c]);
            }
            return new AudioBuffer(info.SampleRate, [.. channels.Select(c => c.ToArray())]);
        }
        finally { sf_close(file); }
    }
}
