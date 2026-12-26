using HSAssist.Core.Refinement;
using HSAssist.Server;

namespace HSAssist.Tests.Server;

/// <summary>Projects that do not open stay in the list, with the reason, and can be put right.</summary>
public sealed class ProjectRepairTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hsassist-repair-" + Guid.NewGuid().ToString("N"));
    private readonly string _projects;

    public ProjectRepairTests() => _projects = Directory.CreateDirectory(Path.Combine(_root, "projects")).FullName;
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Project(string name, string lane = "kick")
    {
        string folder = Directory.CreateDirectory(Path.Combine(_projects, name)).FullName, song = Path.Combine(folder, "song.mp3");
        File.WriteAllText(song, "the song");
        new RefineFile { SongPath = song, AudioHash = ProjectSession.HashOf(song), InstrumentLanes = [new() { Id = lane, Type = lane }] }.Save(FileOf(folder));
        return folder;
    }

    private static string FileOf(string folder) => Path.Combine(folder, RefineFile.DefaultName);
    private AppState State() => new(HSAssist.Core.Platform.AppPaths.ForRepository(_root) with { ProjectsDir = _projects }, []);
    private SavedProject Listed(string folder) => State().SavedProjects().Single(p => p.Folder == folder);
    private static string Text(string folder, string file) => File.ReadAllText(Path.Combine(folder, file));

    [Fact]
    public void Every_project_is_listed_and_those_that_do_not_open_say_why()
    {
        string whole = Project("Whole"), cut = Project("Cut off"), empty = Project("Empty"), silent = Project("Silent"), both = Project("Both"), alone = Project("Alone"), gone = Project("Gone");
        foreach (string folder in new[] { cut, both, gone }) ProjectFormat.Backup(folder, 2, new DateTime(2026, 12, 24, 18, 3, 12));
        File.WriteAllText(FileOf(cut), "{ \"songPath\": ");
        File.WriteAllText(FileOf(empty), "");
        File.WriteAllText(FileOf(both), "");
        File.WriteAllText(FileOf(alone), "null");
        File.Delete(FileOf(gone));
        File.Delete(Path.Combine(silent, "song.mp3"));
        File.Delete(Path.Combine(both, "song.mp3"));
        Directory.CreateDirectory(Path.Combine(_projects, "No project"));

        var listed = State().SavedProjects();

        Assert.Equal(7, listed.Count);
        ProjectTrouble? Of(string folder) => listed.Single(p => p.Folder == folder).Trouble;
        Assert.Null(Of(whole));
        var made = new DateTime(2026, 12, 24, 18, 3, 12);
        Assert.Equal(("Its project file is damaged.", false, made), (Of(cut)!.Why, Of(cut)!.NeedsSong, Of(cut)!.Backup!.Made));
        Assert.Equal(["Kick"], listed.Single(p => p.Folder == cut).Instruments!);
        Assert.Equal(new ProjectTrouble("Its project file is damaged. There is no backup of it."), Of(empty));
        Assert.Equal(Of(empty), Of(alone));
        Assert.Equal(new ProjectTrouble($"Its song is missing: {Path.Combine(silent, "song.mp3")}", NeedsSong: true), Of(silent));
        Assert.Equal(($"Its project file is damaged. Its song is missing: {Path.Combine(both, "song.mp3")}", true, made), (Of(both)!.Why, Of(both)!.NeedsSong, Of(both)!.Backup!.Made));
        Assert.Equal(("Its project file is missing.", made), (Of(gone)!.Why, Of(gone)!.Backup!.Made));
        // Opening one says the same.
        Assert.Equal("\"Empty\" cannot be opened. Its project file is damaged. There is no backup of it.", Assert.Throws<InvalidOperationException>(() => State().OpenProject(empty)).Message);
    }

    [Fact]
    public void The_newest_backup_that_can_be_read_comes_back_whole_and_what_was_there_is_kept()
    {
        string folder = Project("Song");
        File.WriteAllText(Path.Combine(folder, "midi.json"), "old notes");
        ProjectFormat.Backup(folder, "timing-20261220-090000");
        File.WriteAllText(Path.Combine(folder, "midi.json"), "newer notes");
        Directory.CreateDirectory(Path.Combine(folder, "osu"));
        File.WriteAllText(Path.Combine(folder, "osu", "settings.json"), "{}");
        string newer = ProjectFormat.Backup(folder, "v2-20261224-180312")!;
        Directory.SetLastWriteTime(newer, new DateTime(2026, 1, 1));                  // its name counts
        string damaged = ProjectFormat.Backup(folder, "v2-20261225-000000")!;
        File.WriteAllText(FileOf(damaged), "{");
        File.WriteAllText(FileOf(folder), "{ half");
        File.WriteAllText(Path.Combine(folder, "midi.json"), "newest notes");
        File.WriteAllText(Path.Combine(folder, "groups.json"), "made later");

        var backup = Listed(folder).Trouble!.Backup!;
        Assert.Equal(newer, backup.Folder);
        string kept = ProjectRepair.Restore(folder, backup, new DateTime(2026, 12, 26, 10, 0, 0));

        Assert.Null(Listed(folder).Trouble);
        Assert.Equal("newer notes", Text(folder, "midi.json"));
        Assert.False(File.Exists(Path.Combine(folder, "groups.json")));
        Assert.Equal("damaged-20261226-100000", Path.GetFileName(kept));
        Assert.Equal(("{ half", "newest notes", "made later"), (Text(kept, RefineFile.DefaultName), Text(kept, "midi.json"), Text(kept, "groups.json")));
        // Damaged once more: the backup is still there, and what was kept is not taken for one.
        File.WriteAllText(FileOf(folder), "");
        Assert.Equal(newer, Listed(folder).Trouble!.Backup!.Folder);
    }

    [Fact]
    public void A_project_gets_its_song_back()
    {
        string folder = Project("Song"), elsewhere = Directory.CreateDirectory(Path.Combine(_root, "music")).FullName;
        string same = Path.Combine(elsewhere, "moved.mp3"), other = Path.Combine(elsewhere, "song.flac"), text = Path.Combine(elsewhere, "song.txt");
        File.Move(Path.Combine(folder, "song.mp3"), same);
        File.WriteAllText(other, "another recording");
        File.WriteAllText(text, "the song");
        string hash = RefineFile.Load(FileOf(folder)).AudioHash!;

        Assert.True(ProjectRepair.IsItsSong(folder, same));
        Assert.False(ProjectRepair.IsItsSong(folder, other));
        Assert.StartsWith("AHS opens", Assert.Throws<InvalidOperationException>(() => ProjectRepair.UseSong(folder, text)).Message);

        ProjectRepair.UseSong(folder, same);
        var project = RefineFile.Load(FileOf(folder));
        Assert.Equal((Path.Combine(folder, "moved.mp3"), hash, same), (project.SongPath, project.AudioHash, project.SourcePath));
        Assert.True(File.Exists(same));
        Assert.Null(Listed(folder).Trouble);
        Assert.Equal(["kick"], project.InstrumentLanes!.Select(l => l.Id));

        // Another one beside it: with a hash of its own.
        File.WriteAllText(Path.Combine(folder, "song.flac"), "something else of that name");
        ProjectRepair.UseSong(folder, other);
        project = RefineFile.Load(FileOf(folder));
        Assert.Equal((Path.Combine(folder, "song (2).flac"), ProjectSession.HashOf(other), same), (project.SongPath, project.AudioHash, project.SourcePath));
        Assert.Equal("something else of that name", Text(folder, "song.flac"));
    }

    [Fact]
    public void A_project_that_is_open_elsewhere_is_left_alone()
    {
        string folder = Project("Song");
        ProjectFormat.Backup(folder, 2);
        File.WriteAllText(FileOf(folder), "");
        using var hold = new ProjectHold(folder);
        Assert.Contains("open in another AHS window", Assert.Throws<InvalidOperationException>(() => ProjectRepair.Restore(folder, Listed(folder).Trouble!.Backup!)).Message);
        Assert.Single(Directory.GetDirectories(Path.Combine(folder, "backups")));
    }
}
