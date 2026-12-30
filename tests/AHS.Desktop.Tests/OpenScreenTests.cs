using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using AHS.Core.Refinement;
using AHS.Server;

namespace AHS.Desktop.Tests;

/// <summary>The list of projects with some that do not open: paler, with the reason, and one double-click away from what helps.</summary>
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
        Ui.Until(() => Entries(desk).All(e => e.Looked), "the projects' files");
        Pick(desk, select);
        return (screen, opened);
    }

    private static ListBox List(Desk desk) => desk.Seen<ListBox>().Single();
    private static IEnumerable<OpenScreen.Entry> Entries(Desk desk) => List(desk).Items.Cast<OpenScreen.Entry>();
    private static void Pick(Desk desk, string name) { List(desk).SelectedItem = Entries(desk).Single(e => e.Project.Name == name); Ui.Pump(50); }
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
        Assert.Equal((FontWeight.Normal, FontWeight.SemiBold), (desk.Seen<TextBlock>().Single(t => t.Text == "Both").FontWeight, desk.Seen<TextBlock>().Single(t => t.Text == "Whole").FontWeight));
        Assert.Equal("Open its backup…", Primary(desk).Content);
        Assert.True(desk.At(desk.Seen<CheckBox>().Single(), 0, 0).X + desk.Seen<CheckBox>().Single().Bounds.Width < desk.At(desk.Seen<Button>().Single(b => b.Content as string == "Rename…"), 0, 0).X);
        if (Environment.GetEnvironmentVariable("AHS_PICTURES") is { Length: > 0 } pictures) { desk.Picture(Path.Combine(pictures, "projects.png")); Pick(desk, "Whole"); desk.Picture(Path.Combine(pictures, "projects-whole.png")); Pick(desk, "Both"); }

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

    /// <summary>Regression: a damaged project's name and date were drawn at less than half their strength, 2.4 to 1 on the selected row.</summary>
    [Fact]
    public void Every_text_of_a_project_reads_selected_or_not_and_a_damaged_one_looks_different() => Ui.Run(() =>
    {
        using var desk = new Desk();
        Project(desk, "Broken", song: true, whole: false);
        Project(desk, "Whole", song: true, whole: true);
        Show(desk, "Whole");
        var seen = new Dictionary<(string, bool), Color>();
        foreach (string selected in new[] { "Whole", "Broken" })
        {
            Pick(desk, selected);
            foreach (var row in List(desk).GetRealizedContainers().Cast<ListBoxItem>())
            {
                // The mouse is on it, or it is not.
                foreach (bool over in new[] { false, true })
                {
                    desk.Move(over ? desk.At(row, 200, 10) : new(5, 300));
                    Assert.Equal(over, row.IsPointerOver);
                    foreach (var text in row.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Text is { Length: > 1 }))
                    {
                        Assert.All(text.GetVisualAncestors().Prepend(text), v => Assert.Equal(1, v.Opacity));
                        Assert.True(TextTests.Faint(text) is null, $"{Look.Theme.Id}, \"{text.Text}\" with {selected} selected: {TextTests.Faint(text)}");
                        if (!over) seen[(text.Text!, row.IsSelected)] = ((ISolidColorBrush)text.Foreground!).Color;
                    }
                }
            }
        }
        Assert.Equal((Look.Ink, Look.OnAccent), (seen[("Whole", false)], seen[("Whole", true)]));
        Assert.Equal((Look.InkMuted, Look.OnAccent), (seen[("Broken", false)], seen[("Broken", true)]));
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

    /// <summary>The names are there at once, and what the files say comes into its row: none changes its place, its height or its selection.</summary>
    [Fact]
    public void The_names_are_there_at_once_and_no_row_moves_when_the_rest_comes() => Ui.Run(() =>
    {
        using var desk = new Desk();
        for (int i = 0; i < 6; i++)
        {
            string folder = Project(desk, $"P{i}", song: i != 2, whole: i != 3);
            File.SetLastWriteTimeUtc(Path.Combine(folder, RefineFile.DefaultName), new DateTime(2026, 12, 1 + i, 0, 0, 0, DateTimeKind.Utc));
        }
        // Its project file is gone: it stands where its backup's time says.
        string gone = Project(desk, "Gone", song: true, whole: false);
        File.Delete(Path.Combine(gone, RefineFile.DefaultName));
        var screen = new OpenScreen(desk.Studio, _ => { }, () => { }, () => { });
        string[] at = [.. ((ListBox)((StackPanel)screen.Child!).Children[1]).Items.Cast<OpenScreen.Entry>().Select(e => e.Project.Name)];
        Assert.Equal(["Gone", "P5", "P4", "P3", "P2", "P1", "P0"], at.Where(n => n != Path.GetFileName(desk.Folder)));
        desk.Window.Content = screen;
        desk.Window.UpdateLayout();
        List<(string, double, double)> Rows() => [.. List(desk).GetRealizedContainers().Select(c => (((OpenScreen.Entry)((ListBoxItem)c).Content!).Project.Folder, c.Bounds.Y, c.Bounds.Height))];
        var before = Rows();
        Assert.Contains(Entries(desk), e => !e.Looked);
        Pick(desk, "P4");
        Ui.Until(() => Entries(desk).All(e => e.Looked), "the projects' files");
        Ui.Pump(50);
        Assert.Equal(before, Rows());
        Assert.Equal("P4", ((OpenScreen.Entry)List(desk).SelectedItem!).Project.Name);
        Assert.StartsWith("Its song is missing", Reason(desk, "P2"));
        Assert.Equal("Its project file is damaged.", Reason(desk, "P3"));
        Assert.Equal("Its project file is missing.", Reason(desk, "Gone"));
        Assert.Equal("Kick", Reason(desk, "P4"));
    });

    /// <summary>Opened before its files were read: they are read first, so what helps is offered all the same.</summary>
    [Fact]
    public void Enter_right_after_the_list_appears_knows_what_the_project_needs() => Ui.Run(() =>
    {
        using var desk = new Desk();
        string folder = Project(desk, "Early", song: false, whole: true);
        File.SetLastWriteTimeUtc(Path.Combine(folder, RefineFile.DefaultName), DateTime.UtcNow.AddMinutes(1));
        var opened = new List<string>();
        int asked = 0;
        var screen = new OpenScreen(desk.Studio, opened.Add, () => { }, () => { }) { AskForSong = (_, _) => { asked++; return Task.FromResult<string?>(null); } };
        desk.Window.Content = screen;
        desk.Window.UpdateLayout();
        List(desk).SelectedIndex = 0;
        Assert.False(Entries(desk).First().Looked);
        List(desk).RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        Ui.Until(() => asked == 1, "the question for its song");
        Assert.Empty(opened);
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
