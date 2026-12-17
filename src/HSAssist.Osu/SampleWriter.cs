using HSAssist.Core.Audio;
using Mapping_Tools.Core.Audio;
using Mapping_Tools.Core.HitsoundStuff;
using NAudio.Wave;

namespace HSAssist.Osu;

/// <summary>
/// Writes one file per schema entry (such as <c>drum-hitnormal2</c>): a lone unchanged source is
/// copied as it is, anything else is decoded, scaled, summed and written as 16-bit WAV. This is
/// what Mapping Tools' sample export does, minus float WAV (untested in osu!) and plus a check
/// that a copied file is a format osu! plays.
/// </summary>
internal static class SampleWriter
{
    private static readonly string[] OsuFormats = [".wav", ".ogg", ".mp3"];

    public static IReadOnlyList<string> WriteSchema(SampleSchema schema, string folder,
        SampleGeneratingArgsComparer comparer, List<string> warnings, IReadOnlyList<ISampleEffect>? effects = null, bool trimLatePeaks = false,
        SampleFormat? format = null)
    {
        format ??= SampleFormat.Default;
        effects = [.. (effects ?? []).Where(e => !e.Neutral)];
        var written = new List<string>();
        foreach ((string key, var sources) in schema)
        {
            var valid = sources.Where(s => !string.IsNullOrWhiteSpace(s.Path) && File.Exists(s.Path))
                               .Distinct(comparer).ToList();
            if (valid.Count == 0)
                continue;

            // A file of the same name in another format would shadow or confuse the new one.
            foreach (string extension in OsuFormats)
                File.Delete(Path.Combine(folder, key + extension));

            string extensionOfSource = valid[0].GetExtension().ToLowerInvariant();
            double? late = trimLatePeaks ? LatePeakMs(valid) : null;
            if (valid.Count == 1 && effects.Count == 0 && late is null && format.Untouched && valid[0].CanCopyPaste && OsuFormats.Contains(extensionOfSource))
            {
                string name = key + extensionOfSource;
                File.Copy(valid[0].Path, Path.Combine(folder, name), overwrite: true);
                written.Add(name);
                continue;
            }

            var mix = Mix(valid);
            foreach (var effect in effects)
                mix = effect.Process(mix);
            if (trimLatePeaks && SampleChecks.FirstPeakMs(mix) is { } peakMs && peakMs > SampleChecks.MaxPeakDelayMs)
            {
                mix = SampleChecks.TrimToPeak(mix);
                warnings.Add($"{key}.wav: its peak came {peakMs:0.0} ms in; trimmed so it comes at 1 ms (the 5 ms rule)");
            }
            // A file that sums several sounds is limited (at -0.3 dBFS) instead of clipping in osu!.
            if (valid.Count > 1)
            {
                var limiter = new Effects.Limiter(new Effects.LimiterSettings());
                mix = limiter.Process(mix);
                if (limiter.LastReductionDb > 0.05)
                    warnings.Add($"{key}.wav: {valid.Count} sounds summed peaked {limiter.LastReductionDb:0.0} dB over the ceiling; limited");
            }
            if (format.Mono && mix.ChannelCount > 1) mix = Mono(mix);
            if (format.Kind is "wav" or "ogg" && format.SampleRate > 0 && mix.SampleRate != format.SampleRate) mix = Resampler.Resample(mix, format.SampleRate);
            if (format.Kind == "ogg")
            {
                OggWriter.Write(Path.Combine(folder, key + ".ogg"), mix, format.OggQuality);
                written.Add(key + ".ogg");
                continue;
            }
            if (format.Kind == "mp3")
            {
                Mp3Writer.Write(Path.Combine(folder, key + ".mp3"), mix, format.Mp3Kbps * 1000);
                written.Add(key + ".mp3");
                continue;
            }
            int clipped = WritePcm16(Path.Combine(folder, key + ".wav"), mix);
            if (clipped > 0)
                warnings.Add($"{key}.wav: {clipped} samples clipped after mixing {valid.Count} sounds");
            written.Add(key + ".wav");
        }
        written.Sort(StringComparer.OrdinalIgnoreCase);
        return written;
    }

    /// <summary>A lone source's first peak when it is later than the 5 ms rule allows (it is then written, not copied).</summary>
    private static double? LatePeakMs(IReadOnlyList<SampleGeneratingArgs> sources)
    {
        if (sources.Count != 1) return null;
        try { return SampleChecks.FirstPeakMs(AudioFile.Read(sources[0].Path)) is { } ms && ms > SampleChecks.MaxPeakDelayMs ? ms : null; }
        catch (Exception e) when (e is IOException or InvalidDataException or FormatException or NotSupportedException) { return null; }
    }

    /// <summary>Sums the sources at the highest sample rate among them, stereo if any is stereo.</summary>
    internal static AudioBuffer Mix(IReadOnlyList<SampleGeneratingArgs> sources)
    {
        if (sources.Any(s => Math.Abs(s.Panning) > 1e-12 || Math.Abs(s.PitchShift) > 1e-12 || s.UsesSoundFont))
            throw new NotSupportedException("Pan, pitch and SoundFonts are baked into HSAssist's own renders, not applied at export.");

        var clips = sources.Select(s => (Audio: AudioFile.Read(s.Path), Gain: (float)AudioVolume.ToAmplitude(s.Volume))).ToList();
        int rate = clips.Max(c => c.Audio.SampleRate);
        int channels = Math.Min(2, clips.Max(c => c.Audio.ChannelCount));
        var prepared = clips.Select(c =>
        {
            var audio = Resampler.Resample(c.Audio, rate);
            return (Audio: channels == 2 ? audio.ToStereo() : audio, c.Gain);
        }).ToList();

        int length = prepared.Max(c => c.Audio.Length);
        var output = AudioBuffer.Silence(rate, channels, length);
        foreach (var (audio, gain) in prepared)
            for (int ch = 0; ch < channels; ch++)
            {
                var source = audio.Channels[ch];
                var target = output.Channels[ch];
                for (int i = 0; i < source.Length; i++)
                    target[i] += source[i] * gain;
            }
        return output;
    }

    /// <summary>Both channels as one (their average).</summary>
    private static AudioBuffer Mono(AudioBuffer audio)
    {
        var mono = new float[audio.Length];
        foreach (var channel in audio.Channels)
            for (int i = 0; i < mono.Length; i++) mono[i] += channel[i] / audio.ChannelCount;
        return new AudioBuffer(audio.SampleRate, [mono]);
    }

    /// <summary>Writes 16-bit PCM and returns how many samples had to be clipped.</summary>
    internal static int WritePcm16(string path, AudioBuffer audio)
    {
        int clipped = 0;
        var bytes = new byte[audio.Length * audio.ChannelCount * 2];
        int at = 0;
        for (int i = 0; i < audio.Length; i++)
            for (int c = 0; c < audio.ChannelCount; c++)
            {
                float value = audio.Channels[c][i];
                if (value is > 1f or < -1f)
                {
                    clipped++;
                    value = Math.Clamp(value, -1f, 1f);
                }
                short pcm = (short)Math.Round(value * short.MaxValue);
                bytes[at++] = (byte)pcm;
                bytes[at++] = (byte)(pcm >> 8);
            }

        using var writer = new WaveFileWriter(path, new WaveFormat(audio.SampleRate, 16, audio.ChannelCount));
        writer.Write(bytes, 0, bytes.Length);
        return clipped;
    }
}
