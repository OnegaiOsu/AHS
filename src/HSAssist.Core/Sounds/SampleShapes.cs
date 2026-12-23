using System.Collections.Concurrent;
using System.Text.Json;
using HSAssist.Core.Audio;
using HSAssist.Core.Refinement;
using NAudio.Wave;

namespace HSAssist.Core.Sounds;

/// <summary>A library one-shot and its sound described like a song's clips.</summary>
public sealed record SampleShape(string Path, double Seconds, float[] Shape);

/// <summary>
/// Ranks a sample library against a sound group: every one-shot (WAV up to <c>maxSeconds</c>; longer
/// files are loops or long hits) is described exactly as the song's clips are, and the samples closest
/// to the group's most typical clip come first. Descriptions are cached by path, size and date, so
/// only new or changed files are read again.
/// </summary>
public static class SampleShapes
{
    private const double LeadIn = 0.1;     // silence put before the sample, so "before the attack" is defined

    /// <summary>Length of a WAV from its header alone, or null when it cannot be read.</summary>
    public static double? WavSeconds(string path)
    {
        try
        {
            using var reader = new WaveFileReader(path);
            return reader.TotalTime.TotalSeconds;
        }
        catch (Exception e) when (e is IOException or FormatException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The sample's description, taken at its attack (first point within 26 dB of its peak).</summary>
    public static float[] Describe(AudioBuffer sample, ShapeSettings? settings = null)
    {
        var mono = sample.ToMono();
        float peak = 0;
        foreach (float v in mono) peak = Math.Max(peak, Math.Abs(v));
        int attack = 0;
        while (attack < mono.Length && Math.Abs(mono[attack]) < 0.05f * peak) attack++;
        int lead = (int)(LeadIn * sample.SampleRate);
        var padded = new float[lead + mono.Length + sample.SampleRate / 4];
        Array.Copy(mono, 0, padded, lead, mono.Length);
        var mel = MelFeatures.Compute(new AudioBuffer(sample.SampleRate, [padded]));
        return ClipExtractor.Shape(mel, (double)(lead + attack) / sample.SampleRate, settings);
    }

    /// <summary>
    /// Describes every WAV one-shot under the given files, reading only what the cache does not have.
    /// </summary>
    public static List<SampleShape> Index(IEnumerable<string> files, double maxSeconds = 1.0, string? cachePath = null,
                                          IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var cache = LoadCache(cachePath);
        var wavs = files.Where(f => f.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)).ToList();
        var result = new ConcurrentBag<SampleShape>();
        var fresh = new ConcurrentDictionary<string, CacheEntry>();
        int done = 0;
        Parallel.ForEach(wavs, new ParallelOptions { CancellationToken = cancellationToken }, file =>
        {
            var info = new FileInfo(file);
            string key = $"{file}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{new ShapeSettings()}";
            // Described again when a longer limit now includes a sample the cache skipped.
            if (!cache.TryGetValue(key, out var entry) || (entry.Shape is null && entry.Seconds > 0 && entry.Seconds <= maxSeconds))
            {
                double? seconds = WavSeconds(file);
                float[]? shape = null;
                if (seconds is { } s && s <= maxSeconds)
                {
                    try { shape = Describe(AudioFile.Read(file)); }
                    catch (Exception e) when (e is IOException or FormatException or InvalidDataException or ArgumentException) { }
                }
                entry = new CacheEntry(seconds ?? -1, shape);
            }
            fresh[key] = entry;
            if (entry.Shape is not null && entry.Seconds <= maxSeconds) result.Add(new SampleShape(file, entry.Seconds, entry.Shape));
            int n = Interlocked.Increment(ref done);
            if (n % 64 == 0) progress?.Report((double)n / wavs.Count);
        });
        if (cachePath is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(cachePath))!);
            HSAssist.Core.IO.AtomicFile.WriteAllText(cachePath, JsonSerializer.Serialize(fresh));
        }
        progress?.Report(1);
        return result.OrderBy(s => s.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The <paramref name="count"/> samples whose description is closest to <paramref name="target"/>.</summary>
    public static List<(SampleShape Sample, float Distance)> Rank(float[] target, IEnumerable<SampleShape> library, int count = 20) =>
        library.Where(s => s.Shape.Length == target.Length)
            .Select(s => (Sample: s, Distance: ClipExtractor.Distance(target, s.Shape)))
            .OrderBy(x => x.Distance).Take(count).ToList();

    private sealed record CacheEntry(double Seconds, float[]? Shape);

    private static Dictionary<string, CacheEntry> LoadCache(string? path)
    {
        if (path is null || !File.Exists(path)) return [];
        try { return JsonSerializer.Deserialize<Dictionary<string, CacheEntry>>(File.ReadAllText(path)) ?? []; }
        catch (JsonException) { return []; }
    }
}
