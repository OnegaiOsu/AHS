using System.Runtime.InteropServices;

namespace HSAssist.Core.Audio;

/// <summary>
/// Writes Ogg Vorbis with libsndfile (libvorbis inside), variable bit rate at a quality from 0 to 1
/// (0.4 is about 128 kbps in stereo at 44.1 kHz). Vorbis files say where their audio starts, so a
/// hitsound keeps its length and timing, and its peak within 5 ms; osu!'s ranking criteria allow
/// .ogg hitsounds. Every file carries about 4 KB of headers (the codebooks).
/// </summary>
public static class OggWriter
{
    private const string Library = "libsndfile_x64";
    private const int Write_ = 0x20;                       // SFM_WRITE
    private const int OggVorbis = 0x200000 | 0x0060;       // SF_FORMAT_OGG | SF_FORMAT_VORBIS
    private const int SetVbrQuality = 0x1300;              // SFC_SET_VBR_ENCODING_QUALITY

    [StructLayout(LayoutKind.Sequential)]
    private struct Info
    {
        public long Frames;
        public int SampleRate, Channels, Format, Sections, Seekable;
    }

    [DllImport(Library, CharSet = CharSet.Unicode)] private static extern IntPtr sf_wchar_open(string path, int mode, ref Info info);
    [DllImport(Library)] private static extern int sf_command(IntPtr file, int command, ref double data, int size);
    [DllImport(Library)] private static extern long sf_writef_float(IntPtr file, float[] interleaved, long frames);
    [DllImport(Library)] private static extern int sf_close(IntPtr file);
    [DllImport(Library)] private static extern IntPtr sf_strerror(IntPtr file);

    public static void Write(string path, AudioBuffer audio, double quality = 0.4)
    {
        if (audio.ChannelCount > 2) audio = audio.ToStereo();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        // A temporary name first, so a failed encode never leaves half a file behind.
        string temporary = path + ".part.ogg";
        try
        {
            Encode(temporary, audio, Math.Clamp(quality, 0, 1));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static void Encode(string path, AudioBuffer audio, double quality)
    {
        int channels = audio.ChannelCount;
        var info = new Info { SampleRate = audio.SampleRate, Channels = channels, Format = OggVorbis };
        IntPtr file = sf_wchar_open(path, Write_, ref info);
        if (file == IntPtr.Zero) throw new IOException($"Could not write {Path.GetFileName(path)}: {Marshal.PtrToStringAnsi(sf_strerror(IntPtr.Zero))}");
        try
        {
            sf_command(file, SetVbrQuality, ref quality, sizeof(double));
            const int Block = 4096;
            var interleaved = new float[Block * channels];
            for (int at = 0; at < audio.Length; at += Block)
            {
                int n = Math.Min(Block, audio.Length - at);
                for (int i = 0; i < n; i++)
                    for (int c = 0; c < channels; c++)
                        interleaved[i * channels + c] = Math.Clamp(audio.Channels[c][at + i], -1f, 1f);
                if (sf_writef_float(file, interleaved, n) != n)
                    throw new IOException($"Could not write {Path.GetFileName(path)}: {Marshal.PtrToStringAnsi(sf_strerror(file))}");
            }
        }
        finally
        {
            sf_close(file);
        }
    }
}
