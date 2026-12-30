using HSAssist.Core.Refinement;
using HSAssist.Osu;
using HSAssist.Plugins;
using HSAssist.Server;

namespace HSAssist.Desktop.Tests;

/// <summary>A synth that keeps its samples in its settings: the steps to undo do not each take hundreds of megabytes.</summary>
public sealed class LargeStepsTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"hsassist-steps-{Guid.NewGuid():N}");
    private string ChainsPath => Path.Combine(_folder, ChainFile.DefaultName);

    public LargeStepsTests() => Directory.CreateDirectory(_folder);
    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static byte[] Settings(int seed, int size) { byte[] all = new byte[size]; new Random(seed).NextBytes(all); return all; }

    private static ChainFile With(params string[] states)
    {
        var chains = ChainFile.Empty();
        for (int i = 0; i < states.Length; i++) chains.Lanes[$"lane{i}"] = new([new ChainDevice("d1", "synth.vst3", "c", "Synth", "", states[i])]);
        return chains;
    }

    private static byte[] Whole(ProjectHistory.FileText text) { using var to = new MemoryStream(); text.WriteTo(to); return to.ToArray(); }

    [Fact]
    public void Steps_to_undo_share_them_and_come_back_whole()
    {
        string first = StateStore.Keep(Settings(6, StateStore.Large)), second = StateStore.Keep(Settings(7, StateStore.Large));
        ProjectHistory.FileText Step(ProjectHistory.FileText? earlier, params string[] states)
        {
            With(states).Save(ChainsPath);
            var (text, names) = ChainEndpoints.NamedText(_folder)!.Value;
            return ProjectHistory.FileText.Of(text, earlier, names);
        }
        var one = Step(null, first, "AAAA");
        var two = Step(one, first, "BBBB");
        var three = Step(two, second, "BBBB");
        var saved = new[] { (one, first, "AAAA"), (two, first, "BBBB"), (three, second, "BBBB") };
        foreach (var (step, large, small) in saved)
        {
            With(large, small).Save(ChainsPath);
            byte[] whole = File.ReadAllBytes(ChainsPath);
            File.Delete(ChainsPath);
            ChainEndpoints.PutBack(_folder, Whole(step));
            ChainEndpoints.Written(_folder);
            Assert.Equal(whole, File.ReadAllBytes(ChainsPath));
        }
        Assert.False(two.Same(three));
        Assert.True(two.Same(Step(null, first, "BBBB")));
        var seen = ProjectHistory.FileText.Seen();
        var (adds, more, last) = (one.Adds(seen), two.Adds(seen), three.Adds(seen));
        Assert.Equal(StateStore.Large, adds.Disk);
        Assert.Equal(0, more.Disk);
        Assert.Equal(StateStore.Large, last.Disk);
        Assert.InRange(adds.Memory + more.Memory + last.Memory, 0, 10_000);
    }

    /// <summary>A text that has the names is never taken for the file's own.</summary>
    [Fact]
    public void A_text_with_names_in_it_is_another_than_the_same_as_a_file()
    {
        byte[] text = "{ }"u8.ToArray();
        Assert.False(ProjectHistory.FileText.Of(text, null).Same(ProjectHistory.FileText.Of(text, null, ["@state:x:1"])));
        Assert.True(ProjectHistory.FileText.Of(text, null, []).Same(ProjectHistory.FileText.Of(text, null, ["@state:x:1"])));
    }

    /// <summary>A project's file with many hits, as it is after each of many edits.</summary>
    private static byte[] Hits(IEnumerable<PlacedHit> hits)
    {
        var refine = new RefineFile { InstrumentLanes = [new() { Id = "kick", Type = "kick" }], PlacedOnly = true, AudioHash = "test" };
        refine.Corrections["kick"] = new LaneCorrections { Hits = [.. hits] };
        string file = Path.Combine(Path.GetTempPath(), $"hsassist-hits-{Guid.NewGuid():N}.json");
        refine.Save(file);
        try { return File.ReadAllBytes(file); }
        finally { File.Delete(file); }
    }

    [Fact]
    public void Three_hundred_edits_of_a_large_project_take_little_more_than_one()
    {
        var random = new Random(3);
        var hits = Enumerable.Range(0, 20_000).Select(i => new PlacedHit(i * 0.05 + random.NextDouble() * 0.01, random.NextDouble())).ToList();
        var texts = new List<(ProjectHistory.FileText Kept, byte[] Whole)>();
        for (int i = 0; i < 300; i++)
        {
            // One moved, one added, one deleted, all over the song: what comes after them stands somewhere else in the file.
            int at = random.Next(hits.Count);
            if (i % 3 == 0) hits[at] = hits[at] with { Velocity = random.NextDouble() };
            else if (i % 3 == 1) hits.Insert(at, new PlacedHit(at * 0.05 + 0.02, random.NextDouble()));
            else hits.RemoveAt(at);
            byte[] whole = Hits(hits);
            texts.Add((ProjectHistory.FileText.Of(whole, texts.Count > 0 ? texts[^1].Kept : null), i % 25 == 0 ? whole : []));
        }
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        long first = texts[0].Kept.Adds(seen).Memory, rest = texts.Skip(1).Sum(t => t.Kept.Adds(seen).Memory), size = texts[0].Whole.Length;
        Assert.True(size > 800_000, $"{size}");
        Assert.InRange(first, size, size * 11 / 10);
        Assert.InRange(rest / 299, 1, 40_000);
        foreach (var (kept, whole) in texts.Where(t => t.Whole.Length > 0)) Assert.Equal(whole, Whole(kept));
    }

    [Fact]
    public void Texts_are_cut_and_put_together_again_whatever_is_in_them()
    {
        var random = new Random(5);
        byte[] Bytes(int length, int values) => [.. Enumerable.Range(0, length).Select(_ => (byte)random.Next(values))];
        ProjectHistory.FileText? last = null;
        foreach (byte[] text in new[] { [], [10], Bytes(1024, 256), Bytes(1025, 256), new byte[200_000], Bytes(300_000, 256), Bytes(100_000, 2), "\uFEFF{ \"ä\": 1 }"u8.ToArray() })
        {
            var now = ProjectHistory.FileText.Of(text, last);
            Assert.Equal(text, Whole(now));
            Assert.True(now.Same(ProjectHistory.FileText.Of(text, null)));
            Assert.False(now.Same(last));
            last = now;
        }
    }

    [Fact]
    public void The_oldest_steps_go_when_all_together_take_too_much_memory() => Ui.Run(() =>
    {
        using var desk = new Desk();
        desk.Studio.History.Reset();
        var most = ProjectHistory.Most;
        ProjectHistory.Most = most with { Memory = 1_500_000 };
        try
        {
            // Settings with nothing in common, about 270 KB each.
            string[] states = [.. Enumerable.Range(60, 9).Select(i => Convert.ToBase64String(Settings(i, 200_000)))];
            desk.AddEffect("snare", "Serum 2", states[0]);
            desk.Studio.History.Commit();
            foreach (string state in states.Skip(1)) desk.Studio.History.Keep(desk.Folder, [new("snare", "d1", null, state)]);
            Assert.InRange(desk.Studio.History.Taken.Memory, 500_000, 1_500_000);
            int back = 0;
            while (desk.Studio.History.Undo()) Assert.Equal(states[8 - ++back], desk.Saved("snare"));
            Assert.InRange(back, 1, 7);
        }
        finally { ProjectHistory.Most = most; }
    });

    [Fact]
    public void A_duplicated_track_has_them_and_ones_cleared_away_come_back_from_the_project() => Ui.Run(() =>
    {
        using var desk = new Desk();
        var p = desk.Project;
        string name = StateStore.Keep(Settings(40, StateStore.Large));
        var chains = ChainFile.Empty();
        chains.Lanes["snare"] = new([new ChainDevice("d1", "synth.vst3", "c", "Synth", "", name)]);
        chains.Save(ChainEndpoints.PathOf(p));
        LaneCopy.Copy(p, "snare", "snare2");
        Assert.Equal(name, ChainEndpoints.Read(p).Of("snare2").Devices[0].State);
        ChainEndpoints.Written(desk.Folder);
        File.Delete(Path.Combine(StateStore.Folder, ChainFile.StateDigest(name) + ".state"));
        Assert.Equal(name, ChainEndpoints.Read(p).Of("snare2").Devices[0].State);
        Assert.Equal(Settings(40, StateStore.Large), StateStore.Bytes(name));
    });

    [Fact]
    public void Undo_goes_back_as_far_as_there_is_room() => Ui.Run(() =>
    {
        using var desk = new Desk();
        string[] states = [.. Enumerable.Range(20, 5).Select(i => StateStore.Keep(Settings(i, StateStore.Large)))];
        desk.AddEffect("snare", "Serum 2", states[0]);
        desk.Studio.History.Reset();
        var most = ProjectHistory.Most;
        ProjectHistory.Most = most with { Disk = StateStore.Large * 3L };          // the settings now and two before them
        try
        {
            foreach (string state in states.Skip(1)) desk.Studio.History.Keep(desk.Folder, [new("snare", "d1", null, state)]);
            Assert.Equal(states[4], desk.Saved("snare"));
            Assert.Equal(StateStore.Large * 3L, desk.Studio.History.Taken.Disk);
            Assert.True(desk.Studio.History.Undo());
            Assert.Equal(states[3], desk.Saved("snare"));
            Assert.True(desk.Studio.History.Undo());
            Assert.Equal(states[2], desk.Saved("snare"));
            Assert.False(desk.Studio.History.Undo());
            Assert.True(desk.Studio.History.Redo());
            Assert.True(desk.Studio.History.Redo());
            Assert.Equal(states[4], desk.Saved("snare"));
        }
        finally { ProjectHistory.Most = most; }
    });

    /// <summary>Settings may take the place of the last step's without a step of their own: the room is looked after then too.</summary>
    [Fact]
    public void Settings_that_make_no_step_are_counted() => Ui.Run(() =>
    {
        using var desk = new Desk();
        string[] states = [.. Enumerable.Range(50, 5).Select(i => StateStore.Keep(Settings(i, StateStore.Large)))];
        var history = desk.Studio.History;
        void Set(int i) => ChainEndpoints.SetStates(desk.Folder, [new("snare", "d1", null, states[i])]);
        long Files() => history.Taken.Disk / StateStore.Large;
        desk.AddEffect("snare", "Serum 2", states[0]);
        history.Reset();
        Assert.Equal(1, Files());

        // Aside: no step.
        history.Aside(() => { Set(1); return 0; });
        Assert.Equal(1, Files());
        Assert.False(history.CanUndo);

        // Settings that belong to the edit before them: one step for both.
        history.WithSettings("snare", "d1", () => Set(2));
        history.Keep(desk.Folder, [new("snare", "d1", null, states[3])]);
        Assert.Equal(2, Files());
        Assert.True(history.Undo());
        Assert.Equal(states[1], desk.Saved("snare"));
        Assert.True(history.Redo());
        Assert.Equal(states[3], desk.Saved("snare"));

        // Too much in all: the oldest step goes, though none was added.
        history.Keep(desk.Folder, [new("snare", "d1", null, states[4])]);
        Assert.Equal(3, Files());
        var most = ProjectHistory.Most;
        ProjectHistory.Most = most with { Disk = StateStore.Large * 2L };          // the settings now and one before them
        try
        {
            history.Aside(() => { Set(0); return 0; });
            Assert.Equal(2, Files());
            Assert.True(history.Undo());
            Assert.Equal(states[3], desk.Saved("snare"));
            Assert.False(history.CanUndo);
        }
        finally { ProjectHistory.Most = most; }
    });

    /// <summary>What the project says it has now: before its file has it.</summary>
    private static (string State, bool Bypass) Now(Desk desk) { var d = Chains.Read(desk.Project).Of("snare").Devices[0]; return (d.State, d.Bypass); }

    [Fact]
    public void Undo_and_redo_right_after_edits_go_by_what_was_edited_not_by_the_file() => Ui.Run(() =>
    {
        using var desk = new Desk();
        var history = desk.Studio.History;
        string[] states = [.. Enumerable.Range(100, 3).Select(i => StateStore.Keep(Settings(i, StateStore.Large)))];
        desk.AddEffect("snare", "Serum 2", states[0]);
        history.Reset();
        void Off(bool off) { Chains.ChangeDevice(desk.Project, "snare", "d1", off, null, null); history.Commit(); }
        for (int round = 0; round < 3; round++)
        {
            // Nothing here waits for a save: each of these comes while the ones before it are not in the file.
            Off(true);
            history.Keep(desk.Folder, [new("snare", "d1", null, states[1])]);
            Off(false);
            history.Keep(desk.Folder, [new("snare", "d1", null, states[2])]);
            Assert.Equal((states[2], false), Now(desk));
            (string, bool)[] steps = [(states[1], false), (states[1], true), (states[0], true), (states[0], false)];
            foreach (var step in steps) { Assert.True(desk.Studio.Undo()); Assert.Equal(step, Now(desk)); }
            Assert.False(history.CanUndo);
            foreach (var step in steps.Reverse().Skip(1).Append((states[2], false))) { Assert.True(desk.Studio.Redo()); Assert.Equal(step, Now(desk)); if (round == 1) Ui.Pump(200); }
            Assert.False(history.CanRedo);
            while (history.CanUndo) Assert.True(desk.Studio.Undo());
            if (round == 2) break;
            Assert.Equal(states[0], desk.Saved("snare"));
        }
        // Closed while the last of it is written, and opened again.
        desk.Reopen();
        Assert.Equal((states[0], false), Now(desk));
        Assert.Equal(states[0], desk.Saved("snare"));
    });

    /// <summary>A save that ends is no edit: the redo that is there stays, and playback does not load the project again.</summary>
    [Fact]
    public void Nothing_changes_once_the_file_is_written() => Ui.Run(() =>
    {
        using var desk = new Desk();
        desk.AddEffect("snare", "Serum 2", StateStore.Keep(Settings(103, StateStore.Large)));
        desk.Studio.History.Reset();
        Chains.ChangeDevice(desk.Project, "snare", "d1", true, null, null);
        desk.Studio.History.Commit();
        Assert.True(desk.Studio.Undo());
        string stamps = ProjectHistory.StampsOf(desk.Folder);
        Assert.True(desk.Studio.History.CanRedo);
        ChainEndpoints.Written(desk.Folder);
        Ui.Pump(600);
        Assert.Equal(stamps, ProjectHistory.StampsOf(desk.Folder));
        Assert.True(desk.Studio.History.CanRedo);
        Assert.True(desk.Studio.Redo());
        Assert.True(Now(desk).Bypass);
    });

    [Fact]
    public void Closing_the_app_waits_until_the_last_edit_is_in_the_file() => Ui.Run(() =>
    {
        string state = StateStore.Keep(Settings(104, StateStore.Large)), folder;
        using (var desk = new Desk())
        {
            folder = desk.Folder;
            desk.AddEffect("snare", "Serum 2", "AAAA");
            Chains.Load(desk.Project);
            ChainEndpoints.SetStates(folder, [new("snare", "d1", null, state)]);
        }
        Assert.Equal(state, ChainFile.Load(Path.Combine(folder, ChainFile.DefaultName)).Of("snare").Devices[0].State);
    });

    /// <summary>One of an undo's files cannot be written: none is changed, it is said, and the same undo works once it can.</summary>
    [Fact]
    public void An_undo_that_cannot_be_written_changes_nothing() => Ui.Run(() =>
    {
        using var desk = new Desk();
        var p = desk.Project;
        string state = StateStore.Keep(Settings(105, StateStore.Large)), clips = Path.Combine(desk.Folder, "clips.json");
        desk.AddEffect("snare", "Serum 2", state);
        ClipEndpoints.Save(p, "kick", new SampleTrim { GainDb = -3 });
        desk.Studio.History.Reset();
        desk.Studio.History.Join(() =>
        {
            p.SetLevels(new() { ["kick"] = 0.25 });
            Chains.ChangeDevice(p, "snare", "d1", true, null, null);
            File.Delete(clips);
        });
        string before = File.ReadAllText(p.RefinePath);
        Directory.CreateDirectory(Path.Combine(clips, "in the way"));
        Assert.False(desk.Studio.Undo());
        Ui.Pump();
        Assert.Contains(desk.Said, s => s.StartsWith("Undo failed: ", StringComparison.Ordinal));
        Assert.Equal(before, File.ReadAllText(p.RefinePath));
        Assert.Equal((state, true), Now(desk));
        Assert.Empty(Directory.GetFiles(desk.Folder, "*.tmp"));
        Directory.Delete(clips, recursive: true);
        Assert.True(desk.Studio.Undo());
        Assert.Equal((state, false), Now(desk));
        Assert.True(File.Exists(clips));
        Assert.NotEqual(0.25, desk.Studio.LevelOf("kick"));
        Assert.True(desk.Studio.Redo());
        Assert.Equal((state, true), Now(desk));
        Assert.False(File.Exists(clips));
        Assert.Equal(0.25, desk.Studio.LevelOf("kick"));
    });

    /// <summary>Settings that only a step has are in use: they are not the ones that go when the app's folder is full.</summary>
    [Fact]
    public void Settings_of_a_step_stay_in_use() => Ui.Run(() =>
    {
        using var desk = new Desk();
        string first = StateStore.Keep(Settings(106, StateStore.Large)), second = StateStore.Keep(Settings(107, StateStore.Large));
        string file = Path.Combine(StateStore.Folder, ChainFile.StateDigest(first) + ".state");
        desk.AddEffect("snare", "Serum 2", first);
        desk.Studio.History.Reset();
        desk.Studio.History.Keep(desk.Folder, [new("snare", "d1", null, second)]);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-9));
        desk.Studio.History.Hold(always: true);
        Assert.InRange(File.GetLastWriteTimeUtc(file), DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(1));
    });

    /// <summary>Playback's plug-in has the settings it told already: the arrangement after it names them, and does not bring them.</summary>
    [Fact]
    public void The_host_gets_a_name_and_not_the_settings() => Ui.Run(() =>
    {
        using var desk = new Desk();
        desk.AddEffect("snare", "Serum 2");
        string state = StateStore.Keep(Settings(30, StateStore.Large));
        desk.OpenWindow("snare");
        desk.Turn("snare", state);
        Ui.Until(() => desk.Saved("snare") == state, "the settings in the project");
        Ui.Until(() => desk.HostLog().Any(l => l.StartsWith("load", StringComparison.Ordinal) && l.Contains($"snare/d1={state}")), "the arrangement with them");
        Assert.All(desk.HostLog(), l => Assert.True(l.Length < 2000));
    });
}
