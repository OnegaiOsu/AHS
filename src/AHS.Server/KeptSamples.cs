using System.Security.Cryptography;
using System.Text.Json;
using AHS.Core.IO;
using AHS.Core.Refinement;

namespace AHS.Server;

/// <summary>
/// The project's own copies of the samples it plays (its lanes' and its own hitnormal). A sample is copied as it is picked, and a
/// project from before gets its copies as it opens. One that could not be copied plays from its place until the next opening; if that
/// is in the mapset, the export copies it first: it writes its files there under osu!'s names, and could replace the very sample.
/// The files the copies are made of are only ever read.
/// </summary>
public static class KeptSamples
{
    /// <summary>The copies' folder in the project.</summary>
    public const string Folder = "samples";

    /// <summary>One mapset file that was copied: its latest copy, and the copy that stands for each content an export has left in its place.</summary>
    private sealed record Kept(string Copy, Dictionary<string, string> Written);

    /// <summary>What a copy was made of, and the SHA-256 of what is in it.</summary>
    private sealed record Made(string Original, string Hash);

    /// <summary>The copied mapset files by their paths, and the project folder the copies were made in (another one after Save As or a move).</summary>
    private sealed record Record(string Project, Dictionary<string, Kept> Files)
    {
        /// <summary>The copies by their names. One from before 0.2.4 is not among them.</summary>
        public Dictionary<string, Made> Copies { get; init; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The folders the project was in before, or was copied from: its file and its backups can still name the copies there.</summary>
        public List<string> Earlier { get; init; } = [];
    }

    /// <summary>Held while the record is read, changed and saved: an export runs beside the window.</summary>
    private static readonly Lock Gate = new();

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static string RecordPath(string project) => Path.Combine(project, "osu", "kept-samples.json");
    private static string CopyPath(string project, string name) => Path.Combine(project, Folder, name);

    private static Record Read(string project)
    {
        try
        {
            if (File.Exists(RecordPath(project)) && JsonSerializer.Deserialize<Record>(AtomicFile.ReadAllText(RecordPath(project)), Json) is { Files: not null, Project: not null } read)
                // The copies are plain names in the project's own folder.
                return read with
                {
                    Files = new(read.Files.Where(f => PathRule.Allows(f.Key, project) && f.Value is { Copy: not null, Written: not null } kept && kept.Written.Values.Append(kept.Copy).All(n => n == PathRule.NameOf(n))), StringComparer.OrdinalIgnoreCase),
                    Copies = new((read.Copies ?? []).Where(c => c.Key == PathRule.NameOf(c.Key) && c.Value is { Original: not null, Hash: not null }), StringComparer.OrdinalIgnoreCase),
                    Earlier = [.. (read.Earlier ?? []).Where(folder => PathRule.Allows(folder, project))],
                };
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { /* as if there were none: the files are copied again */ }
        return new(project, new(StringComparer.OrdinalIgnoreCase));
    }

    private static void Save(string project, Record record)
    {
        if (!Same(record.Project, project) && !record.Earlier.Contains(record.Project, StringComparer.OrdinalIgnoreCase)) record.Earlier.Add(record.Project);
        Directory.CreateDirectory(Path.GetDirectoryName(RecordPath(project))!);
        AtomicFile.WriteAllText(RecordPath(project), JsonSerializer.Serialize(record with { Project = project }, Json));
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string? HashOf(string file) => File.Exists(file) ? ProjectSession.HashOf(file) : null;

    /// <summary>Every sample file the project plays: its lanes' and its own hitnormal.</summary>
    internal static List<string> PathsOf(ProjectSession p) =>
        [.. p.SamplePaths().Concat(OsuEndpoints.HitnormalFile(p, OsuEndpoints.SettingsOf(p)) is { } own ? [own] : Array.Empty<string>()).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// Copies every sample the project still plays from <paramref name="mapset"/> into the project (once for each content), and returns
    /// which copy stands for which file. No lane changes. A file that is not there, with no copy from before, is left out.
    /// </summary>
    public static Dictionary<string, string> Keep(ProjectSession p, string mapset)
    {
        string inside = Inside(mapset);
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

    /// <summary>
    /// A project opened: whatever it plays from somewhere else gets its copy, and that is what plays. A sample that is missing, or
    /// can't be copied now, stays as it is.
    /// </summary>
    internal static void KeepAll(ProjectSession p)
    {
        var record = Read(p.OutDir);
        var kept = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in PathsOf(p))
        {
            string full = Path.GetFullPath(file);
            if (!IsCopy(p.OutDir, full) && (Known(p.OutDir, record, full) ?? TryCopy(p.OutDir, full)) is { } copy) kept[file] = copy;
        }
        if (kept.Count == 0) return;
        p.UseSamples(kept);
        OsuEndpoints.UseSamples(p, kept);
    }

    /// <summary>
    /// A project opened, with nothing to undo yet: the copies that were replaced go. Only what AHS copied itself, that no backup of the
    /// project names, and whose original is still there with the same sound.
    /// </summary>
    internal static void DropReplaced(ProjectSession p)
    {
        lock (Gate)
        {
            var record = Read(p.OutDir);
            if (record.Copies.Count == 0) return;
            var used = new HashSet<string>(PathsOf(p).Select(PathRule.NameOf), StringComparer.OrdinalIgnoreCase);
            foreach (var kept in record.Files.Values) used.UnionWith(kept.Written.Values.Append(kept.Copy));
            var left = record.Copies.Keys.Where(name => !used.Contains(name)).ToList();
            if (left.Count == 0) return;
            try { used.UnionWith(InBackups(p.OutDir)); }
            catch (Exception e) when (e is JsonException or InvalidDataException or ArgumentException or IOException or UnauthorizedAccessException) { return; }
            bool changed = false;
            foreach (string name in left.Where(name => !used.Contains(name)))
            {
                var (original, hash) = record.Copies[name];
                string copy = CopyPath(p.OutDir, name);
                try
                {
                    if (File.Exists(copy))
                    {
                        if (!PathRule.Allows(original, p.OutDir) || HashOf(original) != hash || HashOf(copy) != hash) continue;
                        File.Delete(copy);
                    }
                    changed |= record.Copies.Remove(name);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* another time */ }
            }
            if (changed) Save(p.OutDir, record);
        }
    }

    /// <summary>The names of the samples that the project's backups play. One that cannot be read throws.</summary>
    private static IEnumerable<string> InBackups(string project)
    {
        string all = Path.Combine(project, ProjectFormat.BackupsFolder);
        if (!Directory.Exists(all)) yield break;
        foreach (string backup in Directory.EnumerateDirectories(all))
        {
            string file = Path.Combine(backup, RefineFile.DefaultName);
            if (File.Exists(file))
            {
                var refine = RefineFile.Load(file);
                foreach (string sample in refine.LaneSamples.Values.SelectMany(files => files).Concat(refine.AutoSamples.Values)) yield return PathRule.NameOf(sample);
            }
            if (OsuEndpoints.Parse(Path.Combine(backup, OsuEndpoints.SettingsName))?.Hitnormal.Sample is { } own) yield return PathRule.NameOf(own);
        }
    }

    private static string Inside(string folder) => Path.GetFullPath(folder).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;

    /// <summary>Whether a file lies in the copies' folder of the project.</summary>
    private static bool IsCopy(string project, string file) => string.Equals(Path.GetDirectoryName(file), Path.GetFullPath(Path.Combine(project, Folder)), StringComparison.OrdinalIgnoreCase);

    /// <summary>Where the user has a sample from: the file a copy was made of, and any other file itself.</summary>
    internal static string OriginalOf(string project, string file) =>
        IsCopy(project, Path.GetFullPath(file)) && Read(project).Copies.GetValueOrDefault(Path.GetFileName(file)) is { } made && PathRule.Allows(made.Original, project) ? made.Original : file;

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
        if (IsCopy(project, file)) return file;
        lock (Gate)
            for (int n = 1; ; n++)
            {
                string path = CopyPath(project, Path.GetFileNameWithoutExtension(file) + (n == 1 ? "" : $" ({n})") + Path.GetExtension(file));
                if (HashOf(path) is { } there) { if (there == hash) return path; continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                AtomicFile.Write(path, temp => AtomicFile.Copy(file, temp));
                var record = Read(project);
                record.Copies[Path.GetFileName(path)] = new(file, HashOf(path) ?? hash);
                Save(project, record);
                return path;
            }
    }

    /// <summary>The same, null as well when the disk is full or the file can't be read.</summary>
    private static string? TryCopy(string project, string file)
    {
        try { return Copy(project, file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// A sample picked for a lane: the project's copy of it, as it sounds now (a mapset file may hold what an export wrote there). The
    /// file itself when it can't be copied: the next opening tries again.
    /// </summary>
    internal static string Picked(string project, string file) =>
        string.IsNullOrWhiteSpace(file) || !File.Exists(file) ? file : TryCopy(project, Path.GetFullPath(file)) ?? file;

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
        // The mapset's files that copies were made of as they were picked: a backup of the project can still name them.
        foreach (var (name, made) in record.Copies)
            if (PathRule.Allows(made.Original, p.OutDir) && Path.GetFullPath(made.Original) is var original && original.StartsWith(Inside(mapset), StringComparison.OrdinalIgnoreCase)
                && !record.Files.ContainsKey(original) && HashOf(original) == made.Hash) record.Files[original] = new(name, []);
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
            if (record.Files.Count > 0)
                lock (Gate) Save(p.OutDir, record with { Copies = Read(p.OutDir).Copies });
        }
    }

    /// <summary>
    /// Lanes read from the project's file: one that points at a mapset file an export has replaced (undo brought it back) plays
    /// the copy, and one that points at a copy in a folder this project was copied or moved from plays this project's own. So does
    /// one whose file is gone (a backup put back names it), when a copy was made of that very file.
    /// </summary>
    internal static void Mend(string project, RefineFile refine)
    {
        var record = Read(project);
        if (record.Files.Count + record.Copies.Count == 0) return;
        string FolderIn(string at) => Path.Combine(PathRule.Full(at, project), Folder);
        bool moved = !Same(FolderIn(record.Project), FolderIn(project));
        var before = record.Earlier.Append(record.Project).Select(FolderIn).Where(folder => !Same(folder, FolderIn(project))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Replace(refine, file =>
        {
            if (!PathRule.Allows(file, project)) return file;
            string full = Path.GetFullPath(file), here = CopyPath(project, Path.GetFileName(file));
            if (before.Contains(Path.GetDirectoryName(full) ?? "") && File.Exists(here)) return here;
            return Known(project, record, full) ?? (File.Exists(full) ? null : CopyOf(full)) ?? file;
        });
        if (moved) lock (Gate) Save(project, Read(project));

        // Of several, the newest: a copy has its original's time.
        string? CopyOf(string gone) => record.Copies.Where(c => Same(c.Value.Original, gone)).Select(c => CopyPath(project, c.Key))
            .Where(File.Exists).MaxBy(File.GetLastWriteTimeUtc);
    }

    /// <summary>Every lane's sample files, each as <paramref name="with"/> gives it.</summary>
    internal static void Replace(RefineFile refine, Func<string, string> with)
    {
        foreach (string lane in refine.LaneSamples.Keys.ToList()) refine.LaneSamples[lane] = [.. refine.LaneSamples[lane].Select(with)];
        foreach (string lane in refine.AutoSamples.Keys.ToList()) refine.AutoSamples[lane] = with(refine.AutoSamples[lane]);
    }
}
