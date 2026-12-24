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
        _engine.Dispose();
        _plugins.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private ProjectSession Open(int kickNote = 60)
    {
        const int rate = 8000;
        var silence = new AudioBuffer(rate, [new float[rate * 4], new float[rate * 4]]);
        AudioFile.WriteWav(Path.Combine(_folder, "song.wav"), silence);
        var grid = new BeatGrid(Enumerable.Range(0, 9).Select(i => i * 0.5).ToList(), 4, [new TempoSegment(0, 8, 0.5, true, 0)], 4);
        var result = new DrumPipelineResult
        {
            Mix = silence, Beats = null!, MemberDrumStems = new Dictionary<string, AudioBuffer>(), DrumStem = silence,
            Kit = new StemSet([new("kick", silence)]), Alignment = new GridAlignment(grid, 0, 0, "test"),
            SuggestedSections = new(() => new SongSections([new Section(1, 2, "Song")])), TranscribedHits = [], Timings = [],
        };
        var refine = new RefineFile
        {
            InstrumentLanes = [new() { Id = "kick", Type = "kick" }, new() { Id = "hat", Type = "hat" }], PlacedOnly = true, AudioHash = "test",
        };
        var p = ProjectSession.FromResult(Path.Combine(_folder, "song.wav"), _folder, result, refine, new StemCache(Path.Combine(_folder, "stems")));
        var chains = ChainEndpoints.Load(p);
        chains.Lanes["kick"] = new LaneChain([]) { Instrument = Device("k1", "Sw=="), Note = kickNote };
        chains.Lanes["hat"] = new LaneChain([Device("h1", "SA==")]);
        chains.Lanes["main"] = new LaneChain([Device("m1", "TQ==")]);
        chains.Save(ChainEndpoints.PathOf(p));
        return p;
    }

    private ChainDevice Device(string id, string state) => new(id, _plugin, "c", "Synth", "", state);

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
}
