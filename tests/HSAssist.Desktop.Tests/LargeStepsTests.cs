using HSAssist.Core.Refinement;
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
        byte[] Text(params string[] states) { With(states).Save(ChainsPath); return File.ReadAllBytes(ChainsPath); }
        byte[] before = Text(first, "AAAA"), after = Text(first, "BBBB"), other = Text(second, "BBBB");
        var one = ProjectHistory.FileText.Of(before, null);
        var two = ProjectHistory.FileText.Of(after, one);
        var three = ProjectHistory.FileText.Of(other, two);
        Assert.Equal(before, Whole(one));
        Assert.Equal(after, Whole(two));
        Assert.Equal(other, Whole(three));
        Assert.False(two.Same(three));
        Assert.True(two.Same(ProjectHistory.FileText.Of(after, null)));
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var (adds, more, last) = (one.Adds(seen), two.Adds(seen), three.Adds(seen));
        Assert.InRange(adds.Disk, StateStore.Large, StateStore.Large * 2L);
        Assert.Equal(0, more.Disk);
        Assert.InRange(last.Disk, StateStore.Large, StateStore.Large * 2L);
        Assert.InRange(adds.Memory + more.Memory + last.Memory, 0, 10_000);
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
        File.Delete(Path.Combine(StateStore.Folder, ChainFile.StateDigest(name) + ".state"));
        Assert.Equal(name, ChainEndpoints.Read(p).Of("snare2").Devices[0].State);
        Assert.Equal(Settings(40, StateStore.Large), StateStore.Bytes(name));
    });

    [Fact]
    public void Undo_goes_back_as_far_as_there_is_room_and_the_files_go_with_the_steps() => Ui.Run(() =>
    {
        using var desk = new Desk();
        string[] states = [.. Enumerable.Range(20, 5).Select(i => StateStore.Keep(Settings(i, StateStore.Large)))];
        desk.AddEffect("snare", "Serum 2", states[0]);
        desk.Studio.History.Reset();
        var most = ProjectHistory.Most;
        ProjectHistory.Most = most with { Disk = StateStore.Large * 5L };          // the settings now and two before them, as text
        try
        {
            foreach (string state in states.Skip(1)) desk.Studio.History.Keep(desk.Folder, [new("snare", "d1", null, state)]);
            Assert.Equal(states[4], desk.Saved("snare"));
            Assert.Equal(3, Directory.GetFiles(StateStore.Folder, "*.step").Length);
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

    /// <summary>Settings may take the place of the last step's without a step of their own: the room and the files are looked after then too.</summary>
    [Fact]
    public void Settings_that_make_no_step_are_counted_and_leave_no_files_behind() => Ui.Run(() =>
    {
        using var desk = new Desk();
        string[] states = [.. Enumerable.Range(50, 5).Select(i => StateStore.Keep(Settings(i, StateStore.Large)))];
        var history = desk.Studio.History;
        void Set(int i) => ChainEndpoints.SetStates(desk.Folder, [new("snare", "d1", null, states[i])]);
        int Files() => Directory.GetFiles(StateStore.Folder, "*.step").Length;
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
        ProjectHistory.Most = most with { Disk = StateStore.Large * 3L };          // the settings now and one before them, as text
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
