using static HSAssist.Core.Audio.LibSndFile;

namespace HSAssist.Core.Audio;

/// <summary>
/// Writes Ogg Vorbis with libsndfile (libvorbis inside), variable bit rate at a quality from 0 to 1
/// (0.4 is about 128 kbps in stereo at 44.1 kHz). Vorbis files say where their audio starts, so a
/// hitsound keeps its length and timing, and its peak within 5 ms; osu!'s ranking criteria allow
/// .ogg hitsounds. Every file carries about 4 KB of headers (the codebooks).
/// </summary>
public static class OggWriter
{
    public static void Write(string path, AudioBuffer audio, double quality = 0.4)
    {
        if (audio.ChannelCount > 2) audio = audio.ToStereo();
        // Vorbis ends at 200 kHz.
        if (audio.SampleRate > 192000) audio = Resampler.Resample(audio, 96000);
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
        var info = new LibSndFile.Info { SampleRate = audio.SampleRate, Channels = channels, Format = OggVorbis };
        IntPtr file = Open(path, Writing, ref info);
        if (file == IntPtr.Zero) throw new IOException($"Could not write {Path.GetFileName(path)}: {Error(IntPtr.Zero)}");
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
                    throw new IOException($"Could not write {Path.GetFileName(path)}: {Error(file)}");
            }
        }
        finally
        {
            sf_close(file);
        }
    }
}
