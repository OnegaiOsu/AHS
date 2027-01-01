using AHS.Core.Audio;

namespace AHS.Osu;

/// <summary>The rendered sounds of a project (its osu\bounce folder): which of them are asked for, and removing the others.</summary>
public static class RenderCache
{
    [ThreadStatic] private static HashSet<string>? _asked;

    /// <summary>Every place that names a rendered sound passes the name through here.</summary>
    public static string Ask(string path) { _asked?.Add(path); return path; }

    /// <summary>The rendered sounds named while <paramref name="work"/> runs, on this thread.</summary>
    public static HashSet<string> AskedBy(Action work)
    {
        var before = _asked;
        var mine = _asked = new(StringComparer.OrdinalIgnoreCase);
        try { work(); return mine; }
        finally { _asked = before; }
    }

    /// <summary>
    /// Deletes the rendered sounds nobody asked for, with the marks beside them. Files written after <paramref name="before"/>
    /// and the small answers kept in text files stay. Returns how many sounds went, and their size.
    /// </summary>
    public static (int Count, long Bytes) RemoveUnused(string folder, IReadOnlySet<string> asked, DateTime before)
    {
        int count = 0; long bytes = 0;
        foreach (string part in new[] { folder, Path.Combine(folder, "notes") }.Where(Directory.Exists))
            foreach (var file in new DirectoryInfo(part).GetFiles())
            {
                // What was being written when the computer went off, or the app was ended.
                if (file.Extension == ".tmp" && file.LastWriteTimeUtc < before.ToUniversalTime().AddDays(-1))
                    try { bytes += file.Length; file.Delete(); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                string sound = file.Extension is ".same" or ".apart" or ".broken" ? file.FullName[..^file.Extension.Length] : PackedSound.NameOf(file.FullName);
                if (Path.GetExtension(sound) != ".wav" || asked.Contains(sound) || file.LastWriteTimeUtc >= before.ToUniversalTime()) continue;
                long size = file.Length;
                try { file.Delete(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                if (file.Extension is ".wav" or ".flac") { count++; bytes += size; }
            }
        return (count, bytes);
    }

    /// <summary>
    /// Deletes a rendered sound that turned out to be damaged, and the others written around the same time that are (the computer went
    /// off meanwhile), so that all of them are rendered again. False: it is none of the project's rendered sounds, or it stays.
    /// </summary>
    public static bool RemoveDamaged(string folder, string sound)
    {
        if (!Path.GetFullPath(sound).StartsWith(Path.GetFullPath(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || PackedSound.FileOf(sound) is not { } damaged) return false;
        var time = File.GetLastWriteTimeUtc(damaged);
        var around = new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories)
            .Where(f => f.Extension is ".wav" or ".flac" && (f.LastWriteTimeUtc - time).Duration() < TimeSpan.FromMinutes(5)).Select(f => PackedSound.NameOf(f.FullName));
        try
        {
            Parallel.ForEach(around.Append(sound).Distinct(StringComparer.OrdinalIgnoreCase), new ParallelOptions { MaxDegreeOfParallelism = SampleWriter.Workers }, name =>
            {
                try { AudioFile.Read(name); }
                catch (InvalidDataException) { PackedSound.Delete(name); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* in use, or gone meanwhile */ }
            });
        }
        catch (AggregateException e) when (e.InnerExceptions.All(x => x is IOException or UnauthorizedAccessException)) { /* one that can't be deleted now */ }
        return !PackedSound.Exists(sound);
    }
}
