using HSAssist.Core.Refinement;

namespace HSAssist.Server;

/// <summary>
/// File > Save and Save As. A project is a folder that saves itself as it is edited; Save writes
/// every file now, and Save As copies the folder under a new name (without its export staging,
/// bounce cache and backups) and opens the copy, which is also how a project is renamed.
/// </summary>
public static class ProjectFileEndpoints
{
    public sealed record SaveAsRequest(string Name);

    private static readonly string[] Skipped = [Path.Combine("osu", "staging"), Path.Combine("osu", "bounce"), Path.Combine("osu", "backups")];

    public static void MapProjectFiles(this RouteGroupBuilder api)
    {
        api.MapPost("/project/save", (AppState s) =>
        {
            if (s.Session is not { } p) return Results.NotFound();
            p.Flush();
            return Results.Json(new { saved = DateTime.Now, folder = p.OutDir });
        });

        api.MapPost("/projects/save-as", (AppState s, SaveAsRequest request) =>
        {
            if (s.Session is null) return Results.NotFound();
            try
            {
                var job = SaveAs(s, request.Name);
                return Results.Json(new { job.AudioPath, stages = job.Stages, job.Finished, job.Error, job.Seconds });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });
    }

    /// <summary>
    /// Save as: a copy of the open project (its song copy, files and folders, not the export's staging,
    /// bounce and backup folders) under projects\name, then opened. Returns the opening job.
    /// </summary>
    public static OpenJob SaveAs(AppState s, string? requested)
    {
        var p = s.Session ?? throw new InvalidOperationException("No project is open.");
        string name = string.Concat((requested ?? "").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim().TrimEnd('.');
        if (name.Length == 0) throw new ArgumentException("Give the project a name.");
        string target = Path.Combine(s.ProjectsRoot, name);
        if (Directory.Exists(target)) throw new ArgumentException($"A project named \"{name}\" already exists.");
        p.Flush();
        string source = Path.GetFullPath(p.OutDir).TrimEnd('\\', '/');
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(source, file);
            if (Skipped.Any(skip => relative.StartsWith(skip + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))) continue;
            string copy = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
        }
        // The project's own song copy moves with it; a song kept elsewhere stays where it is.
        string refinePath = Path.Combine(target, RefineFile.DefaultName);
        var refine = RefineFile.Load(refinePath);
        string song = p.AudioPath;
        if (Path.GetFullPath(song).StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            song = Path.Combine(target, Path.GetRelativePath(source, song));
        refine.SongPath = song;
        refine.Save(refinePath);
        return s.StartOpen(song, target);
    }
}
