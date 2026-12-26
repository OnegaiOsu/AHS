using HSAssist.Core.Audio;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Refinement;
using HSAssist.Core.Separation;
using HSAssist.Plugins;
using HSAssist.Server;
using HSAssist.Server.Playback;

namespace HSAssist.Tests.Server;

/// <summary>Playback's plug-ins leave the host while an export renders, and come back. The host is the stand-in: no plug-in is loaded.</summary>
public sealed class ExportRoomTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"hsassist-room-{Guid.NewGuid():N}");
    private readonly string _plugin;
    private readonly PluginService _plugins = new() { HostExe = Path.Combine(AppContext.BaseDirectory, "HSAssist.StandInHost.exe") };
    private readonly NativeEngine _engine;
    private static readonly MixState Mix = new("layered", null, false, 1, 1, 1, [], [], [], null);
    private const string All = "load hat/h1=SA== kick/k1=Sw== main/m1=TQ==|song", None = "load |no song";

    public ExportRoomTests()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(_plugin = Path.Combine(_folder, "synth.vst3"), "");
        _engine = new NativeEngine(_plugins) { RoomFrom = 0 };
    }

    public void Dispose()
    {
        _plugins.Host.Terminate();              // one that hangs would be asked to close its output, and waited for
        _engine.Dispose();
        _plugins.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    /// <param name="kick">The plug-in that plays the kick.</param>
    private ProjectSession Open(int kickNote = 60, string kick = "synth")
    {
        const int rate = 8000;
        var silence = new AudioBuffer(rate, [new float[rate * 4], new float[rate * 4]]);
        AudioFile.WriteWav(Path.Combine(_folder, "song.wav"), silence);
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
        var p = ProjectSession.FromResult(Path.Combine(_folder, "song.wav"), _folder, result, refine, new StemCache(Path.Combine(_folder, "stems")));
        var chains = ChainEndpoints.Load(p);
        chains.Lanes["kick"] = new LaneChain([]) { Instrument = Device("k1", "Sw==") with { Path = Plugin(kick), Name = kick }, Note = kickNote };
        chains.Lanes["hat"] = new LaneChain([Device("h1", "SA==")]);
        chains.Lanes["main"] = new LaneChain([Device("m1", "TQ==")]);
        chains.Save(ChainEndpoints.PathOf(p));
        return p;
    }

    private ChainDevice Device(string id, string state) => new(id, _plugin, "c", "Synth", "", state);

    private string Plugin(string name)
    {
        string file = Path.Combine(_folder, name + ".vst3");
        File.WriteAllText(file, "");
        return file;
    }

    private void Render(ProjectSession p) => ChainEndpoints.NoteFile(p, _plugins, "kick", render: true);

    private void Note(ProjectSession p, int note)
    {
        var chains = ChainEndpoints.Load(p);
        chains.Lanes["kick"] = chains.Of("kick") with { Note = note };
        chains.Save(ChainEndpoints.PathOf(p));
    }

    private List<string> Log() => File.Exists(Path.Combine(_folder, "standin.log")) ? [.. File.ReadAllLines(Path.Combine(_folder, "standin.log"))] : [];
    private List<string> Loads() => [.. Log().Where(l => l.StartsWith("load", StringComparison.Ordinal))];

    private void Restored() => Assert.True(_engine.Restoring?.Wait(TimeSpan.FromSeconds(20)));

    [Fact]
    public void Playbacks_plugins_are_gone_while_an_export_renders_and_back_after_it_as_they_were()
    {
        var p = Open();
        _engine.Prepare(p);
        _engine.At(p, 1.5);
        using (_engine.MakeRoom(p, () => true))
        {
            Assert.Equal([All], Loads());                       // not before a sound has to be rendered
            Render(p);
            Note(p, 61);
            Render(p);
        }
        Restored();
        Assert.Null(_engine.NoRoom);
        Assert.Equal([All, None, All], Loads());
        Assert.Equal(2, Log().Count(l => l == "render with 0 loaded"));
        Assert.Contains("release", Log());
        int back = Log().LastIndexOf(All);
        Assert.Equal("at 1.5", Log()[back - 1]);                // at the playhead
        _engine.Play(p, 0, Mix);
        Assert.Equal("play", Log()[^1]);
        Assert.Equal(3, Loads().Count);                         // the first Play waits for nothing
    }

    [Fact]
    public void An_export_with_every_sound_there_leaves_them_loaded()
    {
        var p = Open();
        Render(p);
        _engine.Prepare(p);
        using (_engine.MakeRoom(p, () => true)) Render(p);
        Assert.Null(_engine.Restoring);
        Assert.Equal([All], Loads());
    }

    [Fact]
    public void A_host_that_uses_little_memory_keeps_them()
    {
        var p = Open();
        _engine.Prepare(p);
        _engine.RoomFrom = 1L << 40;
        using (_engine.MakeRoom(p, () => true)) Render(p);
        Assert.Null(_engine.Restoring);
        Assert.Equal([All], Loads());
        Assert.Contains("render with 3 loaded", Log());
    }

    [Fact]
    public async Task A_plugin_with_an_open_window_stays_with_the_knob_just_turned()
    {
        var p = Open();
        _engine.Prepare(p);
        await Chains.OpenEditor(p, _plugins, _engine, "hat", "h1");
        await _plugins.Host.CallAsync("turn", new { key = PluginService.EditorKey(p.OutDir, "hat", "h1"), state = "VFVSTkVE", asked = "tell" }, TimeSpan.FromSeconds(10));
        using (_engine.MakeRoom(p, () => true))
        {
            _plugins.KeepSettings();                            // as the dry run does first
            Render(p);
            Assert.Equal("load hat/h1=VFVSTkVE|no song", Loads()[^1]);
        }
        Restored();
        Assert.Equal("load hat/h1=VFVSTkVE kick/k1=Sw== main/m1=TQ==|song", Loads()[^1]);
    }

    [Fact]
    public void Play_during_an_export_loads_them_again_and_the_export_goes_on()
    {
        var p = Open();
        _engine.Prepare(p);
        using (_engine.MakeRoom(p, () => true))
        {
            Render(p);
            _engine.Play(p, 0, Mix);
            Assert.Equal("play", Log()[^1]);
            Note(p, 61);
            Render(p);
            _engine.Stop();
            Note(p, 62);
            Render(p);                                          // just stopped: they stay for the next Play
            Assert.Equal("render with 3 loaded", Log()[^1]);
        }
        Assert.Null(_engine.Restoring);
    }

    [Fact]
    public void An_export_started_while_playing_does_not_stop_it()
    {
        var p = Open();
        _engine.Play(p, 0, Mix);
        using (_engine.MakeRoom(p, () => true)) Render(p);
        Assert.Equal([All], Loads());
        Assert.DoesNotContain("stop", Log());
        Assert.DoesNotContain("release", Log());
        Assert.True(_engine.State().Playing);
    }

    [Theory]
    [InlineData(1)]     // the plug-in fails
    [InlineData(2)]     // the host goes down
    public void After_a_failed_export_playback_works(int note)
    {
        var p = Open(note);
        _engine.Prepare(p);
        Assert.Throws<InvalidOperationException>(() => { using (_engine.MakeRoom(p, () => true)) Render(p); });
        Restored();
        _engine.Play(p, 0, Mix);
        Assert.Equal(All, Loads()[^1]);
        Assert.Equal("play", Log()[^1]);
    }

    [Fact]
    public void After_a_cancel_they_come_back()
    {
        var p = Open();
        _engine.Prepare(p);
        using var cancel = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() =>
        {
            using (_engine.MakeRoom(p, () => true)) { Render(p); cancel.Cancel(); cancel.Token.ThrowIfCancellationRequested(); }
        });
        Restored();
        Assert.Equal([All, None, All], Loads());
    }

    [Fact]
    public void Two_exports_in_a_row_both_have_the_room_and_they_come_back_at_the_end()
    {
        var p = Open();
        _engine.Prepare(p);
        using (_engine.MakeRoom(p, () => true)) Render(p);
        using (_engine.MakeRoom(p, () => true)) { Note(p, 61); Render(p); }
        Restored();
        Assert.Equal(2, Log().Count(l => l == "render with 0 loaded"));
        Assert.Equal(All, Loads()[^1]);
    }

    [Fact]
    public void A_project_closed_during_the_export_is_not_loaded_again()
    {
        var p = Open();
        _engine.Prepare(p);
        bool open = true;
        using (_engine.MakeRoom(p, () => open)) { Render(p); open = false; }
        Restored();
        Assert.Equal([All, None], Loads());
    }

    [Fact]
    public void What_was_changed_or_undone_during_the_export_is_what_comes_back()
    {
        var p = Open();
        _engine.Prepare(p);
        using (_engine.MakeRoom(p, () => true))
        {
            Render(p);
            var chains = ChainEndpoints.Load(p);
            chains.Lanes["hat"] = new LaneChain([Device("h1", "TkVX")]);
            chains.Save(ChainEndpoints.PathOf(p));
        }
        Restored();
        Assert.Equal("load hat/h1=TkVX kick/k1=Sw== main/m1=TQ==|song", Loads()[^1]);
    }

    // ---- A plug-in that hangs, or takes long ---------------------------------------------------------------

    /// <summary>A part of an export on a thread of its own, as the app runs it.</summary>
    private Task Export(ProjectSession p, CancellationToken cancel, Action? part = null) => Task.Run(() =>
    {
        using var room = _engine.MakeRoom(p, () => true, cancel);
        using var stops = PluginService.StopsWith(cancel);
        (part ?? (() => Render(p)))();
    });

    private void Until(Func<bool> done, string what) => Assert.True(SpinWait.SpinUntil(done, TimeSpan.FromSeconds(20)), what);

    private async Task IsCancelled(Task export, CancellationTokenSource cancel, double within = 5)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        _ = export.ContinueWith(_ => clock.Stop(), TaskContinuationOptions.ExecuteSynchronously);        // this test may have to wait for the others before it goes on
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => export.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.True(clock.Elapsed.TotalSeconds < within, $"{clock.Elapsed}");
    }

    private static void NothingIsHalfDone(ProjectSession p) =>
        Assert.Empty(Directory.GetFiles(OsuEndpoints.WorkFolder(p), "*.wav", SearchOption.AllDirectories).Where(f => f.Contains(".float.", StringComparison.Ordinal) || Path.GetFileName(Path.GetDirectoryName(f)) == "tmp"));

    /// <summary>Regression: the export waited for the plug-in without end, and Cancel only said "cancelling".</summary>
    [Theory, InlineData(0), InlineData(1L << 40)]       // playback's plug-ins made room, or stayed as there was enough
    public async Task Cancel_ends_a_plugin_that_never_loads_and_playbacks_come_back(long roomFrom)
    {
        var p = Open(kick: "Never");
        _engine.Prepare(p);
        (_engine.RoomFrom, _plugins.Limits.StopLimit) = (roomFrom, TimeSpan.FromSeconds(0.5));
        PluginSlow? slow = null;
        _plugins.Slow += now => slow = now;
        using var cancel = new CancellationTokenSource();
        var export = Export(p, cancel.Token);
        Until(() => slow is not null, "the plug-in takes long");
        Assert.Equal(("Never", "", 30), (slow!.Name, slow.Lane, slow.Seconds));
        await IsCancelled(export, cancel);
        Assert.Null(slow);
        NothingIsHalfDone(p);
        Restored();
        Assert.Equal(2, _plugins.Host.Generation);
        Assert.Equal(roomFrom == 0 ? [All, None, All] : [All, All], Loads());
        _engine.Play(p, 0, Mix);
        Assert.Equal("play", Log()[^1]);
        Assert.Equal(2, _plugins.Host.Generation);
    }

    [Fact]
    public async Task An_effect_that_never_loads_is_ended_as_well()
    {
        var p = Open();
        _engine.Prepare(p);
        _plugins.Limits.StopLimit = TimeSpan.FromSeconds(0.5);
        using var cancel = new CancellationTokenSource();
        var chain = new LaneChain([Device("e1", "") with { Path = Plugin("Never"), Name = "Never" }]);
        var export = Export(p, cancel.Token, () => ChainEndpoints.Renderer(_plugins, "Hat", chain, ChainEndpoints.Rules(), Path.Combine(OsuEndpoints.WorkFolder(p), "tmp"), [], [], 120)(new AudioBuffer(44100, [new float[441], new float[441]])));
        Until(() => Log().Contains("effects Never"), "the render");
        await IsCancelled(export, cancel);
        NothingIsHalfDone(p);
        Restored();
        Assert.Equal(All, Loads()[^1]);
    }

    /// <summary>One that works hears the cancel: its process, and all playback has in it, stays.</summary>
    [Fact]
    public async Task A_plugin_that_works_is_stopped_without_ending_its_process()
    {
        var p = Open(kick: "Patient");
        _engine.Prepare(p);
        _engine.RoomFrom = 1L << 40;
        using var cancel = new CancellationTokenSource();
        var export = Export(p, cancel.Token);
        Until(() => Log().Contains("render with 3 loaded"), "the render");
        await IsCancelled(export, cancel, within: 3);
        Assert.Equal((1, true), (_plugins.Host.Generation, _plugins.Host.Running));
        Assert.Null(_engine.Restoring);
        Assert.Equal([All], Loads());
    }

    [Fact]
    public async Task Stopped_by_the_user_the_export_says_which_plugin_and_playbacks_come_back()
    {
        var p = Open(kick: "Never");
        _engine.Prepare(p);
        PluginSlow? slow = null;
        _plugins.Slow += now => slow = now;
        var export = Export(p, CancellationToken.None);
        Until(() => slow is not null, "the plug-in takes long");
        Assert.False(_plugins.StopSlow(slow! with { Name = "Another" }, () => Assert.Fail("it is not that one")));
        Assert.True(_plugins.StopSlow(slow!));
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => export);
        Assert.Equal("Never was stopped after 30 s of loading. Turn it off or try again.", e.Message);
        Assert.Null(slow);
        NothingIsHalfDone(p);
        Restored();
        Assert.Equal(All, Loads()[^1]);
    }

    /// <summary>Playback's plug-ins are still being loaded, and one of them hangs: that is not the export's, which only stops waiting for it.</summary>
    [Fact]
    public async Task Cancel_while_playbacks_own_load_hangs_ends_the_export_only()
    {
        var p = Open(kick: "Endless");
        bool slow = false;
        _plugins.Slow += now => slow = now is not null;
        var load = Task.Run(() => _engine.Prepare(p));
        Until(() => slow, "the load");
        using var cancel = new CancellationTokenSource();
        var export = Export(p, cancel.Token);
        await Task.Delay(300);
        Assert.False(export.IsCompleted);
        await IsCancelled(export, cancel, within: 2);
        Assert.Equal((1, true, false), (_plugins.Host.Generation, _plugins.Host.Running, load.IsCompleted));
        Assert.True(slow);                                      // it is still said, and can be stopped
        _plugins.Host.Terminate();
        await Assert.ThrowsAsync<PluginHostCrashedException>(() => load);
    }

    [Fact]
    public async Task A_render_that_waits_behind_playbacks_load_is_dropped_and_the_load_goes_on()
    {
        var p = Open();
        _plugins.Limits.StopLimit = TimeSpan.FromSeconds(0.5);
        var load = _plugins.Host.CallAsync(Ops.LiveLoad, new LiveArrangement(null, [], [new("snare", [new("d1", Plugin("Endless"), "c", "", false)])], [], [], 4, 1), TimeSpan.FromSeconds(30));
        Until(() => _plugins.Host.Waiting.Any(w => w.Op == Ops.LiveLoad), "the load");
        using var cancel = new CancellationTokenSource();
        var export = Export(p, cancel.Token);
        Until(() => _plugins.Host.Waiting.Any(w => w.Op == Ops.RenderNote), "the render");
        await IsCancelled(export, cancel);
        Assert.Equal((1, true, false), (_plugins.Host.Generation, _plugins.Host.Running, load.IsCompleted));
        NothingIsHalfDone(p);
        _plugins.Host.Terminate();
        await Assert.ThrowsAsync<PluginHostCrashedException>(() => load);
    }

    [Fact]
    public async Task Cancel_does_not_wait_for_the_settings_of_open_windows()
    {
        var p = Open();
        _engine.Prepare(p);
        await Chains.OpenEditor(p, _plugins, _engine, "hat", "h1");
        await _plugins.Host.CallAsync("turn", new { key = PluginService.EditorKey(p.OutDir, "hat", "h1"), state = "VFVSTkVE", asked = "slow" }, TimeSpan.FromSeconds(10));
        using var cancel = new CancellationTokenSource();
        var export = Export(p, cancel.Token, () => _plugins.KeepSettings(cancel.Token));
        Until(() => _plugins.Host.Waiting.Any(w => w.Op == Ops.KeepSettings), "the request");
        await IsCancelled(export, cancel, within: 2);
    }
}
