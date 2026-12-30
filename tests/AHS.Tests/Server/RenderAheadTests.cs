using System.Diagnostics;
using AHS.Core.Audio;
using AHS.Core.Beats;
using AHS.Core.Drums;
using AHS.Core.Pipeline;
using AHS.Core.Refinement;
using AHS.Core.Separation;
using AHS.Osu;
using AHS.Plugins;
using AHS.Server;
using AHS.Server.Playback;

namespace AHS.Tests.Server;

/// <summary>An export's notes rendered several at once: the same export as one at a time, whatever the plug-ins do. The hosts are the stand-in.</summary>
public sealed class RenderAheadTests : IDisposable
{
    private const string Difficulty = "A - T (c) [Normal].osu";
    private const long GB = 1L << 30;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ahs-ahead-" + Guid.NewGuid().ToString("N"));
    private readonly PluginService _plugins = new() { HostExe = Path.Combine(AppContext.BaseDirectory, "AHS.StandInHost.exe") };
    private string Mapset => Path.Combine(_root, "Songs", "1 Made up");

    public RenderAheadTests()
    {
        Directory.CreateDirectory(Mapset);
        string objects = string.Concat(Enumerable.Range(1, 40).Select(i => $"256,192,{i * 250},1,0,0:0:0:0:\n"));
        File.WriteAllText(Path.Combine(Mapset, Difficulty), ("""
            osu file format v14

            [General]
            AudioFilename: audio.mp3
            SampleSet: Drum
            Mode: 0

            [Metadata]
            Title:T
            Artist:A
            Creator:c
            Version:Normal

            [Difficulty]
            HPDrainRate:5
            CircleSize:4
            OverallDifficulty:8
            ApproachRate:9
            SliderMultiplier:1.4
            SliderTickRate:1

            [Events]

            [TimingPoints]
            0,500,4,3,1,100,1,0

            [HitObjects]

            """ + objects).ReplaceLineEndings("\r\n"));
        // The tests say how much memory there is, whatever this computer has.
        (_plugins.Limits.Most, _plugins.Limits.FreeMemory, _plugins.Limits.FirstGuess) = (4, () => 64 * GB, GB / 4);
    }

    public void Dispose()
    {
        _plugins.Dispose();
        Assert.Empty(Hosts());
        Directory.Delete(_root, recursive: true);
    }

    /// <summary>A project with one MIDI track (or one for each plug-in) that plays these notes a quarter second apart.</summary>
    private ProjectSession Open(string name, IEnumerable<int> notes, int ms = 60, params string[] plugins)
    {
        if (plugins.Length == 0) plugins = ["synth"];
        string folder = Path.Combine(_root, name);
        Directory.CreateDirectory(folder);
        var silence = new AudioBuffer(8000, [new float[8000 * 16], new float[8000 * 16]]);
        var grid = new BeatGrid(Enumerable.Range(0, 33).Select(i => i * 0.5).ToList(), 4, [new TempoSegment(0, 32, 0.5, true, 0)], 16);
        var result = new DrumPipelineResult
        {
            Mix = silence, Beats = null!, MemberDrumStems = new Dictionary<string, AudioBuffer>(), DrumStem = silence,
            Kit = new StemSet([new("kick", silence)]), Alignment = new GridAlignment(grid, 0, 0, "test"),
            TranscribedHits = [], Timings = [],
        };
        AudioFile.WriteWav(Path.Combine(_root, "song.wav"), silence);
        var p = ProjectSession.FromResult(Path.Combine(_root, "song.wav"), folder, result, new RefineFile { PlacedOnly = true, AudioHash = "test" }, new StemCache(Path.Combine(_root, "stems")));
        var chains = ChainEndpoints.Load(p);
        var tracks = new List<MidiTrack>();
        foreach (string plugin in plugins)
        {
            string file = Path.Combine(_root, plugin + ".vst3");
            if (!File.Exists(file)) File.WriteAllText(file, "");
            var track = new MidiTrack($"m{tracks.Count + 1}", plugin, [new("c1", 0, 16, [.. notes.Select((n, i) => new MidiNote(0.25 * (i + 1), 0.1, n, 0.8))])]);
            tracks.Add(track);
            chains.Lanes[track.Lane] = new LaneChain([]) { Instrument = new ChainDevice("i" + tracks.Count, file, "c", "Synth" + tracks.Count, "", "Sw=="), WarmupMs = ms };
        }
        MidiTracks.SaveAll(p, tracks);
        chains.Save(ChainEndpoints.PathOf(p));
        OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p) with { MapsetFolder = Mapset, Difficulties = [Difficulty] });
        return p;
    }

    private ApplyPlan DryRun(ProjectSession p, CancellationToken cancel = default, ExportProgress? progress = null) => OsuEndpoints.DryRun(p, _plugins, progress, cancel).Plan;

    private static string Work(ProjectSession p) => OsuEndpoints.WorkFolder(p);

    /// <summary>All an export leaves in its folder (names and contents) and says.</summary>
    private static List<string> Outcome(ProjectSession p, ApplyPlan plan) =>
        [.. Directory.EnumerateFiles(Work(p), "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
               .Select(f => $"{Path.GetRelativePath(Work(p), f)} {(f.EndsWith(".same", StringComparison.Ordinal) ? Path.GetFileName(File.ReadAllText(f)) : f.EndsWith(".json", StringComparison.Ordinal) ? "" : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f))))}"),
         .. plan.Files.Select(f => $"{f.Name} {f.Action} {f.Kind}"), .. plan.Warnings.Select(w => $"{w}")];

    private List<(int Process, bool Begin, int Note)> Renders()
    {
        return [.. Lines("renders.log").Select(l => l.Split(' ')).Select(l => (int.Parse(l[0]), l[1] == "begin", int.Parse(l[2])))];
    }

    /// <summary>One of the stand-in's logs, which it may be writing just now.</summary>
    private string[] Lines(string name)
    {
        string log = Path.Combine(_root, name);
        for (int i = 0; File.Exists(log); i++)
            try { return File.ReadAllLines(log); }
            catch (IOException) when (i < 200) { Thread.Sleep(5); }
        return [];
    }

    private void Forget() => File.Delete(Path.Combine(_root, "renders.log"));

    private int MostAtOnce()
    {
        int now = 0, most = 0;
        foreach (var (_, begin, _) in Renders()) most = Math.Max(most, now += begin ? 1 : -1);
        return most;
    }

    /// <summary>The processes that rendered here and still run.</summary>
    private List<int> Hosts()
    {
        var left = Hosts2();
        if (left.Count > 0 && Environment.GetEnvironmentVariable("AHS_MEASURED") is { Length: > 0 } file)
        {
            var clock = Stopwatch.StartNew();
            var say = new List<string> { $"now {DateTime.Now:HH:mm:ss.fff}, renders.log written {File.GetLastWriteTime(Path.Combine(_root, "renders.log")):HH:mm:ss.fff}, its processes {string.Join(' ', Renders().Select(r => r.Process).Distinct())}" };
            foreach (int id in left)
                try { using var process = Process.GetProcessById(id); say.Add($"  {id} {process.ProcessName} started {process.StartTime:HH:mm:ss.fff}"); }
                catch (Exception e) { say.Add($"  {id} {e.GetType().Name}"); }
            while (Hosts2().Count > 0 && clock.ElapsedMilliseconds < 10_000) Thread.Sleep(5);
            say.Add($"  gone after {clock.ElapsedMilliseconds} ms");
            lock (typeof(Process)) File.AppendAllLines(file + ".hosts.txt", say);
        }
        return left;
    }

    private List<int> Hosts2() => [.. Renders().Select(r => r.Process).Distinct().Where(id =>
    {
        try { using var process = Process.GetProcessById(id); return !process.HasExited && process.ProcessName.Contains("StandIn"); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return false; }
    })];

    private static string Ahead(ProjectSession p) => Path.Combine(Work(p), SampleBouncer.Folder, "ahead");

    private static void NothingIsLeftOf(ProjectSession p)
    {
        Assert.Empty(Directory.GetFiles(Work(p), "*.float.wav", SearchOption.AllDirectories));
        Assert.False(Directory.Exists(Ahead(p)));
    }

    /// <summary>After an export that did not end: at most finished notes for the next one.</summary>
    private static void NothingIsHalfDoneIn(ProjectSession p)
    {
        var waiting = Directory.Exists(Ahead(p)) ? Directory.GetFiles(Ahead(p)) : [];
        Assert.Equal(waiting, Directory.GetFiles(Work(p), "*.float.wav*", SearchOption.AllDirectories));
        Assert.All(waiting.Where(f => f.EndsWith(".wav", StringComparison.Ordinal)), f => Assert.Contains(f + ".json", waiting));
        Assert.Equal(0, waiting.Length % 2);
    }

    private static readonly int[] Notes = [.. Enumerable.Range(40, 12), 40, 41];         // two of them twice

    [Fact]
    public void Several_at_once_give_the_same_export_as_one_at_a_time()
    {
        _plugins.Limits.Most = 1;
        var one = Open("one", Notes, 60, "synth", "other");
        var before = Outcome(one, DryRun(one));
        Assert.Equal(1, MostAtOnce());
        int rendered = Renders().Count;
        Forget();
        _plugins.Limits.Most = 4;
        var many = Open("many", Notes, 60, "synth", "other");
        var after = Outcome(many, DryRun(many));
        Assert.Equal(before, after);
        Assert.InRange(MostAtOnce(), 2, 4);
        Assert.Equal(rendered, Renders().Count);                    // each note once
        NothingIsLeftOf(many);
        Forget();
        DryRun(many);                                               // all there: nothing starts
        Assert.Empty(Renders());
    }

    [Theory, InlineData("one-exit"), InlineData("one-fail"), InlineData("one-silent"), InlineData("one-hang")]
    public void A_plugin_that_only_works_alone_is_rendered_one_at_a_time_from_then_on(string plugin)
    {
        _plugins.Limits.Most = 1;
        var one = Open("one", Notes, 60, plugin, "synth");
        var before = Outcome(one, DryRun(one));
        Forget();
        (_plugins.Limits.Most, _plugins.Limits.NoteLimit) = (4, TimeSpan.FromSeconds(1.5));
        var many = Open("many", Notes, 60, plugin, "synth");
        Assert.Equal(before, Outcome(many, DryRun(many)));
        NothingIsLeftOf(many);
        Forget();
        var next = Open("next", Notes.Select(n => n + 20), 60, plugin);
        DryRun(next);
        Assert.Equal(1, MostAtOnce());
        Assert.Single(Renders().Select(r => r.Process).Distinct());
    }

    [Theory, InlineData(1), InlineData(2)]
    public void A_note_that_fails_by_itself_too_ends_the_export_as_before(int bad)
    {
        int[] notes = [40, 41, bad, 42, 43, 44];
        _plugins.Limits.Most = 1;
        string before = Assert.Throws<InvalidOperationException>(() => DryRun(Open("one", notes))).Message;
        _plugins.Limits.Most = 4;
        var p = Open("many", notes);
        Assert.Equal(before, Assert.Throws<InvalidOperationException>(() => DryRun(p)).Message);
        NothingIsHalfDoneIn(p);
    }

    [Fact]
    public async Task Cancel_stops_every_host_and_leaves_nothing_half_done()
    {
        var p = Open("many", Enumerable.Range(40, 30), 3000);
        using var cancel = new CancellationTokenSource();
        var export = Task.Run(() => DryRun(p, cancel.Token));
        Assert.True(SpinWait.SpinUntil(() => MostAtOnce() >= 3, TimeSpan.FromSeconds(20)));
        var clock = Stopwatch.StartNew();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => export);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2.5), $"{clock.Elapsed}");        // not the notes' 3 s
        Assert.Empty(Hosts());
        NothingIsHalfDoneIn(p);
        Assert.False(_plugins.Limits.Alone(new(Path.Combine(_root, "synth.vst3"), "c", "")));
    }

    /// <summary>Regression: a plug-in that hangs while it is loaded held the export for good. One by one the first to meet it is the question whether it plays one note at a time.</summary>
    [Theory, InlineData(1), InlineData(4)]
    public async Task Cancel_ends_an_export_whose_plugin_never_loads(int most)
    {
        (_plugins.Limits.Most, _plugins.Limits.StopLimit) = (most, TimeSpan.FromSeconds(0.5));
        var p = Open("many", Notes, 60, "Endless", "synth");
        PluginSlow? slow = null;
        _plugins.Slow += now => slow = now;
        using var cancel = new CancellationTokenSource();
        var export = Task.Run(() => DryRun(p, cancel.Token));
        Assert.True(SpinWait.SpinUntil(() => slow is not null, TimeSpan.FromSeconds(20)));
        Assert.Equal("Endless", slow!.Name);
        var clock = Stopwatch.StartNew();
        _ = export.ContinueWith(_ => clock.Stop(), TaskContinuationOptions.ExecuteSynchronously);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => export.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"{clock.Elapsed}");
        Assert.Null(slow);
        Assert.Empty(Hosts());
        NothingIsHalfDoneIn(p);
    }

    [Theory, InlineData(1), InlineData(4)]
    public async Task A_plugin_the_user_does_not_wait_for_ends_the_export_and_is_named(int most)
    {
        _plugins.Limits.Most = most;
        var p = Open("many", Notes, 60, "synth", "Endless");
        PluginSlow? slow = null;
        _plugins.Slow += now => slow = now;
        var export = Task.Run(() => DryRun(p));
        Assert.True(SpinWait.SpinUntil(() => slow is not null, TimeSpan.FromSeconds(20)));
        Assert.True(_plugins.StopSlow(slow!));
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => export.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal("Endless was stopped after 30 s of loading. Turn it off or try again.", e.Message);
        Assert.Null(slow);
        Assert.Empty(Hosts());
        NothingIsHalfDoneIn(p);
        // It says nothing about how the plug-in does beside others.
        Assert.False(_plugins.Limits.Alone(new(Path.Combine(_root, "Endless.vst3"), "c", "")));
    }

    [Fact]
    public async Task After_a_cancel_the_next_export_uses_the_notes_that_were_finished()
    {
        _plugins.Limits.Most = 1;
        var one = Open("one", Notes, 60, "large", "synth");
        var before = Outcome(one, DryRun(one));
        Forget();
        _plugins.Limits.Most = 4;
        // The export waits for its first track, whose notes have no room beside the other's: those get done ahead of it.
        _plugins.Limits.Needed(new RenderDevice(Path.Combine(_root, "large.vst3"), "c", "Sw=="), 20 * GB);
        var p = Open("many", Notes, 60, "large", "synth");
        using var cancel = new CancellationTokenSource();
        var export = Task.Run(() => DryRun(p, cancel.Token));
        Assert.True(SpinWait.SpinUntil(() => Renders().Count(r => !r.Begin) >= 6, TimeSpan.FromSeconds(20)));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => export);
        Assert.Empty(Hosts());
        var waiting = Directory.GetFiles(Ahead(p), "*.wav");
        Assert.NotEmpty(waiting);
        NothingIsHalfDoneIn(p);
        int done = Renders().Count(r => !r.Begin);
        Assert.Equal(before, Outcome(p, DryRun(p)));
        Assert.True(Renders().Count(r => !r.Begin) - done <= 2 * Notes.Length - waiting.Length);
        NothingIsLeftOf(p);
    }

    [Fact]
    public void A_note_that_was_not_needed_after_all_does_not_stay()
    {
        var p = Open("many", [40, 41, 42, 40, 41, 42, 40, 41, 42]);                      // at other places in the bar, with the same sound
        DryRun(p);
        string notes = Path.Combine(Work(p), SampleBouncer.Folder, "notes");
        Assert.NotEmpty(Directory.GetFiles(notes, "*.same"));
        foreach (string f in Directory.GetFiles(notes, "*.flac")) File.Delete(f);
        DryRun(p);
        NothingIsLeftOf(p);
    }

    [Fact]
    public async Task Closing_the_app_during_an_export_leaves_no_host()
    {
        var p = Open("many", Enumerable.Range(40, 30), 3000);
        var export = Task.Run(() => DryRun(p));
        Assert.True(SpinWait.SpinUntil(() => MostAtOnce() >= 3, TimeSpan.FromSeconds(20)));
        _plugins.Dispose();
        await Assert.ThrowsAnyAsync<Exception>(() => export);
        Assert.Empty(Hosts());
    }

    [Fact]
    public void Without_memory_to_spare_it_is_one_at_a_time_in_the_apps_own_host()
    {
        _plugins.Limits.FreeMemory = () => _plugins.Limits.Reserve + 10;
        var p = Open("many", Notes);
        DryRun(p);
        Assert.Equal(1, MostAtOnce());
        Assert.Single(Renders().Select(r => r.Process).Distinct());
    }

    [Fact]
    public void Only_as_many_run_as_there_is_room_for()
    {
        _plugins.Limits.FirstGuess = 2 * GB;
        _plugins.Limits.FreeMemory = () => _plugins.Limits.Reserve + 5 * GB;             // two, and one more once the stand-in proves small
        _plugins.Limits.Budget = 5 * GB;
        var synth = new RenderDevice(Path.Combine(_root, "synth.vst3"), "c", "Sw==");
        _plugins.Limits.Needed(synth, 2 * GB);
        DryRun(Open("many", Notes));
        Assert.Equal(2, MostAtOnce());
    }

    [Fact]
    public void The_first_note_of_a_sound_shows_what_it_needs_before_others_start()
    {
        DryRun(Open("many", Notes, 100));
        var renders = Renders();
        Assert.False(renders[1].Begin);
        Assert.InRange(MostAtOnce(), 2, 4);
        // A small sound says nothing about another one of the same synth.
        var other = new RenderDevice(Path.Combine(_root, "synth.vst3"), "c", "another");
        Assert.Equal(_plugins.Limits.FirstGuess, _plugins.Limits.Need(other));
        _plugins.Limits.Needed(other with { State = "large" }, 5 * GB);
        Assert.Equal(5 * GB, _plugins.Limits.Need(other));
    }

    [Fact]
    public void A_sound_that_needs_much_waits_and_the_others_go_on()
    {
        _plugins.Limits.Needed(new RenderDevice(Path.Combine(_root, "large.vst3"), "c", "Sw=="), 20 * GB);
        _plugins.Limits.Most = 1;
        var one = Open("one", Notes, 60, "large", "synth");
        var before = Outcome(one, DryRun(one));
        Forget();
        _plugins.Limits.Most = 4;
        var many = Open("many", Notes, 60, "large", "synth");
        Assert.Equal(before, Outcome(many, DryRun(many)));
        Assert.InRange(MostAtOnce(), 2, 4);
    }

    [Fact]
    public void When_memory_runs_low_notes_are_given_up_and_rendered_later()
    {
        _plugins.Limits.Most = 1;
        var one = Open("one", Notes, 400);
        var before = Outcome(one, DryRun(one));
        Forget();
        _plugins.Limits.Most = 4;
        bool low = false;
        _plugins.Limits.FreeMemory = () => (low |= MostAtOnce() >= 3) ? GB : 64 * GB;
        var many = Open("many", Notes, 400);
        Assert.Equal(before, Outcome(many, DryRun(many)));
        var renders = Renders();
        Assert.True(renders.Count(r => r.Begin) > renders.Count(r => !r.Begin));         // some were given up
        Assert.False(_plugins.Limits.Alone(new(Path.Combine(_root, "synth.vst3"), "c", "")));
        NothingIsLeftOf(many);
    }

    [Fact]
    public async Task Playback_makes_room_before_the_first_note_and_can_play_meanwhile()
    {
        using var engine = new NativeEngine(_plugins) { RoomFrom = 0 };
        var p = Open("many", Enumerable.Range(40, 24), 150);
        engine.Prepare(p);
        string[] Log() => Lines("standin.log");
        Assert.Contains(Log(), l => l.StartsWith("load midi:m1", StringComparison.Ordinal));
        using (engine.MakeRoom(p, () => true))
        {
            var seen = new SeenProgress();
            var export = Task.Run(() => DryRun(p, progress: seen.Progress));
            Assert.True(SpinWait.SpinUntil(() => MostAtOnce() >= 2, TimeSpan.FromSeconds(20)));
            Assert.Equal("load |no song", Log().Last(l => l.StartsWith("load", StringComparison.Ordinal)));
            engine.Play(p, 0, new("layered", null, false, 1, 1, 1, [], [], [], null));
            Assert.False(export.IsCompleted);
            Assert.True(engine.State().Playing);
            Assert.NotEmpty((await export).Files);
            Assert.True(engine.State().Playing);
            seen.Holds();
            Assert.Equal(24, seen.Left(ExportStage.Rendering).First);
        }
    }

    [Fact]
    public void Progress_only_goes_up_and_ends_full_and_what_a_crash_left_is_removed()
    {
        var p = Open("many", Enumerable.Range(40, 24));
        Directory.CreateDirectory(Ahead(p));
        File.WriteAllText(Path.Combine(Ahead(p), "0.wav"), "half");
        var seen = new SeenProgress();
        DryRun(p, progress: seen.Progress);
        seen.Holds();
        Assert.Equal(Renders().Count(r => r.Begin), seen.Left(ExportStage.Rendering).First);
        NothingIsLeftOf(p);
    }

    [Fact]
    public void Progress_knows_the_sounds_that_Mains_devices_meet_together_from_the_start()
    {
        var p = Open("two", Enumerable.Range(40, 24), plugins: ["synth", "other"]);
        var chains = ChainEndpoints.Load(p);
        chains.Lanes[AHS.Server.Playback.MainTrack.Id] = new LaneChain([new("l1", AHS.Osu.Effects.NativeDevices.LimiterPath, "", "Limiter", "AHS", "{\"ceilingDb\":-40,\"releaseMs\":60,\"lookaheadMs\":1.5}")]);
        chains.Save(ChainEndpoints.PathOf(p));
        var seen = new SeenProgress();
        var plan = DryRun(p, progress: seen.Progress);
        Assert.Contains(plan.Warnings, w => w.Code == "bus-sum");
        seen.Holds();
        // The two synths' notes, each of them through the limiter, and the 24 sums.
        Assert.Equal((48, 48 + 48 + 24), (Renders().Count(r => r.Begin), seen.Left(ExportStage.Rendering).First));
    }

    [Theory, InlineData(1), InlineData(4)]
    public void What_is_left_to_render_is_what_gets_rendered(int most)
    {
        _plugins.Limits.Most = most;
        var p = Open("many", Notes, 60, "synth", "other");
        var seen = new SeenProgress();
        var plan = DryRun(p, progress: seen.Progress);
        seen.Holds();
        Assert.Equal([ExportStage.Preparing, ExportStage.Rendering, ExportStage.Collecting, ExportStage.Mixing, ExportStage.Checking], seen.Stages);
        Assert.Equal((Renders().Count(r => !r.Begin), 1), seen.Left(ExportStage.Rendering));
        Assert.Equal(["synth", "other"], seen.Readings.Select(r => r.Track).OfType<string>().Distinct());
        Assert.True(seen.Left(ExportStage.Mixing).First >= plan.Files.Count(f => f.Source?.EndsWith(".osu", StringComparison.Ordinal) == false));

        // All there: there is nothing to render, and the hits are gone through.
        var again = new SeenProgress();
        DryRun(p, progress: again.Progress);
        again.Holds();
        Assert.Equal([ExportStage.Preparing, ExportStage.Collecting, ExportStage.Mixing, ExportStage.Checking], again.Stages);
        Assert.Equal((2 * Notes.Length, 0), again.Left(ExportStage.Collecting));

        // The write counts what it then says it did.
        var written = new SeenProgress();
        var done = OsuEndpoints.Write(p, written.Progress);
        written.Holds();
        Assert.Equal((done.Created + done.Replaced + done.Removed, 0), written.Left(ExportStage.Writing));
        Assert.Equal((done.Replaced + done.Removed, 0), written.Left(ExportStage.BackingUp));
        var restored = new SeenProgress();
        OsuEndpoints.Restore(p, done.BackupFolder, restored.Progress);
        restored.Holds();
        Assert.Equal(written.Left(ExportStage.Writing), restored.Left(ExportStage.Restoring));
    }

    [Fact]
    public void The_time_left_of_a_slow_plugin_is_said_after_some_of_its_notes()
    {
        _plugins.Limits.Most = 1;
        var p = Open("slow", Enumerable.Range(40, 16), 500);
        var clock = Stopwatch.StartNew();
        var said = new List<(double At, double Left)>();
        DryRun(p, progress: new SeenProgress(now => { if (now.SecondsLeft is { } left) said.Add((clock.Elapsed.TotalSeconds, left)); }).Progress);
        double end = clock.Elapsed.TotalSeconds;
        Assert.InRange(said[0].At, 2.5, 6);
        Assert.All(said, s => Assert.InRange(s.Left, 0, (end - s.At) * 1.5 + 2));
        Assert.InRange(said[0].Left, (end - said[0].At) * 0.6, (end - said[0].At) * 1.5 + 1);
    }

    [Fact]
    public void Notes_the_export_has_to_render_itself_after_all_are_still_counted_once()
    {
        var p = Open("many", Notes, 60, "one-fail", "synth");
        var seen = new SeenProgress();
        DryRun(p, progress: seen.Progress);
        seen.Holds();
        Assert.Equal((2 * Notes.Length, 1), seen.Left(ExportStage.Rendering));
    }

    [Fact]
    public async Task After_a_cancel_only_the_rest_is_left()
    {
        var p = Open("many", Enumerable.Range(40, 24), 150);
        using var cancel = new CancellationTokenSource();
        var first = new SeenProgress(now => { if (now is { Stage: ExportStage.Rendering, Left: <= 12 }) cancel.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Run(() => DryRun(p, cancel.Token, first.Progress)));
        Assert.All(first.Readings, r => Assert.True(r.Fraction < 1));
        Assert.Equal(24, first.Left(ExportStage.Rendering).First);
        Forget();
        var second = new SeenProgress();
        DryRun(p, progress: second.Progress);
        second.Holds();
        Assert.InRange(second.Left(ExportStage.Rendering).First, 1, 12);
        Assert.Equal(Renders().Count(r => !r.Begin), second.Left(ExportStage.Rendering).First);
    }

    [Fact]
    public void Notes_that_share_a_file_still_do_after_the_projects_folder_was_moved()
    {
        var p = Open("many", [40, 41, 42, 40, 41, 42, 40, 41, 42]);
        DryRun(p);
        int before = Renders().Count;
        foreach (string f in Directory.GetFiles(Path.Combine(Work(p), SampleBouncer.Folder, "notes"), "*.same"))
            File.WriteAllText(f, Path.Combine(@"C:\where it was", Path.GetFileName(File.ReadAllText(f))));
        DryRun(p);
        Assert.Equal(before, Renders().Count);
    }
}
