using HSAssist.Core.Refinement;
using HSAssist.Server;

namespace HSAssist.Tests.Server;

public class SavedProjectsTests
{
    [Fact]
    public void A_project_whose_saved_song_path_is_gone_uses_the_song_in_its_own_folder()
    {
        string folder = Path.Combine(Path.GetTempPath(), "hsassist-moved-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllBytes(Path.Combine(folder, "audio.mp3"), [0]);
            var project = new RefineFile { SongPath = @"X:\nowhere\old\projects\Song\audio.mp3" };
            Assert.Equal(Path.Combine(folder, "audio.mp3"), AppState.SongOf(folder, project));
            Assert.Null(AppState.SongOf(folder, new RefineFile()));
        }
        finally { Directory.Delete(folder, true); }
    }

    /// <summary>Opt-in: lists the user's real projects folder (read only).</summary>
    [Fact]
    public void Lists_the_projects_folder_given_by_HSASSIST_LIST_ROOT()
    {
        if (Environment.GetEnvironmentVariable("HSASSIST_LIST_ROOT") is not { } root) return;
        var listed = new AppState(HSAssist.Core.Platform.AppPaths.ForRepository(root), []).SavedProjects();
        foreach (var p in listed) Console.WriteLine($"LISTED {Path.GetFileName(p.Folder)} | {p.Song}");
        Console.WriteLine($"LISTED COUNT {listed.Count} of {Directory.GetDirectories(Path.Combine(root, "out", "app", "projects")).Length}");
    }
}
