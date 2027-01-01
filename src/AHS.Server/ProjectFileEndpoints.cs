using AHS.Core.Refinement;
using AHS.Osu;

namespace AHS.Server;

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
        string target = Path.Combine(s.ProjectsRoot, name), made = Path.Combine(s.ProjectsRoot, UnfinishedName());
        p.Flush();
        ChainEndpoints.Written(p.OutDir);
        string source = Path.GetFullPath(p.OutDir).TrimEnd('\\', '/');
        var refine = RefineFile.Load(Path.Combine(source, RefineFile.DefaultName));
        // The project's own song copy moves with it; a song kept elsewhere stays where it is.
        string song = p.AudioPath;
        if (Path.GetFullPath(song).StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            song = Path.Combine(target, Path.GetRelativePath(source, song));
        refine.SongPath = song;
        // Until this is over no window of the app takes it for one that a crash left (Tidy).
        using var underWay = new ProjectHold(made);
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
            MapsetApply.CopyNumbers(Path.Combine(source, "osu"), Path.Combine(made, "osu"),
                file => file.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? Path.Combine(target, Path.GetRelativePath(source, file)) : file);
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

    /// <summary>What a copy is called until it is whole: a name nobody else gives a folder.</summary>
    internal static string UnfinishedName() => $"AHS copy {Guid.NewGuid():N}.tmp";
    private static readonly System.Text.RegularExpressions.Regex Unfinished = new(@"\AAHS copy [0-9a-f]{32}\.tmp\z");

    /// <summary>
    /// Copies that a crash or a power cut ended in the middle go: each may be as large as its project. Done as the app starts, beside
    /// everything else. One under way in any window of the app is held (<see cref="ProjectHold"/>) from before its folder is there until
    /// that has another name or is gone, so one that is not held never will be again. A copy that lacked only its name is whole: it is
    /// listed as a project, and stays.
    /// </summary>
    public static void Tidy(string projects)
    {
        try
        {
            if (!Directory.Exists(projects)) return;
            foreach (string folder in Directory.GetDirectories(projects).Where(f => Unfinished.IsMatch(Path.GetFileName(f))))
                try
                {
                    // Another computer may work in the same folder, and what is held there is not seen here: no copy takes a day.
                    if (DateTime.UtcNow - Directory.GetCreationTimeUtc(folder) < TimeSpan.FromDays(1) || ProjectHold.IsHeld(folder)) continue;
                    // With either of these it is a project (AppState.ProjectFolders); a copy gets the first last, and never the second.
                    if (!File.Exists(Path.Combine(folder, RefineFile.DefaultName)) && !Directory.Exists(Path.Combine(folder, ProjectFormat.BackupsFolder))) Drop(folder);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* another time */ }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* another time */ }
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
            foreach (string file in Directory.EnumerateFiles(made, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })) File.SetAttributes(file, FileAttributes.Normal);
            // First: what may stay without it is not listed as a project.
            File.Delete(Path.Combine(made, RefineFile.DefaultName));
            Patiently(() => { if (Directory.Exists(made)) Directory.Delete(made, recursive: true); }, () => true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* left behind: Tidy tries again */ }
    }
}
