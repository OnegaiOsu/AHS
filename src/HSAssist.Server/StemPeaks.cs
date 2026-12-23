using System.Diagnostics;
using HSAssist.Core.Audio;

namespace HSAssist.Server;

/// <summary>What <see cref="StemPeaks.Get"/> did: the peaks, whether they came from the cache, how long it took, and the file's size.</summary>
public sealed record PeaksResult(PeakPyramid Peaks, bool Cached, double Milliseconds, long Bytes);

/// <summary>
/// The waveform peaks of a song's audio ("song", "nodrums", "drums", "kit_snare"...), kept in the song's
/// folder of the shared stem cache (peaks\name.hspk): built once from the audio (decoded then), loaded
/// from the file after that without decoding anything. A file is made again when the audio it was made
/// from changed (its size or time). Call it off the UI thread.
/// </summary>
public static class StemPeaks
{
    private static readonly object Gate = new();

    public static string PathOf(ProjectSession p, string name) => Path.Combine(p.StemFolder, "peaks", name + ".hspk");

    /// <summary>What names the audio the peaks were made from: its file's size and time, else (the song) its length.</summary>
    private static long StampOf(ProjectSession p, string name)
    {
        long song = p.Mix.Length * 31L + p.Mix.SampleRate;
        long Of(string file) => new FileInfo(Path.Combine(p.StemFolder, file + ".flac")) is { Exists: true } i ? i.Length ^ i.LastWriteTimeUtc.Ticks : 0;
        return name switch { "song" => song, // (a song that is not at the stems' 44.1 kHz: a stamp of its own, the peaks saved before were lined up wrong)
            "nodrums" => song ^ Of("drums") ^ (p.Mix.SampleRate == 44100 ? 0 : 0x5241_5445),
            _ => Of(name) != 0 ? Of(name) : song };
    }

    public static PeaksResult Get(ProjectSession p, string name)
    {
        var clock = Stopwatch.StartNew();
        string path = PathOf(p, name);
        // One at a time: two lanes asking for the same stem build it once.
        lock (Gate)
        {
            long stamp = StampOf(p, name);
            if (PeakPyramid.TryLoad(path) is { } saved && saved.Stamp == stamp)
                return new PeaksResult(saved, true, clock.Elapsed.TotalMilliseconds, new FileInfo(path).Length);
            // The stems are read from their files in blocks (no whole copy of the audio is made); the song is in memory already.
            PeakPyramid FromStem(string stem, AudioBuffer? minuend = null) =>
                p.StemFile(stem) is { } file ? PeakPyramid.BuildFromFile(file.Path, file.Gain, minuend, stamp)
                : PeakPyramid.Build(stem == "drums" ? p.Drums : p.Kit[stem["kit_".Length..]], null, stamp);
            var peaks = name switch
            {
                "song" => PeakPyramid.Build(p.Mix, null, stamp),
                "nodrums" => p.StemFile("drums") is null || p.Mix.SampleRate != 44100 ? PeakPyramid.Build(p.Mix, p.Drums, stamp) : FromStem("drums", p.Mix),
                "drums" => FromStem("drums"),
                _ when name.StartsWith("kit_", StringComparison.Ordinal) && p.Kit.Names.Contains(name["kit_".Length..], StringComparer.OrdinalIgnoreCase) => FromStem(name),
                _ => throw new ArgumentException($"No audio '{name}'.", nameof(name)),
            };
            long bytes = 0;
            try { peaks.Save(path); bytes = new FileInfo(path).Length; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }       // not kept: built again next time
            return new PeaksResult(peaks, false, clock.Elapsed.TotalMilliseconds, bytes);
        }
    }
}
