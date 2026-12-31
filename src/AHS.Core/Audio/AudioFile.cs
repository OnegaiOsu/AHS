using NAudio.Wave;
using NVorbis;

namespace AHS.Core.Audio;

/// <summary>Decodes audio files to <see cref="AudioBuffer"/> and writes WAV files.</summary>
public static class AudioFile
{
    /// <summary>
    /// Decodes a whole file at its native sample rate, by what is in it: sounds are often called .wav and are something else.
    /// MP3 goes through NLayer with gapless trimming, OGG Vorbis through NVorbis, a plain WAV is read
    /// directly, any other WAV by <see cref="WavReader"/>, and anything else (FLAC, M4A, a WAV with GSM in it) by Windows Media Foundation.
    /// A rendered sound of a project may be packed (<see cref="PackedSound"/>).
    /// </summary>
    /// <exception cref="InvalidDataException">There is no sound in it that can be read (<see cref="Unreadable"/>).</exception>
    public static AudioBuffer Read(string path)
    {
        try { return File.Exists(path) ? ReadFile(path) : ReadPacked(path); }
        // Packed this very moment.
        catch (FileNotFoundException) when (PackedSound.Exists(path)) { return ReadPacked(path); }
        // Each decoder has its own way to say that it found no sound.
        catch (Exception e) when (e is EndOfStreamException or not (IOException or UnauthorizedAccessException or OutOfMemoryException))
        {
            string why = e is WavReader.UnknownKindException ? ": " + e.Message : ".";
            throw new InvalidDataException($"{Path.GetFileName(path)} can't be read{why}", e) { Data = { [nameof(Unreadable)] = path } };
        }
    }

    /// <summary>The file that <see cref="Read"/> found no sound in (null: this went wrong elsewhere).</summary>
    public static string? Unreadable(InvalidDataException e) => e.Data[nameof(Unreadable)] as string;

    private static AudioBuffer ReadPacked(string path) =>
        PackedSound.Exists(path) ? PackedSound.Read(path) : throw new FileNotFoundException("Audio file not found.", path);

    private static AudioBuffer ReadFile(string path)
    {
        // One that does not begin like any of them (an MP3 with something else in front, M4A) goes by its name.
        var header = SoundHeader.Of(path);
        if (header is null) WavReader.Check(path);
        var kind = header?.Kind ?? Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".mp3" => SoundKind.Mp3, ".ogg" => SoundKind.Ogg, ".wav" => SoundKind.Wav, _ => (SoundKind?)null,
        };
        return kind switch
        {
            SoundKind.Mp3 => ReadMp3(path),
            SoundKind.Ogg => ReadVorbis(path, header?.At ?? 0),
            SoundKind.Wav => ReadPlainWav(path),
            SoundKind.OtherWav => WavReader.Read(path) ?? ReadWithWindows(path, new FileInfo(path).Length * 5),
            SoundKind.Flac => ReadFlac(path, header?.At ?? 0),
            _ => ReadWithWindows(path),
        };
    }

    private static AudioBuffer ReadPlainWav(string path)
    {
        // Opened here, as with an MP3.
        using var file = File.OpenRead(path);
        return ReadWithNAudio(new WaveFileReader(file), file.Length);
    }

    private static AudioBuffer ReadWithWindows(string path, long most = long.MaxValue) =>
        ReadWithNAudio(new MediaFoundationReader(path, new MediaFoundationReader.MediaFoundationReaderSettings { RequestFloatOutput = true }), most);

    /// <summary>Windows does not take one with a tag in front, and not every edition of it has a decoder.</summary>
    private static AudioBuffer ReadFlac(string path, long at)
    {
        try { return ReadWithWindows(path); }
        catch (System.Runtime.InteropServices.COMException) when (at == 0) { return LibSndFile.Read(path); }
        catch (System.Runtime.InteropServices.COMException)
        {
            // libsndfile takes one that begins as a FLAC does, so it gets the file from there on.
            string bare = Path.Combine(Path.GetTempPath(), $"ahs-{Guid.NewGuid():N}.flac");
            try
            {
                using (var from = File.OpenRead(path))
                using (var to = File.Create(bare))
                {
                    from.Position = at;
                    from.CopyTo(to);
                }
                return LibSndFile.Read(bare);
            }
            finally { File.Delete(bare); }
        }
    }

    /// <summary>Writes 32-bit float WAV, which keeps the full range of model output.</summary>
    public static void WriteWav(string path, AudioBuffer audio)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var file = File.Create(path);
        WriteWav(file, audio);
    }

    /// <summary>Writes 32-bit float WAV to a stream (left open).</summary>
    public static void WriteWav(Stream stream, AudioBuffer audio)
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(audio.SampleRate, audio.ChannelCount);
        using var writer = new WaveFileWriter(new NAudio.Utils.IgnoreDisposeStream(stream), format);
        var interleaved = new float[audio.ChannelCount * 8192];
        for (int start = 0; start < audio.Length; start += 8192)
        {
            int frames = Math.Min(8192, audio.Length - start);
            for (int i = 0; i < frames; i++)
                for (int c = 0; c < audio.ChannelCount; c++)
                    interleaved[i * audio.ChannelCount + c] = audio.Channels[c][start + i];
            // Raw bytes: WaveFileWriter.WriteSamples converts one sample at a time and was the
            // slowest step of a pipeline run.
            var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(interleaved.AsSpan(0, frames * audio.ChannelCount));
            writer.Write(bytes);
        }
    }

    /// <summary>
    /// Decodes MP3 so that sample 0 is the first sample of the original recording, the way
    /// gapless decoders (mpg123, and the DAWs built on it) do: the decoder's own 529-sample delay
    /// and the encoder delay and padding from the LAME/Info header are removed. Windows' own
    /// decoder keeps them, which shifted every beat about 40 ms late in testing.
    /// NLayer already applies a LAME header's delay and padding but not other encoders' (FFmpeg),
    /// so the output length tells us which trims are still due.
    /// </summary>
    private static AudioBuffer ReadMp3(string path)
    {
        var info = Mp3GaplessInfo.Read(path);
        float[] interleaved;
        int channels, sampleRate;
        // Opened here: the decoder leaves the file open when it finds nothing in it.
        using (var file = File.OpenRead(path))
        using (var reader = new NLayer.MpegFile(file))
        {
            channels = reader.Channels;
            sampleRate = reader.SampleRate;
            // Sized from the file's own length: a list that grows as it goes copied the whole song about 25 times over.
            var samples = new List<float>(Expected(reader.Length / sizeof(float)));
            var block = new float[channels * 8192];
            int read;
            while ((read = reader.ReadSamples(block, 0, block.Length)) > 0)
                samples.AddRange(block.AsSpan(0, read));
            interleaved = samples.ToArray();
        }

        int frames = interleaved.Length / channels;
        int trimStart = Mp3GaplessInfo.DecoderDelay, trimEnd = 0;
        if (info is { FrameCount: int count } && (info.EncoderDelay > 0 || info.Padding > 0))
        {
            long raw = (long)count * 1152;
            if (frames == raw)
            {
                trimStart = info.EncoderDelay + Mp3GaplessInfo.DecoderDelay;
                trimEnd = Math.Max(0, info.Padding - Mp3GaplessInfo.DecoderDelay);
            }
        }
        trimStart = Math.Min(trimStart, frames);
        trimEnd = Math.Min(trimEnd, frames - trimStart);

        var span = interleaved.AsSpan(trimStart * channels, (frames - trimStart - trimEnd) * channels);
        return Deinterleave(span, channels, sampleRate);
    }

    /// <summary>
    /// Reads a project's song so that it starts where osu! starts it. For most files that is where <see cref="Read"/> does, and the result is
    /// the same. osu! starts MP3s without a note of their encoder 529 samples later: it plays what the decoder puts before the sound.
    /// </summary>
    /// <returns>The song, and whether it starts elsewhere than <see cref="Read"/> has it.</returns>
    public static (AudioBuffer Audio, bool Moved) ReadSong(string path)
    {
        var read = Read(path);
        try { return SoundHeader.StartOf(path) is { } start ? ReadSong(path, read, start) : (read, false); }
        // The decoder found no sound from there on. A file that can't be opened this time must not pass for one that starts elsewhere.
        catch (Exception e) when (e is EndOfStreamException or not (IOException or UnauthorizedAccessException or OutOfMemoryException)) { return (read, false); }
    }

    private static (AudioBuffer Audio, bool Moved) ReadSong(string path, AudioBuffer read, SoundHeader.Mp3Start start)
    {
        var bytes = File.ReadAllBytes(path);
        using var reader = new NLayer.MpegFile(new MemoryStream(bytes, (int)start.At, bytes.Length - (int)start.At));
        int channels = reader.Channels;
        var samples = new List<float>();
        var block = new float[channels * 8192];
        int got, same = 0;
        bool moved = start.Lost > 0 || channels != read.ChannelCount || reader.SampleRate != read.SampleRate;
        while ((got = reader.ReadSamples(block, 0, block.Length)) > 0)
        {
            // Decoded alike, sample by sample, until they are known to start at the same place. The first pieces depend on what was before them.
            for (int i = 0; i < got && !moved; i++)
            {
                int at = (samples.Count + i) / channels - start.Skip;
                if (at < Settled || block[i] == 0) continue;
                if (at < read.Length ? read.Channels[i % channels][at] != block[i] : at >= read.Length + Settled) moved = true;
                else if (at < read.Length && ++same == Settled) return (read, false);
            }
            samples.AddRange(block.AsSpan(0, got));
        }
        samples.InsertRange(0, new float[Math.Clamp(start.Samples - samples.Count / channels, 0, start.Lost) * channels]);
        int frames = samples.Count / channels, from = Math.Min(start.Skip, frames), to = Math.Max(from, frames - start.SkipAtEnd);
        if (!moved || to == from) return (read, false);
        var all = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(samples);
        return (Deinterleave(all[(from * channels)..(to * channels)], channels, reader.SampleRate), true);
    }

    /// <summary>After so many samples a decoder gives the same whatever came before, and so many alike are no coincidence.</summary>
    private const int Settled = 4608;

    private static AudioBuffer ReadVorbis(string path, long at)
    {
        // Opened here, as with an MP3. From where it begins on: the decoder takes the stream's start for it.
        using Stream file = at == 0 ? File.OpenRead(path) : new MemoryStream(File.ReadAllBytes(path)[(int)at..]);
        using var reader = new VorbisReader(file, closeOnDispose: false);
        var samples = new List<float>(Expected(reader.TotalSamples * reader.Channels));
        var block = new float[reader.Channels * 8192];
        int read;
        while ((read = reader.ReadSamples(block, 0, block.Length)) > 0)
            samples.AddRange(block.AsSpan(0, read));
        return Deinterleave(samples, reader.Channels, reader.SampleRate);
    }

    /// <param name="most">More samples than this can't be in it, whatever it says.</param>
    private static AudioBuffer ReadWithNAudio(WaveStream stream, long most = long.MaxValue)
    {
        using (stream)
        {
            var provider = stream.ToSampleProvider();
            int channels = provider.WaveFormat.Channels;
            if (channels > WavReader.MostChannels) throw new InvalidDataException($"{channels} channels.");
            var samples = new List<float>(Expected(Math.Min(most, (long)(stream.TotalTime.TotalSeconds * provider.WaveFormat.SampleRate * channels) + channels * 64L)));
            var block = new float[channels * 8192];
            int read;
            while ((read = provider.Read(block, 0, block.Length)) > 0)
                samples.AddRange(block.AsSpan(0, read));
            return Deinterleave(samples, channels, provider.WaveFormat.SampleRate);
        }
    }

    /// <summary>A list's first size for a length a file states (none when it does not say, or says nonsense: over an hour at 96 kHz stereo).</summary>
    private static int Expected(long samples) => samples is > 0 and < 3600L * 96000 * 2 ? (int)samples : 0;

    private static AudioBuffer Deinterleave(List<float> interleaved, int channelCount, int sampleRate) =>
        Deinterleave(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(interleaved), channelCount, sampleRate);

    private static AudioBuffer Deinterleave(ReadOnlySpan<float> interleaved, int channelCount, int sampleRate)
    {
        int frames = interleaved.Length / channelCount;
        var channels = new float[channelCount][];
        for (int c = 0; c < channelCount; c++)
            channels[c] = new float[frames];
        for (int i = 0; i < frames; i++)
            for (int c = 0; c < channelCount; c++)
                channels[c][i] = interleaved[i * channelCount + c];
        return new AudioBuffer(sampleRate, channels);
    }
}
