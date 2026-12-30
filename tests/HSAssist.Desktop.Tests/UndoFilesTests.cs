using System.Reflection;
using HSAssist.Core.IO;
using HSAssist.Core.Refinement;
using HSAssist.Plugins;

namespace HSAssist.Desktop.Tests;

/// <summary>A project's file that can't be seen for a moment is not a deleted one: undo never takes it away.</summary>
public sealed class UndoFilesTests
{
    public static TheoryData<string> Names() { var all = new TheoryData<string>(); foreach (string name in ProjectHistory.Files) all.Add(name); return all; }

    /// <summary>The file has something in it, as its own saves write it.</summary>
    private static string Put(Desk desk, string name)
    {
        string path = Path.Combine(desk.Folder, name);
        if (name == ChainFile.DefaultName) desk.AddEffect("snare", "Pro-Q 3", "AAAA");
        else if (name != RefineFile.DefaultName) AtomicFile.WriteAllText(path, name is "midi.json" ? "{\"tracks\":[]}" : name is "timing.json" or "automation.json" or "clips.json" ? "{}" : "[]");
        Assert.True(File.Exists(path));
        return path;
    }

    /// <summary>A save of the file as it is. Windows takes the old one away and puts the new one there: here that instant lasts, and <paramref name="then"/> comes in it.</summary>
    private static void WhileReplaced(string path, Action then)
    {
        using var gone = new ManualResetEventSlim();
        Task save;
        if (Path.GetFileName(path) == ChainFile.DefaultName)
        {
            var chains = ChainFile.Load(path);
            save = Task.Run(() => chains.SaveLate(path, wanted: () => { File.Delete(path); gone.Set(); Thread.Sleep(150); return true; }, done: () => { }));
        }
        else
        {
            string made = path + ".made";
            File.Copy(path, made);
            var replace = typeof(AtomicFile).GetMethod("Replace", BindingFlags.Static | BindingFlags.NonPublic, [typeof(string), typeof(string), typeof(Action<string, string>)])!;
            save = Task.Run(() => replace.Invoke(null, [made, path, (Action<string, string>)((from, to) => { File.Delete(to); gone.Set(); Thread.Sleep(150); File.Move(from, to); })]));
        }
        Assert.True(gone.Wait(TimeSpan.FromSeconds(10)));
        Assert.False(File.Exists(path));
        then();
        Assert.True(save.Wait(TimeSpan.FromSeconds(10)));
        Assert.True(File.Exists(path));
    }

    [Theory, MemberData(nameof(Names))]
    public void A_file_that_is_being_replaced_as_an_edit_is_taken_in_is_not_a_deleted_one(string name) => Ui.Run(() =>
    {
        using var desk = new Desk();
        string path = Put(desk, name);
        var history = desk.Studio.History;
        history.Reset();
        WhileReplaced(path, history.Commit);
        history.Commit();
        Assert.False(history.CanUndo);          // written again, not changed
        Assert.True(File.Exists(path));
    });

    [Theory, MemberData(nameof(Names))]
    public void Nor_is_one_that_is_being_replaced_as_the_project_opens(string name) => Ui.Run(() =>
    {
        using var desk = new Desk();
        string path = Put(desk, name);
        var history = desk.Studio.History;
        WhileReplaced(path, history.Reset);
        history.Commit();
        Assert.False(history.CanUndo);
        Assert.True(File.Exists(path));
    });

    [Fact]
    public void Files_that_cannot_be_read_as_the_project_opens_are_taken_in_later() => Ui.Run(() =>
    {
        using var desk = new Desk();
        string path = Put(desk, "automation.json"), before = File.ReadAllText(path);
        var history = desk.Studio.History;
        using (File.Open(Path.Combine(desk.Folder, RefineFile.DefaultName), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) history.Reset();
        history.Commit();
        Assert.False(history.CanUndo);
        AtomicFile.WriteAllText(path, "{\"lanes\":{}}");
        history.Commit();
        Assert.True(history.Undo());
        Assert.Equal(before, File.ReadAllText(path));
        Assert.False(history.Undo());
    });

    [Fact]
    public void A_project_on_a_drive_that_is_gone_for_a_moment_has_no_step_without_its_files() => Ui.Run(() =>
    {
        using var desk = new Desk();
        Put(desk, "automation.json");
        var history = desk.Studio.History;
        history.Reset();
        Directory.Move(desk.Folder, desk.Folder + " away");
        try { history.Commit(); }
        finally { Directory.Move(desk.Folder + " away", desk.Folder); }
        history.Commit();
        Assert.False(history.CanUndo);
    });

    /// <summary>It looks many times a second: one that went on after its window was closed would take the time of those opened later.</summary>
    [Fact]
    public void Once_AHS_is_closed_nothing_looks_at_the_files_any_more_and_the_last_changes_are_in_them() => Ui.Run(() =>
    {
        var desk = new Desk();
        string path = Put(desk, "automation.json");
        desk.AddEffect("snare", "Pro-Q 3", "UzA=");
        desk.OpenWindow("snare");
        var history = desk.Studio.History;
        history.Reset();
        AtomicFile.WriteAllText(path, "{\"lanes\":{}}");
        Ui.Until(() => history.CanUndo, "the look at the files");
        history.Reset();

        desk.Project.SetLevels(new() { ["kick"] = 0.25 });
        desk.Turn("snare", "UzE=", asked: "tell");
        desk.Dispose();
        Assert.Equal(0.25, RefineFile.Load(Path.Combine(desk.Folder, RefineFile.DefaultName)).Levels!["kick"]);
        Assert.Equal("UzE=", desk.Saved("snare"));

        using var next = new Desk();
        next.Studio.History.Reset();
        history.Reset();
        AtomicFile.WriteAllText(path, "{}");
        AtomicFile.WriteAllText(Path.Combine(next.Folder, "automation.json"), "{}");
        Ui.Until(() => next.Studio.History.CanUndo, "the look at the files of the one that is open");
        Ui.Pump(600);
        Assert.False(history.CanUndo);
    });
}
