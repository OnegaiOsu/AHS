using NAudio.MediaFoundation;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace AHS.Core.Audio;

/// <summary>
/// Writes 24-bit FLAC with Windows' own encoder (Media Foundation). Separated stems often peak a little
/// over full scale (drum stems up to +2 dB in testing), which FLAC cannot hold, so audio that peaks
/// over is turned down first and the factor that restores it is returned: multiply what is read back
/// by it. 24-bit keeps the error under 2e-7 (about -134 dB); a 216 s stereo stem is a third of its
/// 32-bit float WAV.
/// </summary>
public static class FlacWriter
{
    private static readonly Encoding Windows = new(static (path, audio, gain) =>
    {
        MediaFoundationApi.Startup();
        var type = MediaFoundationEncoder.GetOutputMediaTypes(AudioSubtypes.MFAudioFormat_FLAC)
            .FirstOrDefault(m => m.SampleRate == audio.SampleRate && m.ChannelCount == audio.ChannelCount && m.BitsPerSample == 24)
            ?? throw new NotSupportedException($"Windows' FLAC encoder has no 24-bit {audio.ChannelCount}-channel {audio.SampleRate} Hz format.");
        using var encoder = new MediaFoundationEncoder(type);
        encoder.Encode(path, new SampleToWaveProvider24(new Scaled(audio, gain)));
    });

    /// <returns>The gain to apply when reading the file back (1 when nothing was turned down).</returns>
    public static double Write(string path, AudioBuffer audio) => Write(path, audio, Windows);

    /// <summary>
    /// What writes the files. Windows sometimes refuses one, or ends the program, when a program's first ones begin side by side. So
    /// a tiny one goes first, alone; all others may be written at the same time. One that fails gets a second try.
    /// </summary>
    /// <param name="encode">Writes a file: its path, the sound, and the gain it is written with.</param>
    internal sealed class Encoding(Action<string, AudioBuffer, float> encode)
    {
        private readonly object _gate = new();
        private volatile bool _begun;

        public void Write(string path, AudioBuffer audio, float gain)
        {
            Begin();
            try { encode(path, audio, gain); }
            catch (Exception e) when (e is not NotSupportedException) { encode(path, audio, gain); }
        }

        private void Begin()
        {
            if (_begun) return;
            lock (_gate)
            {
                if (_begun) return;
                string first = Path.Combine(Path.GetTempPath(), $"ahs-{Guid.NewGuid():N}.flac");
                try
                {
                    encode(first, new AudioBuffer(44100, [new float[4410], new float[4410]]), 1);
                    _begun = true;
                }
                catch (Exception) { /* the next file tries it again; this one is written all the same */ }
                finally
                {
                    try { File.Delete(first); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* a tiny file in the temporary folder */ }
                }
            }
        }
    }

    internal static double Write(string path, AudioBuffer audio, Encoding encoding)
    {
        if (audio.ChannelCount > 2) audio = audio.ToStereo();
        float peak = 0;
        foreach (var channel in audio.Channels)
            foreach (float v in channel) peak = Math.Max(peak, Math.Abs(v));
        double restore = peak > 0.999f ? peak / 0.999 : 1;

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temporary = path + ".part.flac";
        try
        {
            encoding.Write(temporary, audio, (float)(1 / restore));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        return restore;
    }

    /// <summary>Reads a FLAC written here and restores its level.</summary>
    public static AudioBuffer Read(string path, double gain)
    {
        var audio = AudioFile.Read(path);
        if (Math.Abs(gain - 1) > 1e-9)
            foreach (var channel in audio.Channels)
                for (int i = 0; i < channel.Length; i++) channel[i] = (float)(channel[i] * gain);
        return audio;
    }

    private sealed class Scaled(AudioBuffer audio, float gain) : ISampleProvider
    {
        private long _position;

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(audio.SampleRate, audio.ChannelCount);

        public int Read(float[] buffer, int offset, int count)
        {
            int channels = audio.ChannelCount;
            int frames = (int)Math.Min(count / channels, audio.Length - _position);
            for (int i = 0; i < frames; i++)
                for (int c = 0; c < channels; c++)
                    buffer[offset + i * channels + c] = audio.Channels[c][_position + i] * gain;
            _position += frames;
            return frames * channels;
        }
    }
}
