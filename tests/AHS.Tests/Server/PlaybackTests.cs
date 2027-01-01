using System.Diagnostics;
using AHS.Core.Audio;
using AHS.Core.Beats;
using AHS.Core.Drums;
using AHS.Core.Pipeline;
using AHS.Core.Refinement;
using AHS.Core.Separation;
using AHS.Plugins;
using AHS.Server;
using AHS.Server.Playback;

namespace AHS.Tests.Server;

/// <summary>
/// What playback does in each case: started, stopped, still loading, the plug-in process down, a plug-in left out, another project,
/// an edit, a render or another output meanwhile. The host is the stand-in: no plug-in is loaded.
/// </summary>
public sealed class PlaybackTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"ahs-playback-{Guid.NewGuid():N}");
    private readonly PluginService _plugins = new() { HostExe = Path.Combine(AppContext.BaseDirectory, "AHS.StandInHost.exe") };
    private readonly NativeEngine _engine;
    private static readonly MixState Mix = new("layered", null, false, 1, 1, 1, [], [], [], null);
    private const string Whole = "load hat/h1=SA== kick/k1=Sw==|song", WithoutHat = "load kick/k1=Sw==|song";

    public PlaybackTests()
    {
        Directory.CreateDirectory(_folder);
        _engine = new NativeEngine(_plugins);
    }

    public void Dispose()
    {
        foreach (string held in Directory.GetFiles(_folder, "*.held")) File.Delete(held);
        _engine.Dispose();
        _plugins.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    /// <summary>A project of 4 s with an effect on the kick and one on the hat.</summary>
    private ProjectSession Open(string hat = "Hat", string name = "song")
    {
        const int rate = 8000;
        var silence = new AudioBuffer(rate, [new float[rate * 4], new float[rate * 4]]);
        string outDir = Directory.CreateDirectory(Path.Combine(_folder, name)).FullName;
        AudioFile.WriteWav(Path.Combine(outDir, "song.wav"), silence);
        var grid = new BeatGrid(Enumerable.Range(0, 9).Select(i => i * 0.5).ToList(), 4, [new TempoSegment(0, 8, 0.5, true, 0)], 4);
        var result = new DrumPipelineResult
        {
            Mix = silence, Beats = null!, MemberDrumStems = new Dictionary<string, AudioBuffer>(), DrumStem = silence,
            Kit = new StemSet([new("kick", silence)]), Alignment = new GridAlignment(grid, 0, 0, "test"),
            TranscribedHits = [], Timings = [],
        };
        var refine = new RefineFile
        {
            InstrumentLanes = [new() { Id = "kick", Type = "kick" }, new() { Id = "hat", Type = "hat" }], PlacedOnly = true, AudioHash = "test",
        };
        var p = ProjectSession.FromResult(Path.Combine(outDir, "song.wav"), outDir, result, refine, new StemCache(Path.Combine(outDir, "stems")));
        Put(p, "kick", Device("k1", "Kick", "Sw=="));
        Put(p, "hat", Device("h1", hat, "SA=="));
        return p;
    }

    private string Plugin(string name)
    {
        string file = Path.Combine(_folder, name + ".vst3");
        if (!File.Exists(file)) File.WriteAllText(file, "");
        return file;
    }

    private ChainDevice Device(string id, string name, string state) => new(id, Plugin(name), "c", name, "", state);

    private static void Put(ProjectSession p, string lane, params ChainDevice[] devices)
    {
        var chains = ChainEndpoints.Load(p);
        chains.Lanes[lane] = new LaneChain([.. devices]);
        chains.Save(ChainEndpoints.PathOf(p));
    }

    private List<string> Log() => StandInLog.Read(_folder);
    private List<string> Loads() => [.. Log().Where(l => l.StartsWith("load", StringComparison.Ordinal))];
    /// <summary>What was changed is sent now, or was just being looked at by the engine's timer: that many loads then.</summary>
    private void Sync(int loads) { _engine.Sync(); Until(() => Loads().Count == loads, "the load"); }
    private int Starts() => Log().Count(l => l == "play");

    /// <summary>What loads or renders this plug-in waits until <see cref="Release"/>.</summary>
    private void Hold(string plugin) => File.WriteAllText(Plugin(plugin) + ".held", "");
    private void Release(string plugin) => File.Delete(Plugin(plugin) + ".held");
    private void UntilAsked(string op) => Until(() => _engine.Waiting.Any(w => w.Op == op), op);

    private static void Until(Func<bool> so, string what, double seconds = 20)
    {
        var clock = Stopwatch.StartNew();
        while (!so()) { Assert.True(clock.Elapsed.TotalSeconds < seconds, $"waited for {what}"); Thread.Sleep(10); }
    }

    /// <summary>It stays so over a few looks of the engine's timer.</summary>
    private static void Stays(Func<bool> so, double seconds = 0.9)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed.TotalSeconds < seconds) { Assert.True(so()); Thread.Sleep(20); }
    }

    /// <summary>The plug-in process goes down now: when.</summary>
    private DateTime Crash()
    {
        int generation = _plugins.Host.Generation;
        Assert.Throws<PluginHostCrashedException>(() => _plugins.Host.CallAsync(Ops.DebugCrash, null, TimeSpan.FromSeconds(10)).GetAwaiter().GetResult());
        Until(() => !_plugins.Host.Running || _plugins.Host.Generation > generation, "the end of the process");
        return DateTime.UtcNow;
    }

    private (bool Playing, string? Now, string? Tag) Heard() { var s = _engine.State(); return (s.Playing, s.Now, s.NowTag); }
    private static readonly (bool, string?, string?) Nothing = (false, null, null), Song = (true, "song", null);

    // ---- Start and stop --------------------------------------------------------------------------

    [Fact]
    public void Play_loads_the_project_once_and_a_seek_or_another_Play_starts_at_once()
    {
        var p = Open();
        Assert.Equal(Nothing, Heard());
        Assert.False(_plugins.Host.Running);                    // asking for the status starts nothing
        _engine.Play(p, 1, Mix);
        Assert.True(_engine.Playing);
        Assert.Equal(Song, Heard());
        Assert.InRange(_engine.State().Position, 1, 3);
        _engine.Play(p, 2, Mix);
        Assert.InRange(_engine.State().Position, 2, 4);
        Assert.Equal(["load hat/h1=SA== kick/k1=Sw==|song", "play", "play"], Log().Where(l => !l.StartsWith("at ", StringComparison.Ordinal)));
        _engine.Stop();
        Assert.False(_engine.Playing);
        Assert.Equal(Nothing, Heard());
        Assert.InRange(_engine.State().Position, 2, 4);         // where it stopped
        _engine.Play(p, 0, Mix);
        Assert.Equal([Whole], Loads());
        Assert.Equal(Song, Heard());
    }

    [Fact]
    public void A_Stop_or_a_newer_Play_pressed_after_a_Play_wins_whichever_comes_first()
    {
        var p = Open();
        var first = _engine.Ask();
        _engine.MarkStopped();
        _engine.Play(p, 0, Mix, first);
        Assert.False(_plugins.Host.Running);
        var older = _engine.Ask();
        var newer = _engine.Ask();
        _engine.Play(p, 3, Mix, newer);
        _engine.Play(p, 1, Mix, older);
        Assert.Equal(1, Starts());
        Assert.True(_engine.State().Position >= 3);
    }

    [Fact]
    public async Task While_the_plugins_load_nothing_plays_and_a_Stop_comes_at_once()
    {
        var p = Open();
        Hold("Hat");
        var play = Task.Run(() => _engine.Play(p, 0, Mix));
        UntilAsked(Ops.LiveLoad);
        Assert.False(_engine.Playing);
        Assert.Equal(Nothing, Heard());
        var clock = Stopwatch.StartNew();
        _engine.Stop();
        Assert.True(clock.Elapsed.TotalSeconds < 2);
        Release("Hat");
        await play;
        Assert.False(_engine.Playing);
        Assert.Equal(0, Starts());
        _engine.Play(p, 0, Mix);                                // what was loaded is there
        Assert.Equal([Whole], Loads());
        Assert.Equal(Song, Heard());
    }

    [Fact]
    public async Task What_the_mixer_is_set_to_while_it_loads_stays()
    {
        var p = Open();
        var early = Mix with { Stamp = 1 };
        Hold("Hat");
        var play = Task.Run(() => _engine.Play(p, 0, early));
        UntilAsked(Ops.LiveLoad);
        var set = Task.Run(() => _engine.SetMix(p, Mix with { Speed = 0.5, Stamp = long.MaxValue }));
        Release("Hat");
        await play;
        await set;
        _engine.Play(p, 0, early with { Stamp = 2 });           // this Play waited behind it: its mix is the older one
        _engine.SetMix(p, early with { Stamp = 3 });
        Assert.Equal(["speed 0.5"], Log().Where(l => l.StartsWith("speed", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_song_ends_by_itself_and_is_not_started_again()
    {
        var p = Open();
        _engine.Play(p, 0, Mix);
        await _plugins.Host.CallAsync(Ops.LiveStop, null, TimeSpan.FromSeconds(10));
        Assert.True(_engine.Playing);                           // nobody has asked yet
        Assert.Equal(Nothing, Heard());
        Assert.False(_engine.Playing);
        Stays(() => !_engine.Playing && Starts() == 1);
        Assert.Equal(0, _engine.GaveUpAfter);
    }

    [Fact]
    public void A_sample_that_is_heard_stops_the_song_and_is_over_by_itself()
    {
        var p = Open();
        _engine.Play(p, 0, Mix);
        _engine.Preview(Path.Combine(p.OutDir, "song.wav"), 0, 600, 0, "a sample");
        Assert.False(_engine.Playing);
        Assert.Equal((false, "sample", "a sample"), Heard());
        Until(() => _engine.State().Now is null, "the end of the sample");
        Assert.Equal(Nothing, Heard());
        // Over the song: it plays on.
        _engine.Play(p, 0, Mix);
        _engine.PreviewOver(Path.Combine(p.OutDir, "song.wav"), 0, 200, 0);
        Assert.Equal(Song, Heard());
    }

    // ---- The plug-in process goes down ----------------------------------------------------------------

    [Fact]
    public void After_a_crash_the_song_goes_on_where_it_was_and_after_the_fourth_in_a_row_it_stays_stopped()
    {
        var p = Open();
        _engine.Play(p, 3, Mix);
        for (int i = 1; i <= 3; i++)
        {
            double at = _engine.State().Position;
            Assert.True(_engine.AfterCrash(Crash()));
            Assert.Equal(i + 1, _plugins.Host.Generation);
            Assert.Equal(Song, Heard());
            Assert.True(_engine.State().Position >= at);
            Assert.Equal((0, false), (_engine.GaveUpAfter, _engine.FellAgain));
        }
        Assert.False(_engine.AfterCrash(Crash()));
        Assert.Equal((4, false), (_engine.GaveUpAfter, _engine.FellAgain));
        Assert.False(_engine.Playing);
        Stays(() => !_engine.Playing && _plugins.Host.Generation == 4);
        Assert.Equal(Nothing, Heard());
        // Play starts it again, and the count.
        _engine.Play(p, 0, Mix);
        Assert.Equal(0, _engine.GaveUpAfter);
        Assert.Equal(Song, Heard());
        Assert.True(_engine.AfterCrash(Crash()));
        Assert.Equal(6, _plugins.Host.Generation);
    }

    [Fact]
    public void Stopped_a_crash_is_followed_by_nothing_until_the_next_Play()
    {
        var p = Open();
        _engine.Play(p, 0, Mix);
        _engine.Stop();
        Assert.False(_engine.AfterCrash(Crash()));
        Stays(() => _plugins.Host.Generation == 1);
        Assert.Equal(0, _engine.GaveUpAfter);
        _engine.Play(p, 0, Mix);
        Assert.Equal([Whole, Whole], Loads());
        Assert.Equal(Song, Heard());
    }

    [Fact]
    public void Stop_after_a_crash_ends_it()
    {
        var p = Open("Heavy");
        _engine.Play(p, 0, Mix);
        Crash();
        Until(() => _engine.FellAgain, "the second end of the process");
        _engine.Stop();
        Assert.Equal(Nothing, Heard());
        Stays(() => _plugins.Host.Generation == 2 && !_engine.Playing);
        Assert.Equal(0, _engine.GaveUpAfter);
    }

    [Fact]
    public void A_Play_whose_loading_takes_the_process_down_fails_and_the_next_one_starts_over()
    {
        var p = Open("Heavy");
        File.WriteAllText(Plugin("Heavy") + ".loaded", "");     // the next time it is loaded is one too many
        Assert.Throws<PluginHostCrashedException>(() => _engine.Play(p, 0, Mix));
        Assert.False(_engine.Playing);
        Assert.Equal((0, false), (_engine.GaveUpAfter, _engine.FellAgain));
        Stays(() => _plugins.Host.Generation == 1);
        File.Delete(Plugin("Heavy") + ".loaded");
        _engine.Play(p, 0, Mix);
        Assert.Equal(2, _plugins.Host.Generation);
        Assert.Equal(Song, Heard());
    }

    [Fact]
    public void An_added_plugin_that_takes_the_process_down_as_it_is_loaded_is_left_out_and_the_song_goes_on()
    {
        var p = Open("Heavy");
        File.WriteAllText(Plugin("Heavy") + ".loaded", "");
        Put(p, "hat");
        _engine.Play(p, 0, Mix);
        _plugins.Crashed += crash => _engine.LeaveOut(p, "hat", "h1", "fell", crash.At);
        Put(p, "hat", Device("h1", "Heavy", "SA=="));
        _engine.Sync();
        Until(() => _plugins.Host.Generation >= 2 && _engine.State().Playing, "playback without it");
        Assert.Equal(0, _engine.GaveUpAfter);
        Assert.Equal(WithoutHat, Loads()[^1]);
    }

    /// <summary>Playing, with a hat that takes the process down as it is loaded again after a crash: when that was.</summary>
    private DateTime FallenAgain(ProjectSession p)
    {
        _engine.Play(p, 1, Mix);
        Crash();
        Until(() => _engine.FellAgain, "the second end of the process");
        Assert.Equal(2, _plugins.Host.Generation);
        Assert.Equal(0, _engine.GaveUpAfter);
        Assert.True(_engine.Playing);                           // it is still to go on
        Assert.False(_engine.State().Playing);
        return DateTime.UtcNow;
    }

    [Fact]
    public void One_that_takes_it_down_again_as_it_comes_back_is_waited_for_until_it_is_known_and_left_out()
    {
        var p = Open("Heavy");
        var at = FallenAgain(p);
        // What is told of the crash before this one changes nothing.
        Assert.False(_engine.AfterCrash(at.AddMinutes(-1)));
        Stays(() => _engine.FellAgain && _plugins.Host.Generation == 2);
        Assert.True(_engine.LeaveOut(p, "hat", "h1", "took it down", crashed: at));
        Assert.True(_engine.AfterCrash(at));
        Assert.Equal((0, false), (_engine.GaveUpAfter, _engine.FellAgain));
        Assert.Equal(3, _plugins.Host.Generation);
        Assert.Equal(WithoutHat, Loads()[^1]);
        Assert.Equal(Song, Heard());
        // Without it once more: that is the third time it is started again, and the last.
        Assert.True(_engine.AfterCrash(Crash()));
        Assert.False(_engine.AfterCrash(Crash()));
        Assert.Equal(4, _engine.GaveUpAfter);
    }

    [Fact]
    public void If_none_is_found_to_be_the_cause_playback_stops()
    {
        var at = FallenAgain(Open("Heavy"));
        Assert.False(_engine.AfterCrash(at));
        Assert.Equal((2, false), (_engine.GaveUpAfter, _engine.FellAgain));
        Assert.False(_engine.Playing);
        Stays(() => _plugins.Host.Generation == 2);
    }

    // ---- Left out, and tried again -------------------------------------------------------------------

    [Fact]
    public async Task One_the_user_does_not_wait_for_is_left_out_and_that_Play_goes_on()
    {
        var p = Open();
        Hold("Hat");
        var play = Task.Run(() => _engine.Play(p, 0, Mix));
        UntilAsked(Ops.LiveLoad);
        Assert.True(_engine.LeaveOut(p, "hat", "h1", "was stopped"));
        _plugins.Host.Terminate();
        await play;
        Assert.Equal(Song, Heard());
        Assert.Equal([WithoutHat], Loads());
        Assert.Equal("was stopped", _engine.LeftOut.Why("hat", ChainEndpoints.There(p, "hat", "h1")!));
        Assert.Equal(0, _engine.GaveUpAfter);
    }

    [Fact]
    public async Task With_a_Stop_in_between_that_Play_does_not_go_on()
    {
        var p = Open();
        Hold("Hat");
        var play = Task.Run(() => _engine.Play(p, 0, Mix));
        UntilAsked(Ops.LiveLoad);
        _engine.MarkStopped();
        Assert.True(_engine.LeaveOut(p, "hat", "h1", "was stopped"));
        _plugins.Host.Terminate();
        await Assert.ThrowsAsync<PluginHostCrashedException>(() => play);
        Assert.False(_engine.Playing);
        Stays(() => _plugins.Host.Generation == 1);
    }

    [Fact]
    public void Only_what_playback_was_loading_is_left_out()
    {
        var p = Open();
        Put(p, "kick", Device("k1", "Kick", "Sw=="), new ChainDevice("n1", "native:utility", "", "Utility", "", ""));
        _engine.Play(p, 0, Mix);
        Assert.False(_engine.LeaveOut(p, "hat", "h1", "fell", crashed: Crash()));        // it was loaded: something else had it down
        Assert.False(_engine.LeaveOut(p, "hat", "gone", "fell"));
        Assert.False(_engine.LeaveOut(p, "kick", "n1", "fell"));
        Assert.False(_engine.LeaveOut(Open(name: "other"), "hat", "h1", "fell"));
        Assert.Equal(0, _engine.LeftOut.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Tried_again_it_is_loaded_and_heard_without_another_start_or_it_is_said_why_not(bool playing)
    {
        var p = Open("Broken");
        var failed = new List<string>();
        _engine.Failed += all => failed.AddRange(all.Select(x => $"{x.Lane}/{x.Device} {x.Why}"));
        if (playing) _engine.Play(p, 0, Mix); else _engine.Prepare(p);
        const string why = "could not be loaded: it is broken";
        Assert.Equal([$"hat/h1 {why}"], failed);
        Assert.Equal(why, _engine.TryAgain(p, "hat", "h1"));
        Assert.Equal(2, failed.Count);
        File.WriteAllText(Plugin("Broken") + ".mended", "");
        Assert.Null(_engine.TryAgain(p, "hat", "h1"));
        Assert.Equal(Whole, Loads()[^1]);
        Assert.Equal(playing ? Song : Nothing, Heard());
        Assert.Equal(playing ? 1 : 0, Starts());
        Assert.Equal(2, failed.Count);
    }

    [Fact]
    public async Task Another_try_is_answered_only_when_it_was_made()
    {
        var p = Open("Broken");
        _engine.Play(p, 0, Mix);
        Hold("Kick");
        Put(p, "kick", Device("k1", "Kick", "TkVX"));
        var sync = Task.Run(_engine.Sync);
        UntilAsked(Ops.LiveLoad);
        var again = Task.Run(() => _engine.TryAgain(p, "hat", "h1"));
        Stays(() => !again.IsCompleted, 0.3);
        Release("Kick");
        Assert.Equal("could not be loaded: it is broken", await again);
        await sync;
        Assert.Equal(3, Loads().Count);
    }

    // ---- Another project ---------------------------------------------------------------------------------

    [Fact]
    public void Another_project_ends_the_song_and_starts_with_every_plugin()
    {
        var first = Open();
        _engine.Play(first, 0, Mix);
        Assert.True(_engine.LeaveOut(first, "hat", "h1", "was stopped"));
        var second = Open(name: "second");
        Put(second, "kick", Device("k1", "Kick", "MkQ="));
        _engine.Prepare(second);
        Assert.Equal(Nothing, Heard());
        Assert.Equal("stop", Log().Last(l => l is "play" or "stop"));
        Assert.Equal("load hat/h1=SA== kick/k1=MkQ=|song", Loads()[^1]);
        Assert.Equal(0, _engine.LeftOut.Count);
        // What the closed one still asks for changes nothing.
        int before = Log().Count;
        _engine.SetMix(first, Mix with { Speed = 0.5 });
        _engine.At(first, 2);
        _engine.Sync();
        Assert.Equal(before, Log().Count);
        // The first again: Play loads it, all of it.
        _engine.Play(first, 0, Mix);
        Assert.Equal(Whole, Loads()[^1]);
        Assert.Equal(Song, Heard());
    }

    [Fact]
    public async Task A_project_closed_while_it_loads_does_not_play()
    {
        var first = Open();
        var second = Open(name: "second");
        Hold("Hat");
        var play = Task.Run(() => _engine.Play(first, 0, Mix));
        UntilAsked(Ops.LiveLoad);
        _engine.MarkStopped();
        var next = Task.Run(() => _engine.Prepare(second));
        Release("Hat");
        await play;
        await next;
        Assert.Equal(0, Starts());
        Assert.Equal(2, Loads().Count);
        Assert.Equal(Nothing, Heard());
    }

    // ---- An edit or an undo ---------------------------------------------------------------------------------

    [Fact]
    public async Task An_edit_or_an_undo_is_heard_as_the_song_plays_also_one_made_while_it_loads()
    {
        var p = Open();
        _engine.Play(p, 0, Mix);
        Put(p, "hat", Device("h1", "Hat", "TkVX"));
        Sync(2);
        Assert.Equal("load hat/h1=TkVX kick/k1=Sw==|song", Loads()[^1]);
        Assert.Equal((1, 1), (_engine.FullSends, _engine.PatchSends));
        Hold("Hat");
        Put(p, "hat", Device("h1", "Hat", "VFdP"));
        var sync = Task.Run(() => Sync(3));
        UntilAsked(Ops.LiveLoad);
        Put(p, "hat", Device("h1", "Hat", "TkVX"));             // undone meanwhile
        Release("Hat");
        await sync;
        Until(() => Loads().Count == 4, "the undone settings");
        Assert.Equal(["load hat/h1=VFdP kick/k1=Sw==|song", "load hat/h1=TkVX kick/k1=Sw==|song"], Loads()[^2..]);
        Assert.Equal(1, Starts());
        Assert.Equal(Song, Heard());
    }

    [Fact]
    public async Task Stopped_an_edit_waits_for_the_next_Play_unless_a_window_is_open()
    {
        var p = Open();
        _engine.Prepare(p);
        Put(p, "hat", Device("h1", "Hat", "TkVX"));
        _engine.Sync();
        Assert.Single(Loads());
        _engine.Play(p, 0, Mix);
        Assert.Equal("load hat/h1=TkVX kick/k1=Sw==|song", Loads()[^1]);
        _engine.Stop();
        await Chains.OpenEditor(p, _plugins, _engine, "hat", "h1");
        Put(p, "kick", Device("k1", "Kick", "TkVX"));
        Sync(3);
        Assert.Equal("load hat/h1=TkVX kick/k1=TkVX|song", Loads()[^1]);
        Assert.Equal(1, Starts());
    }

    // ---- A render -------------------------------------------------------------------------------------------------

    /// <summary>One the app has in its settings already: it does not save it.</summary>
    private static int KeptRate => NativeEngine.SaneRate(AppSettings.Load().EngineRate);
    private Task OutputAt(int rate) => _plugins.Host.CallAsync("rate", new { to = rate }, TimeSpan.FromSeconds(10));

    /// <summary>
    /// The MP3 export took the rate of a headset's microphone mode, and an arrangement made for one rate could be rendered at another.
    /// </summary>
    [Theory]
    [InlineData(16000, false)]
    [InlineData(8000, false)]
    [InlineData(0, true)]           // the usual one
    public async Task A_render_has_a_proper_rate_and_the_arrangement_is_made_for_it(int rate, bool onLive)
    {
        var p = Open();
        await OutputAt(rate > 0 ? rate : KeptRate);
        _engine.Prepare(p);
        _engine.RenderSong(p, Mix, Path.Combine(_folder, "render.wav"));
        string[] asked = File.ReadAllLines(Path.Combine(_folder, "songs.log")).Single().Split('|');
        Assert.Equal((KeptRate.ToString(), onLive.ToString()), (asked[0], asked[1]));
        Assert.Equal(KeptRate, SoundHeader.Of(asked[2])!.Rate);
        _engine.Play(p, 0, Mix);
        Assert.Equal(Song, Heard());
    }

    /// <summary>The output runs at another rate by itself while nothing plays: the host renders on an engine of its own then, and the output stays open.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task After_a_render_the_output_is_let_go(bool moved)
    {
        var p = Open();
        await OutputAt(KeptRate);
        _engine.Prepare(p);
        if (moved) await OutputAt(11025);
        _engine.State();
        _engine.RenderSong(p, Mix, Path.Combine(_folder, "render.wav"));
        Assert.DoesNotContain("release", Log());
        Until(() => Log().Contains("release"), "the output to be let go", NativeEngine.ReleaseAfter.TotalSeconds + 20);
        _engine.Play(p, 0, Mix);
        Assert.Equal(Song, Heard());
    }

    [Fact]
    public async Task While_a_file_is_rendered_on_it_nothing_plays_and_after_it_the_next_Play_loads_again()
    {
        var p = Open();
        await OutputAt(KeptRate);
        _engine.Prepare(p);
        Hold("Hat");
        string wav = Path.Combine(_folder, "render.wav");
        var render = Task.Run(() => _engine.RenderSong(p, Mix, wav));
        UntilAsked(Ops.LiveRender);
        Assert.Equal("Playback waits for the render to finish.", Assert.Throws<InvalidOperationException>(() => _engine.Play(p, 0, Mix)).Message);
        Assert.Throws<InvalidOperationException>(() => _engine.Preview(Path.Combine(p.OutDir, "song.wav"), 0, 100, 0, "x"));
        _engine.Prepare(p);
        _engine.SetMix(p, Mix with { Speed = 0.5 });
        _engine.ReopenOutput();
        _engine.At(p, 2);
        _engine.Stop();
        Put(p, "kick", Device("k1", "Kick", "TkVX"));
        _engine.Sync();
        Assert.Equal(Nothing, Heard());
        Assert.Equal([Whole], Log().Where(l => !l.StartsWith("at ", StringComparison.Ordinal)));
        Release("Hat");
        await render;
        Assert.True(File.Exists(wav));
        Assert.Single(Loads());
        _engine.Play(p, 0, Mix);
        Assert.Equal("load hat/h1=SA== kick/k1=TkVX|song", Loads()[^1]);
        Assert.Equal((2, 0), (_engine.FullSends, _engine.PatchSends));      // the render's was in its place
        Assert.Equal(Song, Heard());
    }

    [Fact]
    public async Task While_the_song_plays_a_render_leaves_it_alone()
    {
        var p = Open();
        _engine.Play(p, 0, Mix);
        Hold("Hat");
        var render = Task.Run(() => _engine.RenderSong(p, Mix, Path.Combine(_folder, "render.wav")));
        UntilAsked(Ops.LiveRender);
        Assert.Equal(Song, Heard());
        _engine.Play(p, 1, Mix);
        Release("Hat");
        await render;
        Assert.Equal(Song, Heard());
        Assert.Equal([Whole], Loads());
    }

    [Theory]
    [InlineData(false)]     // stopped by the user
    [InlineData(true)]      // the process went down
    public async Task A_render_that_does_not_end_well_leaves_playback_ready(bool crash)
    {
        var p = Open();
        await OutputAt(KeptRate);
        _engine.Prepare(p);
        Hold("Hat");
        using var cancel = new CancellationTokenSource();
        var render = Task.Run(() => _engine.RenderSong(p, Mix, Path.Combine(_folder, "render.wav"), cancel.Token));
        UntilAsked(Ops.LiveRender);
        if (crash) _plugins.Host.Terminate(); else cancel.Cancel();
        Release("Hat");
        await Assert.ThrowsAnyAsync<Exception>(() => render);
        _engine.Play(p, 0, Mix);
        Assert.Equal([Whole, Whole], Loads());
        Assert.Equal(Song, Heard());
    }

    [Theory]
    [InlineData(false)]     // stopped by the user
    [InlineData(true)]      // the process went down, and is started again
    public async Task After_a_render_that_did_not_end_well_the_next_one_is_whole(bool crash)
    {
        var p = Open();
        await OutputAt(KeptRate);
        _engine.Prepare(p);
        Hold("Hat");
        using var cancel = new CancellationTokenSource();
        string wav = Path.Combine(_folder, "render.wav");
        var render = Task.Run(() => _engine.RenderSong(p, Mix, wav, cancel.Token));
        UntilAsked(Ops.LiveRender);
        if (crash) _plugins.Host.Terminate(); else cancel.Cancel();
        Release("Hat");
        await Assert.ThrowsAnyAsync<Exception>(() => render);
        File.Delete(wav);
        _engine.RenderSong(p, Mix, wav);
        Assert.True(File.Exists(wav));
        string[] asked = File.ReadAllLines(Path.Combine(_folder, "songs.log"))[^1].Split('|');
        Assert.Equal((KeptRate.ToString(), KeptRate), (asked[0], SoundHeader.Of(asked[2])!.Rate));
        _engine.Play(p, 0, Mix);
        Assert.Equal(Song, Heard());
    }

    // ---- The output ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_output_that_runs_at_another_rate_by_itself_gets_the_song_again_at_that_rate()
    {
        var p = Open();
        _engine.Play(p, 1, Mix);
        await _plugins.Host.CallAsync("rate", new { to = 11025 }, TimeSpan.FromSeconds(10));
        Assert.Equal(11025, _engine.State().Output.Rate);
        Until(() => Starts() == 2, "the song again");
        Assert.Equal((2, 0), (_engine.FullSends, _engine.PatchSends));
        Until(() => _engine.State().Playing, "the song");
        Assert.True(_engine.State().Position >= 1);
        Stays(() => Starts() == 2 && Loads().Count == 2);
        // Stopped, the next Play brings it.
        _engine.Stop();
        await _plugins.Host.CallAsync("rate", new { to = 8000 }, TimeSpan.FromSeconds(10));
        _engine.State();
        Stays(() => Loads().Count == 2);
        _engine.Play(p, 0, Mix);
        Assert.Equal(3, Loads().Count);
        Assert.Equal(Song, Heard());
    }

    [Fact]
    public void Another_output_in_Settings_is_opened_at_once_and_the_song_goes_on()
    {
        var p = Open();
        _engine.ReopenOutput();                                 // nothing is open yet
        Assert.False(_plugins.Host.Running);
        _engine.Play(p, 2, Mix);
        _engine.State();
        _engine.ReopenOutput();
        Assert.Equal(2, Starts());
        Assert.Equal(Song, Heard());
        Assert.True(_engine.State().Position >= 2);
        _engine.Stop();
        _engine.ReopenOutput();
        Assert.Equal(2, Starts());
        Assert.Equal(Nothing, Heard());
        Assert.Equal([Whole], Loads());
    }
}
