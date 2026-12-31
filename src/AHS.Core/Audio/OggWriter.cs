using static AHS.Core.Audio.LibSndFile;

namespace AHS.Core.Audio;

/// <summary>
/// Writes Ogg Vorbis with libsndfile (libvorbis inside), variable bit rate at a quality from 0 to 1
/// (0.4 is about 128 kbps in stereo at 44.1 kHz). Vorbis files say where their audio starts, so a
/// hitsound keeps its length and timing, and its peak within 5 ms; osu!'s ranking criteria allow
/// .ogg hitsounds. Every file carries about 4 KB of headers (the codebooks).
/// </summary>
public static class OggWriter
{
    /// <summary>The highest peak a sound should have before it is encoded to OGG or MP3, dBFS: what is decoded goes over the peaks it was made of.</summary>
    public const double PeakDb = -1;

    /// <summary>The sound with the channels and the rate it is encoded with. <see cref="Write"/> does it too; before that for what looks at its peaks.</summary>
    public static AudioBuffer Prepare(AudioBuffer audio)
    {
        if (audio.ChannelCount > 2) audio = audio.ToStereo();
        // Vorbis ends at 200 kHz.
        return audio.SampleRate > 192000 ? Resampler.Resample(audio, 96000) : audio;
    }

    public static void Write(string path, AudioBuffer audio, double quality = 0.4)
    {
        audio = Prepare(audio);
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
                        interleaved[i * channels + c] = audio.Channels[c][at + i] is var x && float.IsNaN(x) ? 0 : Math.Clamp(x, -1f, 1f);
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
