using System.Runtime.InteropServices;

namespace HSAssist.Core.Audio;

/// <summary>libsndfile: writes our OGG files, and reads the WAVs and FLACs nothing else here can.</summary>
internal static class LibSndFile
{
    private const string Library = "libsndfile_x64";
    public const int Reading = 0x10, Writing = 0x20;                    // SFM_READ, SFM_WRITE
    public const int OggVorbis = 0x200000 | 0x0060;                     // SF_FORMAT_OGG | SF_FORMAT_VORBIS
    public const int SetVbrQuality = 0x1300;                            // SFC_SET_VBR_ENCODING_QUALITY

    [StructLayout(LayoutKind.Sequential)]
    public struct Info
    {
        public long Frames;
        public int SampleRate, Channels, Format, Sections, Seekable;
    }

    [DllImport(Library, CharSet = CharSet.Unicode)] public static extern IntPtr sf_wchar_open(string path, int mode, ref Info info);
    [DllImport(Library)] public static extern int sf_command(IntPtr file, int command, ref double data, int size);
    [DllImport(Library)] public static extern long sf_writef_float(IntPtr file, float[] interleaved, long frames);
    [DllImport(Library)] private static extern long sf_readf_float(IntPtr file, float[] interleaved, long frames);
    [DllImport(Library)] public static extern int sf_close(IntPtr file);
    [DllImport(Library)] private static extern IntPtr sf_strerror(IntPtr file);

    /// <summary>What went wrong with a file, or (zero) with opening the last one.</summary>
    public static string? Error(IntPtr file) => Marshal.PtrToStringAnsi(sf_strerror(file));

    public static AudioBuffer Read(string path)
    {
        var info = new Info();
        IntPtr file = sf_wchar_open(path, Reading, ref info);
        if (file == IntPtr.Zero) throw new InvalidDataException(Error(IntPtr.Zero));
        try
        {
            var channels = new List<float>[info.Channels];
            for (int c = 0; c < channels.Length; c++) channels[c] = [];
            var block = new float[8192 * info.Channels];
            for (long read; (read = sf_readf_float(file, block, 8192)) > 0;)
                for (int c = 0; c < channels.Length; c++)
                    for (int i = 0; i < read; i++) channels[c].Add(block[i * info.Channels + c]);
            return new AudioBuffer(info.SampleRate, [.. channels.Select(c => c.ToArray())]);
        }
        finally { sf_close(file); }
    }
}
