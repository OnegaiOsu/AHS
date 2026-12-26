using Avalonia.Controls;
using Avalonia.Input;
using HSAssist.Core.Refinement;
using HSAssist.Server;

namespace HSAssist.Desktop.Tests;

/// <summary>The list of projects with some that do not open: grey, with the reason, and one double-click away from what helps.</summary>
public sealed class OpenScreenTests
{
    private static string Project(Desk desk, string name, bool song, bool whole)
    {
        string folder = Path.Combine(Path.GetDirectoryName(desk.Folder)!, name), file = Path.Combine(folder, RefineFile.DefaultName), at = Path.Combine(folder, "song.wav");
        Directory.CreateDirectory(folder);
        File.Copy(desk.Project.AudioPath, at);
        new RefineFile { SongPath = at, AudioHash = ProjectSession.HashOf(at), InstrumentLanes = [new() { Id = "kick", Type = "kick" }], PlacedOnly = true, NoStems = true, FormatVersion = ProjectFormat.Current }.Save(file);
        if (!whole)
        {
            ProjectFormat.Backup(folder, 2, new DateTime(2026, 12, 24, 18, 3, 12));
            File.WriteAllText(file, "{");
        }
        if (!song) File.Delete(at);
        return folder;
    }

    private static (OpenScreen Screen, List<string> Opened) Show(Desk desk, string select)
    {
        var opened = new List<string>();
        var screen = new OpenScreen(desk.Studio, opened.Add, () => { }, () => { });
        desk.Window.Content = screen;
        Ui.Pump(50);
        Pick(desk, select);
        return (screen, opened);
    }

    private static ListBox List(Desk desk) => desk.Seen<ListBox>().Single();
    private static void Pick(Desk desk, string name) { List(desk).SelectedItem = List(desk).Items.Cast<SavedProject>().Single(p => p.Name == name); Ui.Pump(50); }
    private static Button Primary(Desk desk) => desk.Seen<Button>().Single(b => b.Classes.Contains("primary"));
    private static string Reason(Desk desk, string name) => desk.Seen<TextBlock>().Select(t => t.Text ?? "").SkipWhile(t => t != name).Skip(1).First();

    private static void Answer(Desk desk, string title)
    {
        Ui.Until(() => desk.Window.OwnedWindows.Count == 1, title);
        var dialog = new Hand(desk.Window.OwnedWindows[0]);
        Assert.Contains(title, dialog.Seen<TextBlock>().Select(t => t.Text));
        dialog.Press(Key.Enter);
    }

    [Fact]
    public void A_damaged_project_without_its_song_gets_its_backup_and_then_its_song() => Ui.Run(() =>
    {
        using var desk = new Desk();
        string folder = Project(desk, "Both", song: false, whole: false);
        Project(desk, "Whole", song: true, whole: true);
        var (screen, opened) = Show(desk, "Both");
        Assert.Equal($"Its project file is damaged. Its song is missing: {Path.Combine(folder, "song.wav")}", Reason(desk, "Both"));
        Assert.Equal("Kick", Reason(desk, "Whole"));
        Assert.Equal((0.45, 1.0), (desk.Seen<TextBlock>().Single(t => t.Text == "Both").Opacity, desk.Seen<TextBlock>().Single(t => t.Text == "Whole").Opacity));
        Assert.Equal("Open its backup…", Primary(desk).Content);
        Assert.True(desk.At(desk.Seen<CheckBox>().Single(), 0, 0).X + desk.Seen<CheckBox>().Single().Bounds.Width < desk.At(desk.Seen<Button>().Single(b => b.Content as string == "Rename…"), 0, 0).X);
        if (Environment.GetEnvironmentVariable("HSASSIST_PICTURES") is { Length: > 0 } pictures) desk.Picture(Path.Combine(pictures, "projects.png"));

        string? song = null;
        screen.AskForSong = (_, _) => Task.FromResult(song);
        desk.Click(Primary(desk), 10, 10);
        Answer(desk, "Open the backup from 24 Dec 2026, 18:03?");
        // No song was picked: it is as far as it came.
        Ui.Until(() => Reason(desk, "Both").StartsWith("Its song", StringComparison.Ordinal), "the backup");
        Assert.Empty(opened);
        Assert.Equal("Find its song…", Primary(desk).Content);

        song = desk.Project.AudioPath;
        desk.Click(Primary(desk), 10, 10);
        Ui.Until(() => opened.Count == 1, "the project to open");
        Assert.Equal(folder, opened[0]);
        Assert.Equal("Kick", Reason(desk, "Both"));
        Assert.Equal("Open", Primary(desk).Content);
        Assert.True(File.Exists(Path.Combine(folder, "song.wav")));
    });

    [Fact]
    public void Another_file_than_the_song_is_asked_about_first() => Ui.Run(() =>
    {
        using var desk = new Desk();
        string folder = Project(desk, "Silent", song: false, whole: true), other = Path.Combine(Path.GetDirectoryName(folder)!, "other.wav");
        File.WriteAllBytes(other, [1, 2, 3]);
        var (screen, opened) = Show(desk, "Silent");
        screen.AskForSong = (_, _) => Task.FromResult<string?>(other);
        desk.Click(Primary(desk), 10, 10);
        Ui.Until(() => desk.Window.OwnedWindows.Count == 1, "the question");
        new Hand(desk.Window.OwnedWindows[0]).Press(Key.Escape);
        Ui.Pump(100);
        Assert.Empty(opened);
        Assert.StartsWith("Its song is missing", Reason(desk, "Silent"));
        desk.Click(Primary(desk), 10, 10);
        Answer(desk, "Use this file?");
        Ui.Until(() => opened.Count == 1, "the project to open");
        Assert.Equal(Path.Combine(folder, "other.wav"), RefineFile.Load(Path.Combine(folder, RefineFile.DefaultName)).SongPath);
    });

    [Fact]
    public void One_that_nothing_helps_says_why() => Ui.Run(() =>
    {
        using var desk = new Desk();
        string folder = Project(desk, "Lost", song: true, whole: false);
        Directory.Delete(Path.Combine(folder, "backups"), true);
        var (_, opened) = Show(desk, "Lost");
        Assert.Equal("Its project file is damaged. There is no backup of it.", Reason(desk, "Lost"));
        Assert.Equal("Open", Primary(desk).Content);
        desk.Click(Primary(desk), 10, 10);
        Assert.Equal([folder], opened);                 // the window says it then
    });
}
