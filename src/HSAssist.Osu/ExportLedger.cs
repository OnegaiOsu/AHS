using System.Security.Cryptography;

namespace HSAssist.Osu;

/// <summary>
/// What this app has put into a mapset, worked out from the project's backups of it: the files it made there (no file had the
/// name before), and what it last wrote under each name. A file is taken for its own only when both say so and the file still
/// has that content.
/// </summary>
internal sealed class ExportLedger
{
    /// <summary>Names of files the app made in the mapset.</summary>
    public HashSet<string> Made { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The hash of what the app last wrote under a name (backups from before hashes were kept: not known).</summary>
    public Dictionary<string, string> Known { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Every backup could be read. If not, nothing is taken for the app's own.</summary>
    public bool Readable { get; private init; }

    public static ExportLedger Of(string workFolder, string mapset)
    {
        var backups = MapsetApply.Backups(workFolder, out var unreadable);
        var ledger = new ExportLedger { Readable = unreadable.Count == 0 };
        if (!ledger.Readable) return ledger;
        var mine = backups.Where(b => SameFolder(b.Manifest.MapsetFolder, mapset, workFolder)).Select(b => b.Manifest).OrderBy(m => m.Time).ToList();
        // One that has the whole record makes those before it of no matter.
        int from = mine.FindLastIndex(m => m is { Complete: true, Restored: false, Known: not null, Made: not null });
        foreach (var m in mine.Skip(from))
        {
            if (m.Restored)
            {
                // The mapset was put back: what it had under these names before is not known here.
                foreach (string name in m.Created) ledger.Made.Remove(name);
                foreach (string name in m.Created.Concat(m.Replaced).Concat(m.Removed)) ledger.Known.Remove(name);
            }
            else if (!m.Complete) ledger.AddUnfinished(m, mapset);
            else if (m is { Known: { } known, Made: { } made })
            {
                ledger.Made.Clear(); ledger.Made.UnionWith(made);
                ledger.Known.Clear(); foreach (var (name, hash) in known) ledger.Known[name] = hash;
            }
            else
            {
                ledger.Made.UnionWith(m.Created); ledger.Made.ExceptWith(m.Removed);
                foreach (string name in m.Created.Concat(m.Replaced).Concat(m.Removed)) ledger.Known.Remove(name);
            }
        }
        return ledger;
    }

    /// <summary>
    /// A write that stopped halfway: its list says what it meant to do, the mapset what it came to. Only what is there as it meant it
    /// counts, and for the rest what was so before.
    /// </summary>
    private void AddUnfinished(BackupManifest m, string mapset)
    {
        foreach (string name in m.Removed.Where(n => !File.Exists(Path.Combine(mapset, n)))) { Made.Remove(name); Known.Remove(name); }
        var created = m.Created.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string name in m.Created.Concat(m.Replaced))
        {
            // From before hashes were kept: whose content it has is not known.
            if (m.Known is null) { Known.Remove(name); continue; }
            if (!m.Known.TryGetValue(name, out string? wrote) || HashOf(Path.Combine(mapset, name)) != wrote) continue;
            Known[name] = wrote;
            if (created.Contains(name)) Made.Add(name);
        }
    }

    /// <summary>The app made this mapset file, and it still has what the app wrote.</summary>
    public bool IsOurs(string mapset, string name) =>
        Made.Contains(name) && Known.TryGetValue(name, out string? hash) && HashOf(Path.Combine(mapset, name)) == hash;

    /// <summary>A file's hash (null: it is not there or cannot be read).</summary>
    public static string? HashOf(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <param name="saved">A mapset's folder out of a project's files.</param>
    /// <param name="project">The project's folder (or one in it).</param>
    public static bool SameFolder(string saved, string mapset, string project) =>
        string.Equals(PerMapset.FolderOf(saved, project), PerMapset.FolderOf(mapset, project), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Deletes the backups of a mapset between its first one and its last two. One stays when it holds a file that neither the
    /// app wrote nor another backup that stays has, when its write did not finish, when a lane plays a file in it, or when any
    /// backup cannot be read. Returns how many went, and their size.
    /// </summary>
    public static (int Count, long Bytes) Prune(string workFolder, string mapset, IReadOnlyCollection<string> inUse)
    {
        DeleteLeftovers(workFolder);
        var all = MapsetApply.Backups(workFolder, out var unreadable);
        if (unreadable.Count > 0) return (0, 0);
        var mine = all.Where(b => SameFolder(b.Manifest.MapsetFolder, mapset, workFolder)).OrderBy(b => b.Manifest.Time).ToList();
        if (mine.Count <= 3) return (0, 0);
        var stays = new Copies();
        stays.Add(mine[0].Folder); stays.Add(mine[^1].Folder); stays.Add(mine[^2].Folder);
        int count = 0; long bytes = 0;
        foreach (var (folder, manifest) in mine[1..^2])
        {
            string inside = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
            var ours = new HashSet<string>(manifest.Ours ?? [], StringComparer.OrdinalIgnoreCase);
            var files = new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).ToList();
            bool goes = manifest.Complete
                        && !inUse.Any(f => Path.GetFullPath(f).StartsWith(inside, StringComparison.OrdinalIgnoreCase))
                        && files.Where(f => f.Name is not ("manifest.json" or MapsetApply.SchemaName)).All(f => ours.Contains(f.Name) || stays.Has(f));
            long size = files.Sum(f => f.Length);
            if (!goes || !Discard(folder)) { stays.Add(folder); continue; }
            count++; bytes += size;
        }
        return (count, bytes);
    }

    /// <summary>Deletes a backup. Out of the list first, whole: a folder with a file in use stays as it is (false).</summary>
    public static bool Discard(string folder)
    {
        string away = Path.Combine(Path.GetDirectoryName(folder)!, Leftover + Path.GetFileName(folder));
        try { Directory.Move(folder, away); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        Delete(away);
        return true;
    }

    private const string Leftover = "deleted-";

    /// <summary>A backup on its way out, not one to list.</summary>
    public static bool IsLeftover(string folder) => Path.GetFileName(folder).StartsWith(Leftover, StringComparison.Ordinal);

    private static void DeleteLeftovers(string workFolder)
    {
        string root = Path.Combine(workFolder, "backups");
        if (Directory.Exists(root)) foreach (string folder in Directory.GetDirectories(root, Leftover + "*")) Delete(folder);
    }

    private static void Delete(string folder)
    {
        try
        {
            // A copy of a read-only file is read-only too, and would stay.
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Where(f => f.IsReadOnly)) file.IsReadOnly = false;
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* after the next write */ }
    }

    /// <summary>The files of the backups that stay, by content (hashed only where the size is the same).</summary>
    private sealed class Copies
    {
        private readonly Dictionary<long, List<string>> _bySize = [];
        private readonly Dictionary<string, string?> _hashes = new(StringComparer.OrdinalIgnoreCase);

        public void Add(string backup)
        {
            string files = Path.Combine(backup, "files");
            if (!Directory.Exists(files)) return;
            foreach (var file in new DirectoryInfo(files).EnumerateFiles())
            {
                if (!_bySize.TryGetValue(file.Length, out var same)) _bySize[file.Length] = same = [];
                same.Add(file.FullName);
            }
        }

        public bool Has(FileInfo file) => _bySize.TryGetValue(file.Length, out var same) && HashOf(file.FullName) is { } hash && same.Any(x => Hash(x) == hash);

        private string? Hash(string path) => _hashes.TryGetValue(path, out string? known) ? known : _hashes[path] = HashOf(path);
    }
}
