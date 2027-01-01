using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using AHS.Core.Audio;
using AHS.Core.IO;
using AHS.Osu;

namespace AHS.Server.Playback;

/// <summary>
/// The float WAV files live playback reads (%LocalAppData%\AHS\live-cache): each song, stem and sample decoded
/// once at the output's rate, and a sample pitched or cut once per sound. Named by what they were made from, so a
/// changed source is a new file. The ones used longest ago go when the folder passes <see cref="CapBytes"/>.
/// </summary>
internal static class LiveAudioCache
{
    /// <summary>How big the folder may grow (a decoded song and its stems are about 0.7 GB, so several songs stay ready).</summary>
    public static long CapBytes { get; set; } = 6L << 30;

    private static string? _folder;
    public static string Folder { get => _folder ?? Path.Combine(AppSettings.Folder, "live-cache"); set => _folder = value; }

    // Files made or used since the program started: never deleted under it.
    private static readonly ConcurrentDictionary<string, byte> Used = new(StringComparer.OrdinalIgnoreCase);
    private static int _pruned;

    /// <summary>The song ("song", or "nodrums"), from the audio in memory.</summary>
    public static string Song(ProjectSession p, string name, int rate)
    {
        var (key, make) = p.SongAudio(name);
        return Made($"{key}|{rate}", () => AtRate(make(), rate));
    }

    /// <summary>A file at the output's rate, and a gain.</summary>
    public static string Decoded(string path, double gain, int rate) => Made($"{SourceKey(path)}|{rate}|{gain:R}", () =>
    {
        var audio = AtRate(AudioFile.Read(path), rate);
        if (Math.Abs(gain - 1) <= 1e-9) return audio;
        return new AudioBuffer(audio.SampleRate, [.. audio.Channels.Select(c => c.Select(x => (float)(x * gain)).ToArray())]);
    });

    /// <summary>A sample cut to its box and pitched as the export does it (the same filter, in the same order), at the output's rate.</summary>
    public static string Pitched(string path, SampleTrim? box, double pitch, int rate) =>
        Made(FormattableString.Invariant($"{SourceKey(path)}|{rate}|pitched|{pitch:R}|{box?.StartMs ?? 0:R}|{box?.EndMs ?? 0:R}{(box is { StartMs: > 0 } ? "|in" : "")}"),
             () => AtRate(SampleBouncer.Render(SampleBouncer.Trim(AudioFile.Read(path), new SampleTrim(box?.StartMs ?? 0, box?.EndMs ?? 0)), 0, pitch), rate));

    private static AudioBuffer AtRate(AudioBuffer audio, int rate) => audio.SampleRate == rate ? audio : Resampler.Resample(audio, rate);

    /// <summary>
    /// A project's copy of a sample is named by what is in it: its name is free again once it went, and the next sample there can have
    /// the same size and time. Songs, stems and rendered sounds, which are large or many, are not read for this.
    /// </summary>
    private static string SourceKey(string path)
    {
        if (string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), KeptSamples.Folder, StringComparison.OrdinalIgnoreCase)) return "sample|" + SampleBouncer.ContentOf(path);
        var info = new FileInfo(PackedSound.FileOf(path) ?? path);
        return $"{Path.GetFullPath(path).ToLowerInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
    }

    private static string Made(string key, Func<AudioBuffer> make)
    {
        string name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant() + ".wav";
        string file = Path.Combine(Folder, name);
        if (File.Exists(file)) { Touch(file); return file; }
        Directory.CreateDirectory(Folder);
        Used[name] = 0;
        // Two threads may make the same file (a tap while an arrangement is built): each writes its own, either will do.
        AtomicFile.Write(file, temp => AudioFile.WriteWav(temp, make().ToStereo()));
        PruneOnce();
        return file;
    }

    /// <summary>Marks a file used now (once a run). Only its access time moves: the host knows a file by its write time.</summary>
    private static void Touch(string file)
    {
        if (!Used.TryAdd(Path.GetFileName(file), 0)) return;
        try { File.SetLastAccessTimeUtc(file, DateTime.UtcNow); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* being read: it is in use anyway */ }
    }

    private static void PruneOnce()
    {
        if (Interlocked.Exchange(ref _pruned, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            // A while after the first new file, so opening a song is not slowed.
            await Task.Delay(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            try { Prune(Folder, CapBytes, Used.ContainsKey); }
            finally { Volatile.Write(ref _pruned, 0); }
        });
    }

    /// <summary>Deletes the files used longest ago until the folder is under the cap, but none in <paramref name="inUse"/>. Returns how many went.</summary>
    internal static int Prune(string folder, long cap, Func<string, bool> inUse)
    {
        int deleted = 0;
        try
        {
            var files = new DirectoryInfo(folder).EnumerateFiles().ToList();
            long total = files.Sum(f => f.Length);       // each length is read here: a deleted file has none
            // What a crash left half written, after a day.
            foreach (var f in files.Where(f => f.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && DateTime.UtcNow - f.LastWriteTimeUtc > TimeSpan.FromDays(1)))
                if (Delete(f)) { total -= f.Length; deleted++; }
            foreach (var f in files.Where(f => f.Extension.Equals(".wav", StringComparison.OrdinalIgnoreCase) && !inUse(f.Name))
                         .OrderBy(f => f.LastAccessTimeUtc > f.LastWriteTimeUtc ? f.LastAccessTimeUtc : f.LastWriteTimeUtc))
            {
                if (total <= cap) break;
                if (Delete(f)) { total -= f.Length; deleted++; }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* another time */ }
        return deleted;
    }

    private static bool Delete(FileInfo f)
    {
        try { File.Delete(f.FullName); return true; }      // not f.Delete(): it forgets the length counted off afterwards
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private static readonly ConcurrentDictionary<(string File, int Start, int End), (double? PeakMs, int Rate, int FadeIn)> Starts = new();

    /// <summary>
    /// How many frames the export cuts from the front of a sound whose first peak comes too late (0: it does not):
    /// see <see cref="SampleChecks.TrimToPeak"/>. For a decoded file's part from <paramref name="start"/> to <paramref name="end"/> (0: its end),
    /// played <paramref name="step"/> times as fast.
    /// </summary>
    public static int LateCut(string decoded, int start, int end, double step = 1) =>
        StartOf(decoded, start, end) is { PeakMs: { } ms } sound ? SampleChecks.LateCut(ms / step, sound.Rate * step) : 0;

    /// <summary>How many frames such a part fades in over: none when it begins with the file (<see cref="CutFade"/>).</summary>
    public static int FadeIn(string decoded, int start, int end) => start > 0 ? StartOf(decoded, start, end).FadeIn : 0;

    private static (double? PeakMs, int Rate, int FadeIn) StartOf(string decoded, int start, int end) => Starts.GetOrAdd((decoded, start, end), static key =>
    {
        var audio = AudioFile.Read(key.File);
        int from = Math.Clamp(key.Start, 0, audio.Length), to = key.End > 0 ? Math.Clamp(key.End, from, audio.Length) : audio.Length;
        var part = new AudioBuffer(audio.SampleRate, [.. audio.Channels.Select(c => c[from..to])]);
        int fade = from > 0 && from < to ? CutFade.In([.. part.Channels], 0, to - from, audio.SampleRate) : 0;
        // The export looks for the peak in what is cut and faded.
        foreach (var data in part.Channels) for (int i = 0; i < fade; i++) data[i] *= (float)i / fade;
        return (SampleChecks.FirstPeakMs(part), audio.SampleRate, fade);
    });
}
