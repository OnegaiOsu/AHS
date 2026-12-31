using AHS.PluginHost.Live;
using AHS.Plugins;
using NAudio.Vst3;
using NAudio.Vst3.Interop;

namespace AHS.PluginHost.Tests;

/// <summary>What plug-ins are told of the song: where it is, whether it plays, and its loop.</summary>
[Collection("NativeSeams")]
public sealed class SongPlaceTests : IDisposable
{
    private const int Rate = 48000, Chunk = LiveMixer.Chunk;
    // The bits of ProcessContext.State.
    private const uint Playing = 1 << 1, Looping = 1 << 2, MusicValid = 1 << 9, LoopValid = 1 << 12, OnwardsValid = 1 << 17;
    private readonly Rig _rig = new();
    private readonly LoadedPlugin _loaded;
    private readonly StandInComponent _plugin;
    private readonly LiveMixer _mixer = new(Rate);
    private readonly float[] _buffer = new float[2 * Chunk];

    public SongPlaceTests()
    {
        _loaded = new(_rig.File("fx"), StandIn.ClassId, Rate, Chunk, HostOptions.Live);
        _plugin = StandIn.All.Values.Last();
    }

    public void Dispose() { _loaded.Dispose(); _rig.Dispose(); }

    private static List<double> Beats(double bpm, double first = 0.518, int count = 200) => [.. Enumerable.Range(0, count).Select(i => first + i * 60 / bpm)];

    // So long a plug-in has to be quiet before it is told of a stop.
    private const int Wait = 4;
    private readonly DeviceRest _rest = new() { After = Wait * Chunk };

    private LivePrepared Song(List<double> beats, int perBar = 4, bool bypass = false) => new()
    {
        Rate = Rate, SongSeconds = 60, Tempo = LiveTempo.From(beats, perBar),
        Lanes = [new LiveLaneState { Id = "lane", Devices = [new LiveChainDevice { Id = "fx", Plugin = _loaded.Plugin, Bypass = bypass, Rest = _rest }], L = new float[Chunk], R = new float[Chunk], DelayLine = new float[2] }],
    };

    private static LiveMix Mix(double[]? loop = null, double speed = 1) => new(1, 1, 1, [], new() { ["lane"] = 1 }, [], loop, false, Speed: speed);

    /// <summary>The next block, and what the plug-in was told with it.</summary>
    private ProcessContext Next()
    {
        int blocks = _plugin.Blocks;
        _mixer.Read(_buffer);
        Assert.Equal(blocks + 1, _plugin.Blocks);
        return _plugin.Song;
    }

    [Theory]
    [InlineData(174, 4)]
    [InlineData(90, 3)]
    [InlineData(120, 4)]
    public void Samples_and_beats_say_the_same_place_at_every_tempo(double bpm, int perBar)
    {
        var tempo = LiveTempo.From(Beats(bpm), perBar)!;
        foreach (double at in new[] { 0, 0.518, 1, 7.25, 40 })
        {
            var here = tempo.At((long)Math.Round(at * Rate), Rate);
            Assert.InRange(here.ProjectTimeSamples - here.ProjectTimeMusic * 60 / bpm * Rate, -1.5, 1.5);
        }
        // As in the export, at the start of the same bar.
        var live = tempo.At((long)Math.Round(0.518 * Rate), Rate);
        var export = ChainRenderer.ContextAt(0, Rate, bpm, 0, perBar, playing: true);
        Assert.InRange(live.ProjectTimeSamples - export.ProjectTimeSamples, -1, 1);
        Assert.Equal(export.ProjectTimeMusic, live.ProjectTimeMusic, 3);
    }

    [Fact]
    public void Samples_go_on_evenly_where_the_tempo_changes_and_never_below_zero()
    {
        var beats = Beats(120, 1, 9);
        beats.AddRange(Enumerable.Range(1, 40).Select(i => beats[8] + i * 60 / 200.0));
        var tempo = LiveTempo.From(beats, 4)!;
        long first = tempo.At(0, Rate).ProjectTimeSamples;
        for (long frame = 0; frame < 12 * Rate; frame += 1000) Assert.Equal(first + frame, tempo.At(frame, Rate).ProjectTimeSamples);
        // The first beat comes later than the bars before it are long.
        var late = LiveTempo.From(Beats(200, 100), 4)!.At(0, Rate);
        Assert.Equal((0L, 0.0), (late.ProjectTimeSamples, late.ProjectTimeMusic));
    }

    [Fact]
    public void A_plug_in_knows_whether_the_song_plays()
    {
        _loaded.Plugin.Watched = true;
        _mixer.Load(Song(Beats(174)));
        _mixer.SetMix(Mix());
        Assert.Equal(0u, Next().State & Playing);
        _mixer.Play(2);
        Assert.Equal(Playing, Next().State & Playing);
        var last = Next();
        _mixer.Stop();
        for (int i = 0; i < Wait; i++) last = Next();
        // A window of it is open, so it goes on. Stopped, the time goes on from there: what moves with the song (an arpeggio, a slow wave) does not stand still under a note tried out.
        for (int i = 0; i < 5; i++)
        {
            var now = Next();
            Assert.Equal(0u, now.State & Playing);
            Assert.Equal(last.ProjectTimeSamples + Chunk, now.ProjectTimeSamples);
            Assert.True(now.ProjectTimeMusic > last.ProjectTimeMusic);
            Assert.Equal(174, now.Tempo);
            last = now;
        }
        _mixer.Play(2);
        Assert.Equal(Playing, Next().State & Playing);
    }

    [Fact]
    public void The_time_that_only_goes_on_does_so_through_seeks_loops_stops_and_edits()
    {
        var beats = Beats(174);
        _mixer.Load(Song(beats));
        _mixer.SetMix(Mix());
        var last = Next();
        void Goes(int blocks)
        {
            for (int i = 0; i < blocks; i++)
            {
                var now = Next();
                Assert.Equal(OnwardsValid, now.State & OnwardsValid);
                Assert.Equal(last.ContinousTimeSamples + Chunk, now.ContinousTimeSamples);
                last = now;
            }
        }
        _mixer.Play(5);
        Goes(5);
        long before = last.ProjectTimeSamples;
        _mixer.Play(1);
        Goes(1);
        Assert.True(last.ProjectTimeSamples < before);          // the song itself went back
        Goes(4);
        _mixer.SetMix(Mix([1, 1.05]));
        Goes(40);
        _mixer.Load(Song(beats));
        Goes(4);
        _mixer.Stop();
        Goes(4);
        _mixer.Load(Song(beats, bypass: true));                 // off, it still gets the values it is given
        _loaded.Plugin.QueueProcessorParameter(StandInComponent.Knob, 0.5);
        Goes(HostOptions.TakeBlocks);
        _mixer.Load(Song(beats));
        Goes(4);
    }

    [Fact]
    public void A_plug_in_knows_the_loop_and_never_gets_a_place_past_its_end()
    {
        const double bpm = 150, beat = 60 / bpm;
        _mixer.Load(Song(Beats(bpm, 0)));
        _mixer.SetMix(Mix());
        _mixer.Play(0);
        Assert.Equal(0u, Next().State & (Looping | LoopValid));
        // From beat 4 to beat 4 and a bit, a whole number of blocks.
        double start = 4 * beat, end = start + 10 * Chunk / (double)Rate;
        _mixer.SetMix(Mix([start, end]));
        _mixer.Play(start);
        for (int i = 0; i < 35; i++)
        {
            var now = Next();
            Assert.Equal(Looping | LoopValid | MusicValid, now.State & (Looping | LoopValid | MusicValid));
            Assert.Equal(256 + 4, now.CycleStartMusic, 3);
            Assert.Equal(256 + end / beat, now.CycleEndMusic, 3);
            Assert.Equal(now.CycleStartMusic + i % 10 * Chunk / (double)Rate / beat, now.ProjectTimeMusic, 3);
        }
        _mixer.SetMix(Mix());
        Assert.Equal(0u, Next().State & (Looping | LoopValid));
    }

    [Fact]
    public void Without_a_grid_it_is_the_same_at_120_as_in_the_export()
    {
        _mixer.Load(Song([]));
        _mixer.SetMix(Mix([1, 2]));
        _mixer.Play(1.5);
        var now = Next();
        Assert.Equal(Playing | Looping, now.State & (Playing | Looping));
        Assert.Equal((120, 256 + 3, 256 + 2, 256 + 4), (now.Tempo, now.ProjectTimeMusic, now.CycleStartMusic, now.CycleEndMusic));
        _mixer.Stop();
        for (int i = 0; i < Wait; i++) Next();
        Assert.Equal(0u, Next().State & Playing);
    }

    [Fact]
    public void Slower_playback_tells_the_songs_own_time()
    {
        _mixer.Load(Song(Beats(150, 0)));
        _mixer.SetMix(Mix(speed: 0.5));
        var told = new List<ProcessContext>();
        StandIn.OnProcess = p => told.Add(p.Song);
        _mixer.Play(4);
        for (int i = 0; i < 60; i++) _mixer.Read(_buffer);
        Assert.True(told.Count > 20);
        Assert.All(told, t => Assert.Equal((150, Playing), (t.Tempo, t.State & Playing)));
        // Each block begins where the one before ended.
        long size = told[1].ProjectTimeSamples - told[0].ProjectTimeSamples;
        Assert.InRange(size, 1, Chunk);
        for (int i = 1; i < told.Count; i++)
            Assert.Equal((size, size), (told[i].ProjectTimeSamples - told[i - 1].ProjectTimeSamples, told[i].ContinousTimeSamples - told[i - 1].ContinousTimeSamples));
    }

    /// <summary>The stand-ins ring on for so many blocks each, by their number.</summary>
    private static Dictionary<int, int> Ringing()
    {
        var left = new Dictionary<int, int>();
        StandIn.OnSound = (p, sides) =>
        {
            left.TryGetValue(p.Number, out int more);
            left[p.Number] = more - 1;
            foreach (var side in sides) Array.Fill(side, more > 0 ? 0.1f : 0);
        };
        return left;
    }

    [Fact]
    public void A_plug_in_hears_of_a_stop_once_its_echo_has_died_away_and_then_rests()
    {
        var ringing = Ringing();
        var beats = Beats(174);
        _mixer.Load(Song(beats));
        _mixer.SetMix(Mix());
        _mixer.Play(2);
        Next();
        _mixer.Stop();
        ringing[_plugin.Number] = 20;
        var last = _plugin.Song;
        for (int i = 0; i < 20 + Wait; i++)
        {
            if (i == 10) _mixer.Load(Song(beats));              // an edit under it changes nothing of that
            var now = Next();
            Assert.Equal(Playing, now.State & Playing);
            Assert.Equal(last.ProjectTimeSamples + Chunk, now.ProjectTimeSamples);
            last = now;
        }
        Assert.Equal(0u, Next().State & Playing);
        int blocks = _plugin.Blocks;
        for (int i = 0; i < 10; i++) _mixer.Read(_buffer);
        Assert.Equal(blocks, _plugin.Blocks);
        // What comes after it finds the song stopped, and is not taken for a start.
        ringing[_plugin.Number] = 10;
        _loaded.Plugin.QueueProcessorParameter(StandInComponent.Knob, 0.5);
        for (int i = 0; i < 10 + Wait; i++) Assert.Equal(0u, Next().State & Playing);
    }

    [Fact]
    public void Play_again_under_an_echo_is_no_stop_and_start()
    {
        var ringing = Ringing();
        _mixer.Load(Song(Beats(174)));
        _mixer.SetMix(Mix());
        _mixer.Play(2);
        long place = Next().ProjectTimeSamples;
        _mixer.Stop();
        ringing[_plugin.Number] = 50;
        var last = _plugin.Song;
        for (int i = 0; i < 10; i++) { var now = Next(); Assert.Equal(Playing, now.State & Playing); last = now; }
        _mixer.Play(2);
        var again = Next();
        Assert.Equal((Playing, place, last.ContinousTimeSamples + Chunk), (again.State & Playing, again.ProjectTimeSamples, again.ContinousTimeSamples));
        Assert.Equal(place + Chunk, Next().ProjectTimeSamples);
    }

    [Fact]
    public void One_that_never_goes_quiet_hears_of_the_stop_all_the_same()
    {
        var ringing = Ringing();
        _mixer.Load(Song(Beats(174)));
        _mixer.SetMix(Mix());
        _mixer.Play(2);
        Next();
        _mixer.Stop();
        ringing[_plugin.Number] = int.MaxValue;
        int blocks = 0;
        while ((Next().State & Playing) != 0) blocks++;
        Assert.Equal((int)Math.Ceiling(DeviceRest.Longest * (double)Rate / Chunk), blocks);
        for (int i = 0; i < 10; i++) Assert.Equal(0u, Next().State & Playing);
    }

    [Fact]
    public void A_note_tried_out_under_an_echo_keeps_the_echo_and_one_after_it_finds_the_song_stopped()
    {
        StandIn.Instrument = true;
        using var synth = new LoadedPlugin(_rig.File("synth"), StandIn.ClassId, Rate, Chunk, HostOptions.Live);
        var plugin = StandIn.All.Values.MaxBy(p => p.Number)!;
        _mixer.Load(new LivePrepared
        {
            Rate = Rate, SongSeconds = 60, Tempo = LiveTempo.From(Beats(174), 4),
            Lanes = [new LiveLaneState { Id = "lane", Devices = [], Instrument = new LiveChainDevice { Id = "synth", Plugin = synth.Plugin, Bypass = false, Rest = _rest }, L = new float[Chunk], R = new float[Chunk], DelayLine = new float[2] }],
        });
        _mixer.SetMix(Mix());
        _mixer.Play(2);
        for (int i = 0; i < 4; i++) _mixer.Read(_buffer);
        _mixer.Stop();
        _mixer.Read(_buffer); _mixer.Read(_buffer);
        _mixer.PreviewNotes("lane", [60], 0.8f, 0.2);
        int note = (int)(0.2 * Rate / Chunk);
        for (int i = 0; i < note; i++) { _mixer.Read(_buffer); Assert.Equal(Playing, plugin.Song.State & Playing); }
        for (int i = 0; i < 3 * Wait; i++) _mixer.Read(_buffer);
        Assert.Equal(0u, plugin.Song.State & Playing);
        int blocks = plugin.Blocks;
        _mixer.PreviewNotes("lane", [60], 0.8f, 0.2);
        for (int i = 0; i < note; i++) { _mixer.Read(_buffer); Assert.Equal(0u, plugin.Song.State & Playing); }
        Assert.Equal(blocks + note, plugin.Blocks);
    }

    [Fact]
    public void In_a_chain_each_hears_of_the_stop_when_it_is_quiet_itself()
    {
        using var second = new LoadedPlugin(_rig.File("group"), StandIn.ClassId, Rate, Chunk, HostOptions.Live);
        var onGroup = StandIn.All.Values.MaxBy(p => p.Number)!;
        using var third = new LoadedPlugin(_rig.File("main"), StandIn.ClassId, Rate, Chunk, HostOptions.Live);
        var onMain = StandIn.All.Values.MaxBy(p => p.Number)!;
        LiveGroupState Bus(string id, LoadedPlugin plugin) => new()
        {
            Id = id, Devices = [new LiveChainDevice { Id = id, Plugin = plugin.Plugin, Bypass = false, Rest = new() { After = Wait * Chunk } }],
            L = new float[Chunk], R = new float[Chunk], DelayLine = new float[2],
        };
        // Main's own echo is longer than the group's, and that one is longer than the lane's, which has none.
        var left = new Dictionary<int, int>();
        StandIn.OnSound = (p, sides) =>
        {
            left.TryGetValue(p.Number, out int more);
            left[p.Number] = more - 1;
            if (more > 0) foreach (var side in sides) Array.Fill(side, 0.1f);
        };
        _mixer.Load(new LivePrepared
        {
            Rate = Rate, SongSeconds = 60, Tempo = LiveTempo.From(Beats(174), 4),
            Lanes = [new LiveLaneState { Id = "lane", Group = 0, Devices = [new LiveChainDevice { Id = "fx", Plugin = _loaded.Plugin, Bypass = false, Rest = _rest }], L = new float[Chunk], R = new float[Chunk], DelayLine = new float[2] }],
            Groups = [Bus("group", second)], Main = Bus("main", third),
        });
        _mixer.SetMix(Mix());
        _mixer.Play(2);
        for (int i = 0; i < 4; i++) _mixer.Read(_buffer);
        _mixer.Stop();
        (left[onGroup.Number], left[onMain.Number]) = (20, 40);
        var told = new Dictionary<int, int>();
        for (int i = 0; i < 80; i++)
        {
            _mixer.Read(_buffer);
            foreach (var p in new[] { _plugin, onGroup, onMain }) if ((p.Song.State & Playing) == 0) told.TryAdd(p.Number, i);
        }
        Assert.Equal((Wait, 20 + Wait, 40 + Wait), (told[_plugin.Number], told[onGroup.Number], told[onMain.Number]));
    }

    /// <summary>Sounds made before stay as they are: a render tells a plug-in what it always did.</summary>
    [Fact]
    public void A_render_tells_its_plug_ins_what_it_did_before()
    {
        string wav = Path.ChangeExtension(_rig.File("in"), ".wav");
        using (var writer = new NAudio.Wave.WaveFileWriter(wav, NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2))) writer.WriteSamples(new float[9600], 0, 9600);
        var told = new List<ProcessContext>();
        StandIn.OnProcess = p => told.Add(p.Song);
        ChainRenderer.Render(new RenderArgs([new RenderDevice(_rig.File("fx"), StandIn.ClassId, "")], wav, wav + ".out.wav", new RenderRules(), Bpm: 150, BeatsPerBar: 3));
        int first = told.FindIndex(t => (t.State & Playing) != 0);
        Assert.InRange(first, 1, told.Count - 2);
        long start = (long)Math.Round(64 * 3 * 60 / 150.0 * Rate);
        for (int i = 0; i < told.Count; i++)
        {
            long at = start + (told[1 + first].ProjectTimeSamples - told[first].ProjectTimeSamples) * Math.Max(0, i - first);
            Assert.Equal((at, at), (told[i].ProjectTimeSamples, told[i].ContinousTimeSamples));
            Assert.Equal(0u, told[i].State & (Looping | LoopValid));
        }
    }
}
