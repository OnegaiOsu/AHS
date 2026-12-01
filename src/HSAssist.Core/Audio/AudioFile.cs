using NAudio.Wave;
using NVorbis;

namespace HSAssist.Core.Audio;

/// <summary>Decodes audio files to <see cref="AudioBuffer"/> and writes WAV files.</summary>
public static class AudioFile
{
    /// <summary>
    /// Decodes a whole file at its native sample rate.
    /// OGG Vorbis goes through NVorbis; WAV is read directly; everything else
    /// (MP3, FLAC, M4A) goes through Windows Media Foundation.
    /// </summary>
    public static AudioBuffer Read(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException("Audio file not found.", path);

        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".ogg" => ReadVorbis(path),
            ".wav" => ReadWithNAudio(new WaveFileReader(path)),
            _ => ReadWithNAudio(new MediaFoundationReader(path,
                     new MediaFoundationReader.MediaFoundationReaderSettings { RequestFloatOutput = true })),
        };
    }

    /// <summary>Writes 32-bit float WAV, which keeps the full range of model output.</summary>
    public static void WriteWav(string path, AudioBuffer audio)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var format = WaveFormat.CreateIeeeFloatWaveFormat(audio.SampleRate, audio.ChannelCount);
        using var writer = new WaveFileWriter(path, format);
        var interleaved = new float[audio.ChannelCount * 8192];
        for (int start = 0; start < audio.Length; start += 8192)
        {
            int frames = Math.Min(8192, audio.Length - start);
            for (int i = 0; i < frames; i++)
                for (int c = 0; c < audio.ChannelCount; c++)
                    interleaved[i * audio.ChannelCount + c] = audio.Channels[c][start + i];
            writer.WriteSamples(interleaved, 0, frames * audio.ChannelCount);
        }
    }

    private static AudioBuffer ReadVorbis(string path)
    {
        using var reader = new VorbisReader(path);
        var samples = new List<float>(capacity: (int)Math.Min(int.MaxValue, reader.TotalSamples * reader.Channels));
        var block = new float[reader.Channels * 8192];
        int read;
        while ((read = reader.ReadSamples(block, 0, block.Length)) > 0)
            samples.AddRange(block.AsSpan(0, read));
        return Deinterleave(samples, reader.Channels, reader.SampleRate);
    }

    private static AudioBuffer ReadWithNAudio(WaveStream stream)
    {
        using (stream)
        {
            var provider = stream.ToSampleProvider();
            int channels = provider.WaveFormat.Channels;
            var samples = new List<float>();
            var block = new float[channels * 8192];
            int read;
            while ((read = provider.Read(block, 0, block.Length)) > 0)
                samples.AddRange(block.AsSpan(0, read));
            return Deinterleave(samples, channels, provider.WaveFormat.SampleRate);
        }
    }

    private static AudioBuffer Deinterleave(List<float> interleaved, int channelCount, int sampleRate)
    {
        int frames = interleaved.Count / channelCount;
        var channels = new float[channelCount][];
        for (int c = 0; c < channelCount; c++)
            channels[c] = new float[frames];
        for (int i = 0; i < frames; i++)
            for (int c = 0; c < channelCount; c++)
                channels[c][i] = interleaved[i * channelCount + c];
        return new AudioBuffer(sampleRate, channels);
    }
}
