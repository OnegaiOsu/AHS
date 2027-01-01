using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AHS.Core.Audio;
using AHS.Core.IO;

namespace AHS.Osu;

/// <summary>A lane's sample box: where the sample starts and ends (ms in the file; 0 = its own end) and its gain.</summary>
public sealed record SampleTrim(double StartMs = 0, double EndMs = 0, double GainDb = 0)
{
    public bool Neutral => StartMs <= 0 && EndMs <= 0 && Math.Abs(GainDb) < 1e-9;
}

/// <summary>
/// Bakes pan and pitch into a sample file, once per distinct sound (the bounce engine, E1/E2).
/// Files are named by a hash of what made them (what is in the source file, pan, pitch), so an
/// unchanged sound is never rendered twice, wherever its project is, and a changed source renders
/// anew. A neutral sound is the source file itself.
/// </summary>
public static class SampleBouncer
{
    /// <summary>The rendered sounds' folder in the project's osu! work folder.</summary>
    public const string Folder = "bounce";
    private const int Version = 3;     // 2: sounds over full scale stay whole. 3: named by what is in the source, not by its place

    private static readonly ConcurrentDictionary<string, (FileStamp File, DateTime Made, string Hash)> Contents = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// What stands for a source file in the name of a sound made from it. One among the rendered sounds (<paramref name="cacheFolder"/>)
    /// is named by all that is in it, there or not: its name there. Any other: what is in it (<see cref="ContentOf(string)"/>).
    /// </summary>
    public static string ContentOf(string source, string cacheFolder)
    {
        string full = Path.GetFullPath(source), cache = Path.GetFullPath(cacheFolder).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        return full.StartsWith(cache, StringComparison.OrdinalIgnoreCase) ? "made:" + full[cache.Length..].ToLowerInvariant() : ContentOf(full);
    }

    /// <summary>
    /// What stands for a sample in the name of what is made from it: the SHA-256 of the file. It is read once, and again when it changed.
    /// The app writing it counts as well: another sample under its name can have its size and time.
    /// </summary>
    public static string ContentOf(string sample)
    {
        string full = Path.GetFullPath(sample);
        var file = FileStamp.Of(full, AtomicFile.Version(full));
        if (file.Length < 0) return "gone:" + full.ToLowerInvariant();
        var made = File.GetCreationTimeUtc(full);
        if (Contents.TryGetValue(full, out var known) && known.File == file && known.Made == made) return known.Hash;
        try
        {
            using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            string hash = Convert.ToHexString(SHA256.HashData(stream));
            Contents[full] = (file, made, hash);
            return hash;
        }
        // Held by another program: rendering it says so.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return $"{full.ToLowerInvariant()}|{file.Length}|{file.Ticks}"; }
    }

    /// <summary>
    /// The file that plays <paramref name="source"/> at this pan and pitch (not rendered yet).
    /// <paramref name="chainKey"/> names the lane's plug-in chain and its state (null: no plug-ins).
    /// </summary>
    public static string PathFor(string source, double pan, double pitch, string cacheFolder, SampleTrim? trim = null, string? chainKey = null)
    {
        trim ??= new SampleTrim();
        if (Math.Abs(pan) < 1e-9 && Math.Abs(pitch) < 1e-9 && trim.Neutral && chainKey is null) return source;
        string key = string.Join('|', Version, ContentOf(source, cacheFolder),
            pan.ToString("R", CultureInfo.InvariantCulture), pitch.ToString("R", CultureInfo.InvariantCulture),
            trim.StartMs.ToString("R", CultureInfo.InvariantCulture), trim.EndMs.ToString("R", CultureInfo.InvariantCulture),
            trim.GainDb.ToString("R", CultureInfo.InvariantCulture)) + (trim.StartMs > 0 ? "|in" : "") + (Math.Abs(pan) < 1e-9 ? "" : "|power") + (chainKey is null ? "" : "|" + chainKey);
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant();
        string label = string.Concat(Path.GetFileNameWithoutExtension(source).Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').Take(24));
        return RenderCache.Ask(Path.Combine(cacheFolder, $"{label}-p{pan.ToString("0.##", CultureInfo.InvariantCulture)}-t{pitch.ToString("0.##", CultureInfo.InvariantCulture)}{(chainKey is null ? "" : "-fx")}-{hash}.wav"));
    }

    /// <summary>Renders the sound if its file is not in the cache yet, and returns the file.</summary>
    public static string Bounce(string source, double pan, double pitch, string cacheFolder, SampleTrim? trim = null) =>
        Bounce(source, pan, pitch, cacheFolder, trim, null, null, null);

    /// <summary>
    /// Renders the sound if its file is not in the cache yet: the sample box, then pitch, then the
    /// lane's plug-in chain (<paramref name="chain"/>), then pan, as a sampler feeding the lane's devices and its panner
    /// would play it, then the devices of the group and Main it goes into (<paramref name="bus"/>). <paramref name="chainKey"/>
    /// names both chains.
    /// </summary>
    public static string Bounce(string source, double pan, double pitch, string cacheFolder, SampleTrim? trim,
                                string? chainKey, Func<AudioBuffer, AudioBuffer>? chain, Func<AudioBuffer, AudioBuffer>? bus = null)
    {
        if (chain is null && bus is null) chainKey = null;
        string path = PathFor(source, pan, pitch, cacheFolder, trim, chainKey);
        if (path == source || PackedSound.Exists(path) || !PackedSound.Exists(source)) return path;
        Directory.CreateDirectory(cacheFolder);
        var audio = Render(Trim(AudioFile.Read(source), trim ?? new SampleTrim()), 0, pitch);
        if (chain is not null) audio = chain(audio);
        audio = Render(audio, pan, 0);
        if (bus is not null) audio = bus(audio);
        Save(path, audio);
        return path;
    }

    /// <summary>
    /// Writes a sound for the cache, packed if FLAC can hold it and else as float WAV: a sound over full scale stays whole until
    /// the export has its volume (it writes 16-bit files; osu! never gets this one).
    /// </summary>
    public static void Save(string path, AudioBuffer audio)
    {
        if (!PackedSound.Write(path, audio)) AtomicFile.Write(path, temp => AudioFile.WriteWav(temp, audio));
    }

    /// <summary>The sample box: cut to start and end (a short fade where the start cuts the sound, <see cref="CutFade"/>, and one of 2 ms where the end does) and the gain applied.</summary>
    public static AudioBuffer Trim(AudioBuffer audio, SampleTrim trim)
    {
        if (trim.Neutral) return audio;
        int from = Math.Clamp((int)Math.Round(trim.StartMs / 1000 * audio.SampleRate), 0, Math.Max(0, audio.Length - 1));
        int to = trim.EndMs > 0 ? Math.Clamp((int)Math.Round(trim.EndMs / 1000 * audio.SampleRate), from + 1, audio.Length) : audio.Length;
        float gain = (float)Math.Pow(10, trim.GainDb / 20);
        int fade = trim.EndMs > 0 ? Math.Min(to - from, audio.SampleRate / 500) : 0;
        int fadeIn = from > 0 ? CutFade.In([.. audio.Channels], from, to, audio.SampleRate) : 0;
        var channels = audio.Channels.Select(c =>
        {
            var part = new float[to - from];
            for (int i = 0; i < part.Length; i++) part[i] = c[from + i] * gain;
            for (int i = 0; i < fadeIn; i++) part[i] *= (float)i / fadeIn;
            for (int i = 0; i < fade; i++) part[part.Length - 1 - i] *= (float)i / fade;
            return part;
        }).ToArray();
        return new AudioBuffer(audio.SampleRate, channels);
    }

    /// <summary>
    /// Pitch by playing the sample faster or slower (a one-shot gets shorter when higher, as in a
    /// sampler), then pan (<see cref="PanLaw"/>).
    /// </summary>
    public static AudioBuffer Render(AudioBuffer audio, double pan, double pitch)
    {
        if (Math.Abs(pitch) > 1e-9)
        {
            double ratio = Math.Pow(2, pitch / 12);
            int rate = audio.SampleRate;
            // Resampling to rate / ratio and reading it back at rate plays it ratio times faster.
            int target = Math.Max(1000, (int)Math.Round(rate / ratio));
            audio = new AudioBuffer(rate, Resampler.Resample(audio, target).Channels);
        }
        if (Math.Abs(pan) > 1e-9)
        {
            var stereo = audio.ToStereo();
            var (left, right) = PanLaw.Gains(pan);
            var l = stereo.Channels[0].Select(x => x * left).ToArray();
            var r = stereo.Channels[1].Select(x => x * right).ToArray();
            audio = new AudioBuffer(stereo.SampleRate, [l, r]);
        }
        return audio;
    }
}
