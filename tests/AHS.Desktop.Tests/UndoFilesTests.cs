using System.Reflection;
using AHS.Core.IO;
using AHS.Core.Refinement;
using AHS.Plugins;

namespace AHS.Desktop.Tests;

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

    // ---- Another program holds a file ---------------------------------------------------------------

    private static FileStream Shut(string path) => File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    /// <summary>Two edits, each of the automation and the sample trims: (empty), 1, 2.</summary>
    private static (ProjectHistory History, Func<string> Now, string Held) TwoEdits(Desk desk)
    {
        string automation = Put(desk, "automation.json"), clips = Put(desk, "clips.json");
        var history = desk.Studio.History;
        history.Reset();
        for (int i = 1; i <= 2; i++)
        {
            string text = "{" + new string(' ', i) + "}";
            history.Join(() => { AtomicFile.WriteAllText(automation, text); AtomicFile.WriteAllText(clips, text); });
        }
        return (history, () => $"{File.ReadAllText(automation).Length - 2} {File.ReadAllText(clips).Length - 2}", clips);
    }

    [Theory]
    [InlineData("automation.json")]
    [InlineData("clips.json")]
    public void An_undo_while_the_last_edit_cannot_be_read_changes_nothing_and_works_once_it_can(string held) => Ui.Run(() =>
    {
        using var desk = new Desk();
        var (history, now, _) = TwoEdits(desk);
        string third = "{   }";
        foreach (string name in new[] { "automation.json", "clips.json" }) AtomicFile.WriteAllText(Path.Combine(desk.Folder, name), third);
        using (Shut(Path.Combine(desk.Folder, held)))
        {
            Ui.Pump();
            int said = desk.Said.Count;
            Assert.False(history.Undo());
            Assert.False(history.Redo());
            Ui.Pump();
            Assert.Equal(said + 2, desk.Said.Count);
            Assert.True(history.CanUndo);
        }
        Assert.Equal("3 3", now());
        foreach (string step in new[] { "2 2", "1 1", "0 0" }) { Assert.True(history.Undo()); Assert.Equal(step, now()); }
        Assert.False(history.Undo());
        foreach (string step in new[] { "1 1", "2 2", "3 3" }) { Assert.True(history.Redo()); Assert.Equal(step, now()); }
    });

    [Fact]
    public void An_undo_or_redo_that_cannot_write_one_file_touches_none_and_its_step_stays() => Ui.Run(() =>
    {
        using var desk = new Desk();
        var (history, now, held) = TwoEdits(desk);
        string first = Path.Combine(desk.Folder, "automation.json");
        Assert.True(history.Undo());
        long writes = AtomicFile.Version(first);
        // Others may read it, and nobody may replace it.
        using (File.Open(held, FileMode.Open, FileAccess.Read, FileShare.Read)) Assert.False(history.Redo());
        using (File.Open(held, FileMode.Open, FileAccess.Read, FileShare.Read)) Assert.False(history.Undo());
        Assert.Equal(writes, AtomicFile.Version(first));
        Assert.Equal("1 1", now());
        Assert.True(history.Redo());
        Assert.Equal("2 2", now());
        Assert.True(history.Undo());
        Assert.True(history.Undo());
        Assert.Equal("0 0", now());
    });

    /// <summary>What a plug-in's window hands over is a step of its own, but never one with half of the edit before it.</summary>
    [Fact]
    public void Settings_handed_over_while_an_edit_cannot_be_read_do_not_split_it() => Ui.Run(() =>
    {
        using var desk = new Desk();
        string automation = Put(desk, "automation.json");
        desk.AddEffect("snare", "Pro-Q 3", "AAAA");
        desk.Studio.History.Reset();
        desk.AddEffect("kick", "Pro-C 3", "AAAA");
        AtomicFile.WriteAllText(automation, "{ }");
        using (Shut(automation)) desk.Studio.History.Keep(desk.Folder, [new("snare", "d1", null, "BBBB")]);
        bool Edited() => ChainFile.Load(Path.Combine(desk.Folder, ChainFile.DefaultName)).Of("kick").Devices.Count > 0;
        Assert.Equal("BBBB", desk.Saved("snare"));
        int steps = 0;
        while (desk.Studio.History.Undo())
        {
            steps++;
            Assert.Equal(Edited(), File.ReadAllText(automation) == "{ }");
        }
        Assert.InRange(steps, 1, 2);
        Assert.False(Edited());
        Assert.Equal("AAAA", desk.Saved("snare"));
    });

    /// <summary>The undo is done by then: what shows the project waits for the file.</summary>
    [Fact]
    public void An_undo_does_not_look_failed_when_a_file_is_taken_right_after_it() => Ui.Run(() =>
    {
        using var desk = new Desk();
        string automation = Put(desk, "automation.json");
        desk.Studio.History.Reset();
        desk.AddEffect("kick", "Pro-Q 3", "AAAA");
        desk.Studio.History.Commit();
        FileStream? held = null;
        desk.Studio.ProjectChanged += () =>
        {
            if (held is not null) return;
            // Looked at anew, as it has another time.
            File.SetLastWriteTimeUtc(automation, DateTime.UtcNow.AddSeconds(2));
            held = Shut(automation);
        };
        desk.Said.Clear();
        int caught = App.Caught;
        desk.Press(Avalonia.Input.Key.Z, Avalonia.Input.RawInputModifiers.Control);
        Assert.NotNull(held);
        Ui.Pump(700);
        held.Dispose();
        Ui.Pump(1200);
        Assert.Equal(caught, App.Caught);
        Assert.DoesNotContain(desk.Said, s => s.Contains("failed", StringComparison.Ordinal) || s.Contains("wrong", StringComparison.Ordinal));
        Assert.Empty(ChainFile.Load(Path.Combine(desk.Folder, ChainFile.DefaultName)).Of("kick").Devices);
        Assert.True(desk.Studio.Redo());
    });

    /// <summary>A virus scanner looks at the files an undo has just written: the app reads them once it is done.</summary>
    [Fact]
    public void An_undo_waits_for_a_file_that_is_held_right_after_it_was_written() => Ui.Run(() =>
    {
        using var desk = new Desk(midiTracks: 1);
        string midi = Path.Combine(desk.Folder, "midi.json");
        var history = desk.Studio.History;
        history.Reset();
        string before = File.ReadAllText(midi);
        desk.Studio.Midi.Add();
        history.Commit();
        Assert.Equal(2, desk.Studio.Midi.Tracks.Count);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var ready = new ManualResetEventSlim();
        var holder = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                ready.Set();
                try
                {
                    using var file = Shut(midi);
                    if (file.Length != before.Length) continue;
                    Thread.Sleep(1500);
                    return;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        });
        ready.Wait();
        // While it looks, the edit may be one that cannot be read or written just then: it is tried again, as a user would.
        Ui.Until(history.Undo, "the undo", 20);
        stop.Cancel();
        Ui.Until(() => holder.IsCompleted, "the file to be let go of");
        Assert.Single(desk.Studio.Midi.Tracks);
        Assert.Equal(before, File.ReadAllText(midi));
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
