using System.Security.Cryptography;
using System.Text.Json;
using HSAssist.Core.IO;
using HSAssist.Core.Refinement;

namespace HSAssist.Server;

/// <summary>
/// The project's own copies of samples (its lanes' and its own hitnormal) that sit in the mapset it exports to. An export writes
/// its files there under osu!'s names, so it could replace (or remove) the very sample a lane plays, and the next export would
/// start from the processed sound. The export reads the copies, and once it is written the lanes play them.
/// </summary>
public static class KeptSamples
{
    /// <summary>The copies' folder in the project.</summary>
    public const string Folder = "samples";

    /// <summary>One mapset file that was copied: its latest copy, and the copy that stands for each content an export has left in its place.</summary>
    private sealed record Kept(string Copy, Dictionary<string, string> Written);

    /// <summary>The copied files by their paths, and the project folder the copies were made in (another one after Save As or a move).</summary>
    private sealed record Record(string Project, Dictionary<string, Kept> Files);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static string RecordPath(string project) => Path.Combine(project, "osu", "kept-samples.json");
    private static string CopyPath(string project, string name) => Path.Combine(project, Folder, name);

    private static Record Read(string project)
    {
        try
        {
            if (File.Exists(RecordPath(project)) && JsonSerializer.Deserialize<Record>(File.ReadAllText(RecordPath(project)), Json) is { Files: not null, Project: not null } read)
                // The copies are plain names in the project's own folder.
                return read with { Files = new(read.Files.Where(f => PathRule.Allows(f.Key, project) && f.Value is { Copy: not null, Written: not null } kept && kept.Written.Values.Append(kept.Copy).All(n => n == PathRule.NameOf(n))), StringComparer.OrdinalIgnoreCase) };
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { /* as if there were none: the files are copied again */ }
        return new(project, new(StringComparer.OrdinalIgnoreCase));
    }

    private static void Save(string project, Record record)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(RecordPath(project))!);
        AtomicFile.WriteAllText(RecordPath(project), JsonSerializer.Serialize(record with { Project = project }, Json));
    }

    private static string? HashOf(string file) => File.Exists(file) ? ProjectSession.HashOf(file) : null;

    /// <summary>Every sample file the project plays: its lanes' and its own hitnormal.</summary>
    internal static List<string> PathsOf(ProjectSession p) =>
        [.. p.SamplePaths().Concat(OsuEndpoints.HitnormalFile(p, OsuEndpoints.SettingsOf(p)) is { } own ? [own] : Array.Empty<string>()).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// Copies every sample of the project inside <paramref name="mapset"/> into the project (once for each content), and returns which
    /// copy stands for which file. No lane changes. A file that is not there, with no copy from before, is left out.
    /// </summary>
    public static Dictionary<string, string> Keep(ProjectSession p, string mapset)
    {
        string inside = Path.GetFullPath(mapset).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        var record = Read(p.OutDir);
        var kept = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in PathsOf(p))
        {
            string full = Path.GetFullPath(file);
            if (!full.StartsWith(inside, StringComparison.OrdinalIgnoreCase)) continue;
            string? copy = Known(p.OutDir, record, full) ?? Copy(p.OutDir, full);
            if (copy is not null) kept[file] = copy;
        }
        return kept;
    }

    /// <summary>The copy of a file an export has replaced or removed since (null: the file is not what an export left).</summary>
    private static string? Known(string project, Record record, string file)
    {
        if (!record.Files.TryGetValue(file, out var was)) return null;
        string? name = HashOf(file) is not { } now ? was.Copy : was.Written.GetValueOrDefault(now);
        return name is not null && File.Exists(CopyPath(project, name)) ? CopyPath(project, name) : null;
    }

    /// <summary>The file in the project under its own name ("drum-hitnormal (2)" when another sample has it).</summary>
    private static string? Copy(string project, string file)
    {
        if (HashOf(file) is not { } hash) return null;
        for (int n = 1; ; n++)
        {
            string path = CopyPath(project, Path.GetFileNameWithoutExtension(file) + (n == 1 ? "" : $" ({n})") + Path.GetExtension(file));
            if (HashOf(path) is { } there) { if (there == hash) return path; continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            AtomicFile.Write(path, temp => File.Copy(file, temp));
            return path;
        }
    }

    /// <summary>
    /// A sample picked for a lane: a mapset file that now holds what an export wrote there is copied as it sounds now, so
    /// that it is not taken for the sample that was there before. One from where a project's own paths do not lead
    /// (<see cref="PathRule"/>) is copied too: it would be missing the next time.
    /// </summary>
    internal static string Picked(string project, string file)
    {
        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file)) return file;
        return PathRule.Allows(file, project) && Known(project, Read(project), Path.GetFullPath(file)) is null ? file : Copy(project, Path.GetFullPath(file)) ?? file;
    }

    /// <summary>
    /// Runs an export's write: the lanes' samples in the mapset are copied first if they are not yet, and the lanes point at the
    /// copies after it. If it fails, only those whose file it had already changed do.
    /// </summary>
    /// <param name="edit">Runs the change of the project itself (null: here and now).</param>
    public static T Around<T>(ProjectSession p, string mapset, Func<T> write, Action<Action>? edit = null)
    {
        var kept = Keep(p, mapset);
        var record = Read(p.OutDir);
        foreach (var (file, copy) in kept) record.Files[Path.GetFullPath(file)] = new(Path.GetFileName(copy), record.Files.GetValueOrDefault(Path.GetFullPath(file))?.Written ?? []);
        var before = record.Files.Keys.ToDictionary(f => f, HashOf, StringComparer.OrdinalIgnoreCase);
        bool done = false;
        try { var result = write(); done = true; return result; }
        finally
        {
            bool Changed(string file) => HashOf(file) != before[Path.GetFullPath(file)];
            var now = done ? kept : kept.Where(k => Changed(k.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase);
            void Use() { p.UseSamples(now); OsuEndpoints.UseSamples(p, now); }
            if (edit is null) Use(); else edit(Use);
            // What this write left in the files copied so far, also those no lane points at any more: undo can bring such a lane back.
            foreach (var (file, was) in record.Files)
                if (Changed(file) && HashOf(file) is { } hash) was.Written[hash] = was.Copy;
            if (record.Files.Count > 0) Save(p.OutDir, record);
        }
    }

    /// <summary>
    /// Lanes read from the project's file: one that points at a mapset file an export has replaced (undo brought it back) plays
    /// the copy, and one that points at a copy in the folder this project was copied or moved from plays this project's own.
    /// </summary>
    internal static void Mend(string project, RefineFile refine)
    {
        var record = Read(project);
        if (record.Files.Count == 0) return;
        string from = Path.Combine(PathRule.Full(record.Project, project), Folder);
        bool moved = !string.Equals(from, Path.GetFullPath(Path.Combine(project, Folder)), StringComparison.OrdinalIgnoreCase);
        Replace(refine, file =>
        {
            if (!PathRule.Allows(file, project)) return file;
            string full = Path.GetFullPath(file), here = CopyPath(project, Path.GetFileName(file));
            if (moved && string.Equals(Path.GetDirectoryName(full), from, StringComparison.OrdinalIgnoreCase) && File.Exists(here)) return here;
            return Known(project, record, full) ?? file;
        });
        if (moved) Save(project, record);
    }

    /// <summary>Every lane's sample files, each as <paramref name="with"/> gives it.</summary>
    internal static void Replace(RefineFile refine, Func<string, string> with)
    {
        foreach (string lane in refine.LaneSamples.Keys.ToList()) refine.LaneSamples[lane] = [.. refine.LaneSamples[lane].Select(with)];
        foreach (string lane in refine.AutoSamples.Keys.ToList()) refine.AutoSamples[lane] = with(refine.AutoSamples[lane]);
    }
}
