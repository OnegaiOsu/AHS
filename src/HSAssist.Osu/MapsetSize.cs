using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using HSAssist.Core.IO;

namespace HSAssist.Osu;

/// <summary>
/// What a mapset takes of the size osu! allows. osu! measures the packed .osz that is uploaded, not the folder: a WAV
/// shrinks a lot in it, an OGG a little and an MP3 or a picture not at all.
/// </summary>
/// <param name="Song">The files the difficulties play as their song.</param>
/// <param name="Background">Their background pictures.</param>
/// <param name="Hitsounds">Every other sound.</param>
/// <param name="Other">The rest: the difficulties themselves, video, storyboard, pictures of a skin.</param>
/// <param name="LengthMs">Where the last object of any difficulty ends.</param>
public sealed record MapsetSize(long Song, long Background, long Hitsounds, long Other, double LengthMs)
{
    /// <summary>osu!'s rule: 5 MB, 10 MB more for every minute up to the end of the last object (its server counts 166,667 bytes a second), and 100 MB at most.</summary>
    public const long Start = 5 * 1024 * 1024, PerSecond = 166_667, Most = 100 * 1024 * 1024;

    public static long LimitFor(double lengthMs) => Math.Min(Most, Start + (long)(Math.Max(0, lengthMs) / 1000 * PerSecond));

    /// <summary>Of <see cref="Hitsounds"/>, those for hits and sliders that no difficulty and no storyboard plays: an earlier export's, for example.</summary>
    public long Unplayed { get; init; }

    public long Total => Song + Background + Hitsounds + Other;
    public long Limit => LimitFor(LengthMs);
    /// <summary>What is too much for osu! (0: it fits).</summary>
    public long Over => Math.Max(0, Total - Limit);

    /// <summary>About the size with a dry run's sounds in another format or cut at other lengths.</summary>
    public MapsetSize With(IReadOnlyList<ExportedSound> sounds, SampleFormat was, SampleFormat then, IReadOnlyDictionary<string, double> limits) =>
        this with { Hitsounds = Math.Max(0, Hitsounds + sounds.Sum(s => s.With(was, then, limits) - s.Packed)) };

    /// <summary>The size of a mapset's files packed, as they are or as a write leaves them.</summary>
    /// <param name="mapset">The mapset's folder.</param>
    /// <param name="files">What the write does to them (null: as they are).</param>
    public static MapsetSize Of(string mapset, IEnumerable<PlannedFile>? files = null)
    {
        var all = Directory.EnumerateFiles(mapset, "*", SearchOption.AllDirectories).ToDictionary(path => Path.GetRelativePath(mapset, path), StringComparer.OrdinalIgnoreCase);
        foreach (var file in files ?? [])
            if (file.Action != "remove" && file.Source is { } source) all[file.Name] = source; else all.Remove(file.Name);
        var maps = all.Where(f => Path.GetExtension(f.Key).Equals(".osu", StringComparison.OrdinalIgnoreCase)).Select(f => Maps.Get(f.Value)).ToList();
        var songs = maps.Select(m => m.Song).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pictures = maps.SelectMany(m => m.Pictures).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var uses = all.Where(f => Path.GetExtension(f.Key).ToLowerInvariant() is ".osu" or ".osb" && !f.Key.Contains(Path.DirectorySeparatorChar)).Select(f => SampleUse.Files.Get(f.Value)).ToList();
        // By what it is: the song, a background, another sound, the rest.
        var sizes = new long[4];
        long unplayed = 0;
        Parallel.ForEach(all, new ParallelOptions { MaxDegreeOfParallelism = SampleWriter.Workers }, file =>
        {
            int kind = songs.Contains(file.Key) ? 0 : pictures.Contains(file.Key) ? 1 : OsuFiles.SampleFormats.Contains(Path.GetExtension(file.Key).ToLowerInvariant()) ? 2 : 3;
            long packed = Packed(file.Value, file.Key);
            Interlocked.Add(ref sizes[kind], packed);
            if (kind == 2 && SampleUse.ForHits.IsMatch(file.Key) && !uses.Any(u => u.Uses(file.Key))) Interlocked.Add(ref unplayed, packed);
        });
        return new(sizes[0], sizes[1], sizes[2], sizes[3], maps.Count == 0 ? 0 : maps.Max(m => m.EndMs)) { Unplayed = unplayed };
    }

    // ---- One file ------------------------------------------------------------------------------

    /// <summary>Videos are counted as they are: they are large, and packing takes next to nothing off them.</summary>
    private static readonly HashSet<string> Videos = new([".mp4", ".m4v", ".avi", ".flv", ".mpg", ".mpeg", ".wmv", ".mov", ".mkv", ".webm"], StringComparer.OrdinalIgnoreCase);
    /// <summary>What a .osz holds about each file, beside its name (which is in it twice).</summary>
    private const int Entry = 92;
    private const int Remembered = 20_000;
    private static readonly ConcurrentDictionary<string, (long Length, DateTime Time, long Packed)> Known = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What a file takes in a .osz under a name. Worked out once for each file until it changes.</summary>
    internal static long Packed(string path, string name)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return 0;
        long around = Entry + 2 * System.Text.Encoding.UTF8.GetByteCount(name);
        if (info.Length == 0 || Videos.Contains(info.Extension)) return info.Length + around;
        if (Known.TryGetValue(path, out var known) && known.Length == info.Length && known.Time == info.LastWriteTimeUtc) return known.Packed + around;
        long packed;
        try { packed = Math.Min(info.Length, Deflated(path)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return info.Length + around; }      // in use: counted as it is, and looked at again next time
        if (Known.Count >= Remembered) Known.Clear();
        Known[path] = (info.Length, info.LastWriteTimeUtc, packed);
        return packed + around;
    }

    private static long Deflated(string path)
    {
        var count = new Count();
        using (var from = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan))
        using (var pack = new DeflateStream(count, CompressionLevel.Optimal, leaveOpen: true)) from.CopyTo(pack);
        return count.Bytes;
    }

    /// <summary>Only counts what is written to it.</summary>
    private sealed class Count : Stream
    {
        public long Bytes { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Bytes;
        public override long Position { get => Bytes; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Bytes += count;
        public override void Write(ReadOnlySpan<byte> buffer) => Bytes += buffer.Length;
    }

    // ---- One difficulty ------------------------------------------------------------------------

    /// <summary>What a difficulty says of the files around it, and where its last object ends.</summary>
    private sealed record Map(string? Song, IReadOnlyList<string> Pictures, double EndMs);

    private static readonly FileCache<Map> Maps = new(Read, keep: 64);

    private static Map Read(string path)
    {
        string text = File.ReadAllText(path), section = "";
        string? song = null;
        var pictures = new List<string>();
        double end = 0;
        // Paths in a .osu may have either slash, and quotes around them.
        static string Name(string said) => said.Trim().Trim('"').Replace('/', Path.DirectorySeparatorChar);
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith('[')) section = line;
            else if (section == "[General]" && line.StartsWith("AudioFilename", StringComparison.Ordinal) && line.IndexOf(':') is > 0 and var colon) song = Name(line[(colon + 1)..]);
            else if (section == "[Events]" && (line.StartsWith("0,", StringComparison.Ordinal) || line.StartsWith("Background,", StringComparison.Ordinal)) && line.Split(',') is { Length: > 2 } picture) pictures.Add(Name(picture[2]));
            else if (section == "[HitObjects]" && line.Split(',') is { Length: > 3 } o && double.TryParse(o[2], CultureInfo.InvariantCulture, out double start)) end = Math.Max(end, start);
        }
        // How long its last slider or spinner takes. A file that cannot be decoded counts to the start of it.
        if (OsuFiles.Decode(text).Beatmap is { HitObjects.Count: > 0 } map) end = map.HitObjects.Select(o => o.EndTime).Where(double.IsFinite).Append(end).Max();
        return new(song, pictures, end);
    }
}
