using HSAssist.Core.Refinement;

namespace HSAssist.Server;

/// <summary>
/// File > Save and Save As. A project is a folder that saves itself as it is edited; Save writes
/// every file now, and Save As copies the folder under a new name (without its export staging,
/// bounce cache and backups) and opens the copy, which is also how a project is renamed.
/// </summary>
public static class ProjectFileEndpoints
{

    private static readonly string[] Skipped = [ProjectFormat.BackupsFolder, Path.Combine("osu", "staging"), Path.Combine("osu", "bounce"), Path.Combine("osu", "backups")];

    /// <summary>
    /// Save as: a copy of the open project (its song copy, files and folders, not the export's staging,
    /// bounce and backup folders) under projects\name, then opened. Returns the opening job. The copy is made beside it
    /// under a name of its own and gets the project's once it is whole: when anything fails, nothing of it stays.
    /// </summary>
    public static OpenJob SaveAs(AppState s, string? requested)
    {
        var p = s.Session ?? throw new InvalidOperationException("No project is open.");
        string name = (requested ?? "").Trim();
        if (ProjectFolders.Problem(s.ProjectsRoot, name, own: null) is { } problem) throw new ArgumentException(problem);
        if (s.Job is { Finished: false }) throw new InvalidOperationException("A song is already being processed.");
        string target = Path.Combine(s.ProjectsRoot, name), made = Path.Combine(s.ProjectsRoot, $"{Guid.NewGuid():N}.tmp");
        p.Flush();
        ChainEndpoints.Written(p.OutDir);
        string source = Path.GetFullPath(p.OutDir).TrimEnd('\\', '/');
        var refine = RefineFile.Load(Path.Combine(source, RefineFile.DefaultName));
        // The project's own song copy moves with it; a song kept elsewhere stays where it is.
        string song = p.AudioPath;
        if (Path.GetFullPath(song).StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            song = Path.Combine(target, Path.GetRelativePath(source, song));
        refine.SongPath = song;
        try
        {
            Directory.CreateDirectory(made);
            foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(source, file);
                if (relative.Equals(RefineFile.DefaultName, StringComparison.OrdinalIgnoreCase)) continue;
                if (Skipped.Any(skip => relative.StartsWith(skip + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))) continue;
                string copy = Path.Combine(made, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(file, copy);
            }
            // Last: a folder without it is no project, so half a copy is never listed as one, not even after a crash.
            refine.Save(Path.Combine(made, RefineFile.DefaultName));
            Patiently(() => Directory.Move(made, target), () => !Directory.Exists(target));
            made = target;
            return s.StartOpen(song, target);
        }
        catch
        {
            Drop(made);
            throw;
        }
    }

    /// <summary>Whoever looks at a file just written (a virus scanner) holds its folder too, for a moment: it is waited for.</summary>
    /// <param name="worth">Whether waiting can help.</param>
    private static void Patiently(Action change, Func<bool> worth)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try { change(); return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && clock.Elapsed < TimeSpan.FromSeconds(3) && worth()) { Thread.Sleep(20); }
        }
    }

    /// <summary>Takes away what was copied. The reason it goes is what the user hears, not that something of it could not be deleted.</summary>
    private static void Drop(string made)
    {
        try
        {
            if (!Directory.Exists(made)) return;
            // A copy of a read-only file is one too, and would not be deleted.
            foreach (string file in Directory.EnumerateFiles(made, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            // First: what may stay without it is not listed as a project.
            File.Delete(Path.Combine(made, RefineFile.DefaultName));
            Patiently(() => { if (Directory.Exists(made)) Directory.Delete(made, recursive: true); }, () => true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* left behind */ }
    }
}
