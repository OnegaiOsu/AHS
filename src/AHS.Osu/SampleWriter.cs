using AHS.Core.Audio;
using AHS.Core.Effects;
using AHS.Core.IO;
using Mapping_Tools.Core.HitsoundStuff;
using NAudio.Wave;

namespace AHS.Osu;

/// <summary>A hitsound file whose sounds went over the ceiling together, or its one alone, and were held down by its limiter.</summary>
/// <param name="Key">Its name without the ending.</param>
/// <param name="Db">By how much at most.</param>
public sealed record LimitedFile(string Key, double Db);

/// <summary>
/// Writes one file per schema entry (such as <c>drum-hitnormal2</c>): a lone unchanged 16-bit WAV or OGG is
/// copied as it is, anything else is decoded, scaled, summed and written as 16-bit WAV. This is
/// what Mapping Tools' sample export does, minus float WAV (untested in osu!) and plus a check
/// that a copied file is a format osu! plays.
/// </summary>
internal static class SampleWriter
{
    private static readonly string[] OsuFormats = [".wav", ".ogg", ".mp3"];

    /// <summary>
    /// Writes the entries' files, several at a time (mixing and encoding a packed export's hundreds of files is most of a dry run),
    /// and returns their names, sorted. Warnings come in the entries' order.
    /// </summary>
    /// <param name="limited">Gets the files whose sounds went over the ceiling and were held down.</param>
    /// <param name="sounds">Where the entries' sources are read from (null: only for these files).</param>
    public static IReadOnlyList<string> WriteSchema(IEnumerable<KeyValuePair<string, List<SampleGeneratingArgs>>> schema, string folder,
        SampleGeneratingArgsComparer comparer, List<string> warnings, IReadOnlyList<ISampleEffect>? effects = null, bool trimLatePeaks = false,
        SampleFormat? format = null, string? renderFolder = null, ExportProgress? progress = null, List<LimitedFile>? limited = null, DecodedSounds? sounds = null, CancellationToken cancel = default)
    {
        format ??= SampleFormat.Default;
        sounds ??= new();
        effects = [.. (effects ?? []).Where(e => !e.Neutral)];
        var entries = schema.ToList();
        var results = new (string? Name, List<string> Warnings, double LimitedDb)[entries.Count];
        progress?.Begin(ExportStage.Mixing, entries.Count);
        // An effect keeps state while it runs, so with any of those the files are made one after another.
        try
        {
            Parallel.For(0, entries.Count, new ParallelOptions { MaxDegreeOfParallelism = effects.Count > 0 ? 1 : Workers, CancellationToken = cancel }, i =>
            {
                results[i] = WriteEntry(entries[i].Key, entries[i].Value, folder, comparer, effects, trimLatePeaks, format, renderFolder, sounds);
                progress?.Step();
            });
        }
        catch (AggregateException e) when (e.InnerException is not null)
        {
            // What went wrong with the file, as the message the user gets, not "one or more errors".
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
        }
        warnings.AddRange(results.SelectMany(r => r.Warnings));
        limited?.AddRange(results.Zip(entries, (r, e) => new LimitedFile(e.Key, r.LimitedDb)).Where(l => l.Db > 0));
        var written = results.Select(r => r.Name).OfType<string>().ToList();
        written.Sort(StringComparer.OrdinalIgnoreCase);
        return written;
    }

    /// <summary>One core stays free for the app and what it plays.</summary>
    internal static int Workers => Math.Max(1, Environment.ProcessorCount - 1);

    /// <summary>One entry's file (no name: none of its sources exists), what the user should know about it, and how far it was held down.</summary>
    private static (string? Name, List<string> Warnings, double LimitedDb) WriteEntry(string key, List<SampleGeneratingArgs> sources, string folder, SampleGeneratingArgsComparer comparer,
        IReadOnlyList<ISampleEffect> effects, bool trimLatePeaks, SampleFormat format, string? renderFolder, DecodedSounds sounds)
    {
        var warnings = new List<string>();
        var valid = sources.Where(s => !string.IsNullOrWhiteSpace(s.Path) && PackedSound.Exists(s.Path))
                           .Distinct(comparer).ToList();
        if (valid.Count == 0)
            return (null, warnings, 0);

        if (!MapsetName.IsPlain(key)) throw new InvalidDataException($"\"{key}\" is not a name for a sample file.");
        // A file of the same name in another format would shadow or confuse the new one.
        foreach (string extension in OsuFormats)
            File.Delete(Path.Combine(folder, key + extension));

        double? late = trimLatePeaks ? LatePeakMs(valid, sounds) : null;
        if (valid.Count == 1 && effects.Count == 0 && late is null && format.Untouched && valid[0].CanCopyPaste && AsItIs(valid[0].Path, renderFolder))
        {
            string name = key + valid[0].GetExtension().ToLowerInvariant();
            AtomicFile.Copy(valid[0].Path, Path.Combine(folder, name), overwrite: true);
            return (name, warnings, 0);
        }

        double limitedDb = 0;
        var mix = Mix(valid, sounds, file => warnings.Add($"{Path.GetFileName(file)} is broken in places. Those are silent."));
        foreach (var effect in effects)
            mix = effect.Process(mix);
        // Fixed quietly: the tick box asked for it.
        if (trimLatePeaks && SampleChecks.FirstPeakMs(mix) is { } peakMs && peakMs > SampleChecks.MaxPeakDelayMs)
            mix = SampleChecks.TrimToPeak(mix);
        // The channels and the rate it is written with come first: they change the peaks.
        bool ogg = format.Kind == "ogg";
        if (format.Mono && mix.ChannelCount > 1) mix = Mono(mix);
        if (format.Kind is "wav" or "ogg" && format.SampleRate > 0 && mix.SampleRate != format.SampleRate) mix = Resampler.Resample(mix, format.SampleRate);
        if (ogg) mix = OggWriter.Prepare(mix);
        // A file that sums several sounds, or one over full scale (turned up above 0 dB, a loud plug-in, panned to one side),
        // is limited (at -0.3 dBFS) instead of clipping in osu!. An OGG always is, and lower: decoding it goes over the peaks.
        bool loud = valid.Count > 1 || valid[0].Volume > 1 || mix.Channels.Any(c => c.Any(x => x is > 1 or < -1));
        if (loud || ogg)
        {
            var settings = new Effects.LimiterSettings();
            double room = ogg ? settings.CeilingDb - OggWriter.PeakDb : 0;
            var limiter = new Effects.Limiter(settings with { CeilingDb = settings.CeilingDb - room });
            mix = limiter.Process(mix);
            // The room every OGG leaves is not the sounds' fault: what they were too loud by is told.
            if (loud && limiter.LastReductionDb - room > 0.05) limitedDb = limiter.LastReductionDb - room;
        }
        if (ogg)
        {
            OggWriter.Write(Path.Combine(folder, key + ".ogg"), mix, format.OggQuality);
            return (key + ".ogg", warnings, limitedDb);
        }
        int clipped = WritePcm16(Path.Combine(folder, key + ".wav"), mix);
        if (clipped > 0)
            warnings.Add($"{key}.wav: {clipped} samples clipped after mixing {valid.Count} sounds");
        return (key + ".wav", warnings, limitedDb);
    }

    /// <summary>
    /// Whether a source can go into a mapset as it is: a file of the user's that is a plain 16-bit WAV or an OGG under its
    /// own name, in mono or stereo. An MP3 can't: the ranking criteria want .wav or .ogg, and osu! would play the silence encoders put in front.
    /// </summary>
    internal static bool AsItIs(string path, string? renderFolder) => !Rendered(path, renderFolder)
        && (Path.GetExtension(path).ToLowerInvariant(), SoundHeader.Of(path)) is (".wav", { Kind: SoundKind.Wav, Bits: 16, Channels: <= 2 }) or (".ogg", { Kind: SoundKind.Ogg, At: 0, Channels: <= 2 });

    private static bool Rendered(string path, string? folder) =>
        folder is not null && Path.GetFullPath(path).StartsWith(Path.GetFullPath(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>A lone source's first peak when it is later than the 5 ms rule allows (it is then written, not copied).</summary>
    private static double? LatePeakMs(IReadOnlyList<SampleGeneratingArgs> sources, DecodedSounds sounds)
    {
        if (sources.Count != 1) return null;
        try { return SampleChecks.FirstPeakMs(sounds.Read(sources[0].Path)) is { } ms && ms > SampleChecks.MaxPeakDelayMs ? ms : null; }
        catch (Exception e) when (e is IOException or InvalidDataException or FormatException or NotSupportedException) { return null; }
    }

    /// <summary>Sums the sources at the highest sample rate among them, stereo if any is stereo.</summary>
    /// <param name="broken">Told which files have something in them that is no sound (<see cref="BrokenSound"/>): it is silent.</param>
    internal static AudioBuffer Mix(IReadOnlyList<SampleGeneratingArgs> sources, DecodedSounds sounds, Action<string>? broken = null)
    {
        if (sources.Any(s => Math.Abs(s.Panning) > 1e-12 || Math.Abs(s.PitchShift) > 1e-12 || s.UsesSoundFont))
            throw new NotSupportedException("Pan, pitch and SoundFonts are baked into AHS's own renders, not applied at export.");

        AudioBuffer Whole(string path)
        {
            var audio = sounds.Read(path);
            if (BrokenSound.Silenced(audio.Channels) is not { } silenced) return audio;
            broken?.Invoke(path);
            return new AudioBuffer(audio.SampleRate, silenced);
        }
        var clips = sources.Select(s => (Audio: Whole(s.Path), Gain: (float)s.Volume)).ToList();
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
                if (float.IsNaN(value)) value = 0;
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
