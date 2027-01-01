using NAudio.MediaFoundation;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace AHS.Core.Audio;

/// <summary>
/// Writes MP3 with Windows' own encoder (Media Foundation, built into Windows 8 and later), so no
/// extra encoder has to be installed. The encoder takes 16-bit stereo or mono at 44.1 or 48 kHz;
/// other rates are resampled first.
/// </summary>
public static class Mp3Writer
{
    public const int DefaultBitRate = 320_000;

    /// <summary>The sound with the channels and the rate it is encoded with. Write does it too; before that for what looks at its peaks.</summary>
    public static AudioBuffer Prepare(AudioBuffer audio)
    {
        if (audio.ChannelCount > 2) audio = audio.ToStereo();
        return audio.SampleRate is 44100 or 48000 ? audio : Resampler.Resample(audio, audio.SampleRate > 44100 ? 48000 : 44100);
    }

    /// <param name="cancel">Stops the encoder; nothing is left behind, and a file already at <paramref name="path"/> stays as it was.</param>
    public static void Write(string path, AudioBuffer audio, int bitRate = DefaultBitRate, CancellationToken cancel = default) =>
        Write(path, audio, bitRate, null, cancel);

    /// <param name="reading">Told each time the encoder asks for sound (the tests).</param>
    internal static void Write(string path, AudioBuffer audio, int bitRate, Action? reading, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        audio = Prepare(audio);

        MediaFoundationApi.Startup();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var provider = new SampleToWaveProvider16(new BufferProvider(audio, reading, cancel));
        // Write to a temporary name first so a failed encode never leaves half a file behind.
        string temporary = path + ".part.mp3";
        try
        {
            MediaFoundationEncoder.EncodeToMp3(provider, temporary, bitRate);
            cancel.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    /// <summary>Reads an <see cref="AudioBuffer"/> as interleaved float samples.</summary>
    private sealed class BufferProvider(AudioBuffer audio, Action? reading, CancellationToken cancel) : ISampleProvider
    {
        private long _position;

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(audio.SampleRate, audio.ChannelCount);

        public int Read(float[] buffer, int offset, int count)
        {
            reading?.Invoke();
            cancel.ThrowIfCancellationRequested();
            int channels = audio.ChannelCount;
            int frames = (int)Math.Min(count / channels, audio.Length - _position);
            for (int i = 0; i < frames; i++)
                for (int c = 0; c < channels; c++)
                    buffer[offset + i * channels + c] = audio.Channels[c][_position + i];
            _position += frames;
            return frames * channels;
        }
    }
}
