using System.Globalization;
using System.Text.Json;
using HSAssist.Core.IO;
using HSAssist.Core.Refinement;

namespace HSAssist.Server;

/// <summary>Why a saved project does not open, and what gets it open again.</summary>
/// <param name="Why">For the list of projects and for messages: whole sentences.</param>
/// <param name="NeedsSong">It has to be pointed at its song (<see cref="ProjectRepair.UseSong"/>), after the backup if there is one here.</param>
/// <param name="Backup">Its own file cannot be read: the newest backup that can (<see cref="ProjectRepair.Restore"/>).</param>
public sealed record ProjectTrouble(string Why, bool NeedsSong = false, ProjectBackup? Backup = null);

/// <summary>A copy of a project's files that AHS made before it changed them all (<see cref="ProjectFormat.Backup(string, string)"/>).</summary>
public sealed record ProjectBackup(string Folder, DateTime Made);

/// <summary>Projects that do not open: their own file is damaged, or their song is gone. They stay in the list, with the reason.</summary>
public static class ProjectRepair
{
    /// <summary>What a project's folder holds, as far as it can be read: its file (or its newest backup's), its song, and what is wrong (null: it opens).</summary>
    public static (RefineFile? Project, string? Song, ProjectTrouble? Trouble) Look(string folder)
    {
        string file = Path.Combine(folder, RefineFile.DefaultName);
        RefineFile? project = null;
        ProjectBackup? backup = null;
        string damaged = "";
        try { project = RefineFile.Parse(AtomicFile.ReadAllText(file)); }
        catch (Exception e) when (e is JsonException or InvalidDataException or FileNotFoundException)
        {
            damaged = e is FileNotFoundException ? "Its project file is missing." : "Its project file is damaged.";
            backup = Newest(folder, out project);
            if (backup is null) return (null, null, new($"{damaged} There is no backup of it."));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (null, null, new($"Its project file can't be read now. {e.Message}")); }

        string? song = AppState.SongOf(folder, project!), noSong = song is null ? "Its song is not known."
            : PathRule.Allows(song, folder) && File.Exists(song) ? null : $"Its song is missing: {song}";
        var trouble = damaged.Length + (noSong?.Length ?? 0) == 0 ? null
            : new ProjectTrouble(string.Join(" ", new[] { damaged, noSong }.Where(t => !string.IsNullOrEmpty(t))), noSong is not null, backup);
        return (project, song, trouble);
    }

    /// <summary>The newest backup whose project file can be read.</summary>
    private static ProjectBackup? Newest(string folder, out RefineFile? project)
    {
        project = null;
        string all = Path.Combine(folder, ProjectFormat.BackupsFolder);
        if (!Directory.Exists(all)) return null;
        foreach (var backup in Directory.EnumerateDirectories(all).Select(d => new ProjectBackup(d, MadeAt(d))).OrderByDescending(b => b.Made).ThenByDescending(b => b.Folder, StringComparer.OrdinalIgnoreCase))
        {
            try { project = RefineFile.Load(Path.Combine(backup.Folder, RefineFile.DefaultName)); return backup; }
            catch (Exception e) when (e is JsonException or InvalidDataException or ArgumentException or IOException or UnauthorizedAccessException) { /* the one before it */ }
        }
        return null;
    }

    /// <summary>When the newest backup was made, as its folder says (null: there is none).</summary>
    internal static DateTime? LastBackup(string folder)
    {
        string all = Path.Combine(folder, ProjectFormat.BackupsFolder);
        return Directory.Exists(all) && Directory.EnumerateDirectories(all).Select(MadeAt).ToList() is { Count: > 0 } made ? made.Max().ToUniversalTime() : null;
    }

    /// <summary>When a backup was made: its folder's name says so ("v2-20261224-180312", "timing-20261224-180312-2").</summary>
    private static DateTime MadeAt(string backup)
    {
        foreach (var (day, time) in Path.GetFileName(backup).Split('-') is var parts ? parts.Zip(parts.Skip(1)) : [])
            if (DateTime.TryParseExact(day + time, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var made)) return made;
        return Directory.GetLastWriteTime(backup);
    }

    /// <summary>
    /// Puts a backup's files in the project's place, all of them: they belong together. What is there now, the damaged file too, goes into
    /// a backup of its own first, whose folder is returned. The project must not be open.
    /// </summary>
    public static string Restore(string folder, ProjectBackup backup, DateTime? now = null)
    {
        ProjectFolders.RequireFree(folder);
        string kept = ProjectFormat.Backup(folder, $"damaged-{now ?? DateTime.Now:yyyyMMdd-HHmmss}") ?? "";
        string Place(string file, string from, string to) => Path.Combine(to, Path.GetRelativePath(from, file));
        var from = ProjectFormat.BackedUp(backup.Folder);
        var to = from.Select(f => Place(f, backup.Folder, folder)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string newer in ProjectFormat.BackedUp(folder).Where(f => !to.Contains(f) && kept.Length > 0 && File.Exists(Place(f, folder, kept)))) File.Delete(newer);
        // The project's own file comes last: until then it still counts as damaged.
        foreach (string file in from.OrderBy(f => Path.GetFileName(f).Equals(RefineFile.DefaultName, StringComparison.OrdinalIgnoreCase)))
        {
            string place = Place(file, backup.Folder, folder);
            Directory.CreateDirectory(Path.GetDirectoryName(place)!);
            AtomicFile.Write(place, temp => { File.Copy(file, temp); File.SetLastWriteTimeUtc(temp, DateTime.UtcNow); });
        }
        return kept;
    }

    /// <summary>Whether a file is the very song a project was made with (true as well when the project does not know). Throws, with what to tell the user, when it is no song.</summary>
    public static bool IsItsSong(string folder, string song)
    {
        AppState.RequireSong(song);
        return RefineFile.Load(Path.Combine(folder, RefineFile.DefaultName)).AudioHash is not { Length: > 0 } hash || hash.Equals(ProjectSession.HashOf(song), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Gives a project its song again: a copy of the file goes into the project's folder, as when a song is imported. Another recording than
    /// before gets stems and a grid of its own; the hits stay where they are. The project must not be open.
    /// </summary>
    public static void UseSong(string folder, string song)
    {
        ProjectFolders.RequireFree(folder);
        AppState.RequireSong(song);
        string file = Path.Combine(folder, RefineFile.DefaultName), full = Path.GetFullPath(song);
        var project = RefineFile.Load(file);
        string hash = ProjectSession.HashOf(full), own = Path.Combine(Path.GetFullPath(folder), Path.GetFileName(full));
        bool inside = own.Equals(full, StringComparison.OrdinalIgnoreCase);
        for (int n = 2; !inside && File.Exists(own) && ProjectSession.HashOf(own) != hash; n++)
            own = Path.Combine(Path.GetFullPath(folder), $"{Path.GetFileNameWithoutExtension(full)} ({n}){Path.GetExtension(full)}");
        if (!inside && !File.Exists(own)) File.Copy(full, own);
        project.SongPath = own;
        project.AudioHash = hash;
        // Its folder is searched for hitsounds, and may be a mapset.
        if (!inside && !(PathRule.Allows(project.SourcePath, folder) && File.Exists(project.SourcePath))) project.SourcePath = full;
        project.Save(file);
    }
}
