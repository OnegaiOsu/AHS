using AHS.PluginHost.Live;
using AHS.Plugins;

namespace AHS.PluginHost.Tests;

/// <summary>Plug-ins with nothing to do are not run while the song plays, and nothing of the sound is missing or late for it.</summary>
[Collection("NativeSeams")]
public sealed class RestingTests : IDisposable
{
    private const int Rate = 48000, Chunk = LiveMixer.Chunk;
    /// <summary>The blocks it is silent for before it rests.</summary>
    private const int Wait = DeviceRest.Longest * Rate / Chunk;
    private readonly Rig _rig = new();
    private readonly List<LoadedPlugin> _loaded = [];
    private readonly float[] _buffer = new float[2 * Chunk];
    private static readonly float[][] Sound = MixerStateTests.Flat(1000, 0.5f);

    public void Dispose() { foreach (var l in _loaded) l.Dispose(); _rig.Dispose(); }

    private (LiveChainDevice Device, StandInComponent Plugin) Load(string name, uint tail = 0)
    {
        StandIn.Tail = tail;
        var loaded = new LoadedPlugin(_rig.File(name), StandIn.ClassId, Rate, Chunk, HostOptions.Live);
        _loaded.Add(loaded);
        return (new LiveChainDevice { Id = name, Plugin = loaded.Plugin, Bypass = false, Rest = new() { After = 4 * Chunk } }, StandIn.All.Values.MaxBy(p => p.Number)!);
    }

    private static LiveLaneState Lane(string id, LiveChainDevice[] devices, LiveChainDevice? instrument = null, int delay = 0) =>
        new() { Id = id, Devices = devices, Instrument = instrument, L = new float[Chunk], R = new float[Chunk], Delay = delay, DelayLine = new float[2 * Math.Max(1, delay)] };

    private static LivePrepared Song(LiveLaneState[] lanes, LiveHitState[] hits, LiveChainDevice[]? main = null, int late = 0, LiveCurveState[]? curves = null) => new()
    {
        Rate = Rate, SongSeconds = 200, Lanes = lanes, Hits = hits, MaxLatency = late, Main = new() { Id = "main", Devices = main ?? [] }, Curves = curves ?? [],
    };

    private static LiveHitState Hit(long frame, int lane = 0) => new(frame, lane, Sound, 0, 1000, 1, 1, 1, 1);

    private static LiveMix Mix(double[]? loop = null, string[]? muted = null, double speed = 1) => new(1, 1, 1, [], new() { ["a"] = 1, ["b"] = 1 }, [.. muted ?? []], loop, false, Limit: false, Speed: speed);

    /// <summary>A mixer that has played from the start until what is silent rests.</summary>
    private LiveMixer Resting(LivePrepared song, LiveMix? mix = null, bool offline = false)
    {
        var mixer = new LiveMixer(Rate) { Offline = offline };
        mixer.Load(song);
        mixer.SetMix(mix ?? Mix());
        mixer.Play(0);
        Read(mixer, Wait + 20);
        return mixer;
    }

    private void Read(LiveMixer mixer, int blocks) { for (int i = 0; i < blocks; i++) mixer.Read(_buffer); }

    /// <summary>How many of the next blocks it gets.</summary>
    private int Gets(LiveMixer mixer, StandInComponent plugin, int of = 10) { int before = plugin.Blocks; Read(mixer, of); return plugin.Blocks - before; }

    [Fact]
    public void A_silent_chain_rests_and_gets_the_next_hit_from_its_first_frame()
    {
        const int late = 1000, again = (Wait + 60) * Chunk + 37;
        StandIn.OnSound = (_, _) => { };                    // what comes in goes out
        float[] Run(bool rests)
        {
            var (one, plugin) = Load("one"); var (two, _) = Load("two"); var (last, _) = Load("main");
            var mixer = new LiveMixer(Rate) { Rendering = !rests };
            mixer.Load(Song([Lane("a", [one, two], delay: late)], [Hit(50), Hit(again)], [last], late));
            mixer.SetMix(Mix());
            mixer.Play(0);
            int before = plugin.Blocks;
            Read(mixer, Wait);
            Assert.Equal(before + Wait, plugin.Blocks);
            Read(mixer, 50);
            Assert.Equal(rests, mixer.Rested > 0);
            if (rests) Assert.Equal(0, Gets(mixer, plugin, 5)); else Read(mixer, 5);
            var heard = new float[2 * 30 * Chunk];
            mixer.Read(heard);
            return heard;
        }
        var (rested, ran) = (Run(true), Run(false));
        Assert.Equal(ran, rested);
        Assert.Contains(rested, x => x > 0.4f);
    }

    [Fact]
    public void A_muted_lane_rests_and_is_there_again_when_it_is_not()
    {
        var (muted, silent) = Load("a"); var (other, plays) = Load("b");
        StandIn.OnSound = (_, _) => { };
        LiveHitState[] hits = [.. Enumerable.Range(0, 20000).Select(i => Hit(i / 2 * 1000, i % 2))];
        var mixer = Resting(Song([Lane("a", [muted]), Lane("b", [other])], hits), Mix(muted: ["a"]));
        Assert.Equal((0, 10), (Gets(mixer, silent), Gets(mixer, plays)));
        float quiet = _buffer.Max();
        mixer.SetMix(Mix());
        Assert.InRange(Gets(mixer, silent), 6, 10);         // from the next hit on, a few blocks away
        Assert.Equal(2 * quiet, _buffer.Max(), 0.01f);
    }

    [Fact]
    public void What_still_sounds_or_may_sound_again_does_not_rest()
    {
        var (rings, ringing) = Load("rings"); var (endless, never) = Load("endless", uint.MaxValue); var (longer, echo) = Load("longer", (Wait + 200) * Chunk);
        StandIn.OnSound = (p, sides) => { foreach (var side in sides) Array.Fill(side, p == ringing ? 2e-5f : 0); };
        var mixer = Resting(Song([Lane("a", [rings]), Lane("b", [endless]), Lane("c", [longer])], []));
        Assert.Equal((10, 10, 10), (Gets(mixer, ringing), Gets(mixer, never), Gets(mixer, echo)));
        Read(mixer, 200);
        Assert.Equal((10, 10, 0), (Gets(mixer, ringing), Gets(mixer, never), Gets(mixer, echo)));
    }

    [Fact]
    public void A_sound_that_begins_too_quiet_to_count_reaches_it_whole()
    {
        var (one, plugin) = Load("one");
        var mixer = Resting(Song([Lane("a", [one])], [new((Wait + 100) * Chunk, 0, MixerStateTests.Flat(5 * Chunk, 1e-6f), 0, 5 * Chunk, 1, 1, 1, 1)]));
        Assert.Equal(0, Gets(mixer, plugin));
        Read(mixer, 70);
        Assert.Equal(5, Gets(mixer, plugin));
    }

    [Fact]
    public void A_note_wakes_an_instrument_at_its_very_frame()
    {
        StandIn.Instrument = true;
        var (synth, plugin) = Load("synth");
        const int at = (Wait + 40) * Chunk + 99;
        long said = -1;
        synth.Plugin!.BlockObserver = (_, _, events, n) => { for (int i = 0; i < n; i++) if (events[i].Type == 0) said = (long)(plugin.Blocks) * 1000 + events[i].SampleOffset; };
        var mixer = Resting(Song([Lane("a", [], synth)], [new(at, 0, null, 0, 0, 1, 1, 1, 0.8f, Note: 60, NoteFrames: 1000)]));
        Assert.Equal(0, Gets(mixer, plugin));
        Read(mixer, 10);
        int before = plugin.Blocks;
        mixer.Read(_buffer);
        Assert.Equal(before + 1, plugin.Blocks);
        Assert.Equal(99, said % 1000);
        // It goes on until it has been silent for as long again.
        Assert.Equal(Wait, Gets(mixer, plugin, Wait));
    }

    [Fact]
    public void Values_wake_it_by_hand_and_by_a_curve()
    {
        var (one, plugin) = Load("one");
        double at = (Wait + 50) * Chunk / (double)Rate;
        var curve = new LiveCurveState("a", new LiveCurve("one", StandInComponent.Knob, [0, at], [0.25, 0.75], [0], 0), Rate, () => [], 0) { Plugin = one.Plugin };
        var mixer = Resting(Song([Lane("a", [one])], [], curves: [curve]));
        Assert.Equal(0, Gets(mixer, plugin));
        Read(mixer, 30);
        Assert.Equal(0.75, plugin.Sound, 3);
        Assert.Equal(10, Gets(mixer, plugin));
        Read(mixer, Wait);
        Assert.Equal(0, Gets(mixer, plugin));
        one.Plugin!.QueueProcessorParameter(StandInComponent.Knob, 0.5);
        Read(mixer, 20);
        Assert.Equal(0.5, plugin.Sound, 3);
    }

    [Fact]
    public void Another_place_in_the_song_wakes_it()
    {
        var (one, plugin) = Load("one");
        var mixer = Resting(Song([Lane("a", [one])], []));
        Assert.Equal(0, Gets(mixer, plugin));
        mixer.Play(100);
        Assert.Equal(10, Gets(mixer, plugin));
        // Silent before it played says nothing of what it does while it plays.
        mixer.Stop();
        Read(mixer, 100);
        Assert.Equal(0, Gets(mixer, plugin));
        mixer.Play(5);
        Assert.Equal(Wait, Gets(mixer, plugin, Wait));
        Assert.Equal(0, Gets(mixer, plugin));
    }

    [Theory]
    [InlineData(1, 0)]           // heard all the way round more than once
    [InlineData(40, 1)]          // what comes later in it nobody has heard yet
    public void Round_a_loop_it_rests_only_when_all_of_that_was_silent(int seconds, int wakes)
    {
        var (one, plugin) = Load("one");
        var mixer = Resting(Song([Lane("a", [one])], []), Mix([0, seconds]));
        Read(mixer, 200);                                   // the first time back at its start wakes it
        Assert.Equal(0, Gets(mixer, plugin));
        Assert.Equal(wakes == 0, Gets(mixer, plugin, (seconds + 5) * Rate / Chunk) == 0);
        Read(mixer, Wait);
        // Another loop goes to a place it was not at.
        mixer.SetMix(Mix([100, 101]));
        mixer.Play(100.5);
        Read(mixer, Wait + 300);
        Assert.Equal(0, Gets(mixer, plugin));
        mixer.SetMix(Mix([20, 21]));
        Assert.Equal(10, Gets(mixer, plugin));
    }

    [Fact]
    public void A_file_that_is_made_gets_every_block()
    {
        var (one, plugin) = Load("one"); var (two, second) = Load("two");
        var mixer = Resting(Song([Lane("a", [one])], []), offline: true);
        Assert.Equal(10, Gets(mixer, plugin));
        var playback = Resting(Song([Lane("a", [two])], []));
        Assert.Equal(0, Gets(playback, second));
        playback.Rendering = true;
        Assert.Equal(10, Gets(playback, second));
    }

    [Fact]
    public void Slowed_down_it_rests_too()
    {
        var (one, plugin) = Load("one");
        var mixer = Resting(Song([Lane("a", [one])], []), Mix(speed: 0.5));
        Read(mixer, Wait + 50);
        Assert.Equal(0, Gets(mixer, plugin));
    }
}
