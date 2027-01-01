using System.Buffers.Binary;
using AHS.Core.Audio;
using NAudio.Codecs;

namespace AHS.Tests;

/// <summary>Files of every kind a sample comes in, made for a test.</summary>
internal static class SoundFiles
{
    /// <summary>What <see cref="Write"/> can make. A WAV can hold several things, and sample packs have them all.</summary>
    public const string Wav = "wav", Sixteen = "wav, 16 bits", Eight = "wav, 8 bits", TwentyFour = "wav, 24 bits", LongForm = "wav, long form", MuLaw = "wav, mu-law", OggInWav = "wav with an ogg in it", Mp3InWav = "wav with an mp3 in it", Ogg = "ogg", Mp3 = "mp3", Flac = "flac";

    /// <summary>A hit: a tone that dies away, half as loud on the right.</summary>
    public static AudioBuffer Hit(double seconds = 0.25, int rate = 44100, double hz = 440)
    {
        var left = new float[(int)Math.Round(rate * seconds)];
        for (int i = 0; i < left.Length; i++) left[i] = (float)(0.6 * Math.Sin(2 * Math.PI * hz * i / rate) * Math.Exp(-6.0 * i / rate));
        return new AudioBuffer(rate, [left, [.. left.Select(x => x / 2)]]);
    }

    /// <summary>Writes a sound as one kind, under any name.</summary>
    public static string Write(string path, string kind, AudioBuffer? sound = null)
    {
        sound ??= Hit();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        switch (kind)
        {
            case Sixteen: File.WriteAllBytes(path, Riff(sound, 1, 16, Interleaved(sound, x => BitConverter.GetBytes((short)Math.Round(x * 32767))))); break;
            case Eight: File.WriteAllBytes(path, Riff(sound, 1, 8, Interleaved(sound, x => [(byte)(128 + Math.Round(x * 127))]))); break;
            case TwentyFour: File.WriteAllBytes(path, Riff(sound, 1, 24, Interleaved(sound, x => { int v = (int)(x * 8388607); return [(byte)v, (byte)(v >> 8), (byte)(v >> 16)]; }))); break;
            case Wav: AudioFile.WriteWav(path, sound); break;
            case LongForm: File.WriteAllBytes(path, Riff(sound, 0xFFFE, 24, Interleaved(sound, x => { int v = (int)(x * 8388607); return [(byte)v, (byte)(v >> 8), (byte)(v >> 16)]; }))); break;
            case MuLaw: File.WriteAllBytes(path, Riff(sound, 7, 8, Interleaved(sound, x => [MuLawEncoder.LinearToMuLawSample((short)(x * 32767))]))); break;
            case OggInWav: File.WriteAllBytes(path, Riff(sound, 0x674F, 16, File.ReadAllBytes(Beside(path, Ogg, sound)))); break;
            case Mp3InWav: File.WriteAllBytes(path, Riff(sound, 0x55, 0, File.ReadAllBytes(Beside(path, Mp3, sound)))); break;
            case Ogg: OggWriter.Write(path, sound, 0.6); break;
            // These two go by the name they are to write.
            case Mp3: Named(path, ".mp3", file => Mp3Writer.Write(file, sound, 192_000)); break;
            case Flac: Named(path, ".flac", file => FlacWriter.Write(file, sound)); break;
            default: throw new ArgumentException(kind);
        }
        return path;
    }

    private static void Named(string path, string extension, Action<string> write)
    {
        if (path.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) { write(path); return; }
        write(path + extension);
        File.Move(path + extension, path, overwrite: true);
    }

    /// <summary>The sound as another kind, where it is not in the way of the test.</summary>
    private static string Beside(string path, string kind, AudioBuffer sound) =>
        Write(Path.Combine(Path.GetTempPath(), "ahs-made-" + Path.GetRandomFileName()), kind, sound);

    private static byte[] Interleaved(AudioBuffer sound, Func<float, byte[]> sample) =>
        [.. Enumerable.Range(0, sound.Length).SelectMany(i => sound.Channels.SelectMany(c => sample(c[i])))];

    private static byte[] Riff(AudioBuffer sound, int tag, int bits, byte[] data)
    {
        static byte[] Two(int v) { var b = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)v); return b; }
        static byte[] Four(int v) { var b = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, v); return b; }
        int channels = sound.ChannelCount, frame = Math.Max(1, channels * bits / 8);
        byte[] format = [.. Two(tag), .. Two(channels), .. Four(sound.SampleRate), .. Four(sound.SampleRate * frame), .. Two(frame), .. Two(bits)];
        // The long form says after that which bits count, which side each channel is on, and what the samples are.
        if (tag == 0xFFFE) format = [.. format, .. Two(22), .. Two(bits), .. Four(3), .. new Guid("00000001-0000-0010-8000-00AA00389B71").ToByteArray()];
        else format = [.. format, .. Two(0)];
        byte[] body = [.. "WAVEfmt "u8, .. Four(format.Length), .. format, .. "fact"u8, .. Four(4), .. Four(sound.Length), .. "data"u8, .. Four(data.Length), .. data];
        return [.. "RIFF"u8, .. Four(body.Length), .. body];
    }
}
