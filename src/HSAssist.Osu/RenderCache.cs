namespace HSAssist.Osu;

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
                string sound = file.Extension is ".same" or ".apart" ? file.FullName[..^file.Extension.Length] : file.FullName;
                if (Path.GetExtension(sound) != ".wav" || asked.Contains(sound) || file.LastWriteTimeUtc >= before.ToUniversalTime()) continue;
                long size = file.Length;
                try { file.Delete(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                if (sound == file.FullName) { count++; bytes += size; }
            }
        return (count, bytes);
    }
}
