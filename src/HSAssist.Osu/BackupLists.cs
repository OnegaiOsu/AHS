using HSAssist.Core.IO;

namespace HSAssist.Osu;

/// <summary>
/// The lists of a project's backups, each read again only when its file changed (its time, its size, or a write by this program).
/// The export window goes by them at every click, and a mapset of thousands of files makes long ones. Those of the project asked
/// for last are kept. A list is shared: read it, never change it.
/// </summary>
internal sealed class BackupLists(Func<string, BackupManifest> read)
{
    private readonly record struct Stamp(long Ticks, long Length, long Version);

    private readonly object _gate = new();
    private string? _root;
    private Dictionary<string, (Stamp Stamp, BackupManifest? List)> _lists = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Each backup in the folder <paramref name="root"/>, with its list (null: it has none that can be read).</summary>
    public List<(string Folder, BackupManifest? List)> In(string root)
    {
        root = Path.GetFullPath(root);
        Dictionary<string, (Stamp Stamp, BackupManifest? List)> known;
        lock (_gate) known = _root == root ? _lists : [];
        var found = new List<(string Folder, BackupManifest? List)>();
        var now = new Dictionary<string, (Stamp Stamp, BackupManifest? List)>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(root))
            foreach (string folder in Directory.EnumerateDirectories(root).Where(d => !ExportLedger.IsLeftover(d)))
            {
                try
                {
                    // Looked at before it is read: one that changes meanwhile is read again the next time.
                    var stamp = Of(folder);
                    now[folder] = known.TryGetValue(folder, out var kept) && kept.Stamp == stamp ? kept : (stamp, Read(folder));
                    found.Add((folder, now[folder].List));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { found.Add((folder, null)); }
            }
        lock (_gate) (_root, _lists) = (root, now);
        return found;
    }

    /// <summary>Null: damaged, as it is until the file changes. One that only cannot be opened now throws.</summary>
    private BackupManifest? Read(string folder)
    {
        try { return read(folder); }
        catch (InvalidDataException) { return null; }
    }

    private static Stamp Of(string folder)
    {
        var file = new FileInfo(MapsetApply.ListOf(folder));
        return new(file.Exists ? file.LastWriteTimeUtc.Ticks : 0, file.Exists ? file.Length : -1, AtomicFile.Version(file.FullName));
    }
}
