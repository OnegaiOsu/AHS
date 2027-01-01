using AHS.Plugins;
using AHS.PluginHost.Live;

namespace AHS.PluginHost.Tests;

/// <summary>The live engine's mixer, read like an output device would, with no device and no plug-ins.</summary>
public sealed class LiveMixerTests
{
    private const int Rate = 48000;

    private static LiveMix Mix(double[]? loop = null) => new(1, 1, 1, [], new() { ["kick"] = 1 }, [], loop, false);

    private static LiveLaneState Lane() => new()
    {
        Id = "kick", Devices = [], L = new float[LiveMixer.Chunk], R = new float[LiveMixer.Chunk], DelayLine = new float[2],
    };

    private static float[][] Impulse(int length, float value = 0.5f)
    {
        var data = new float[length];
        data[0] = value;
        return [data, (float[])data.Clone()];
    }

    private static LiveHitState Hit(long frame, float[][] data, float left = 1, float right = 1) =>
        new(frame, 0, data, 0, data[0].Length, left, right, 1, 1);

    private static float[] Read(LiveMixer mixer, int frames)
    {
        var buffer = new float[frames * 2];
        for (int at = 0; at < frames; at += 480) mixer.Read(buffer.AsSpan(at * 2, Math.Min(480, frames - at) * 2));
        return buffer;
    }

    private static LiveMixer Start(LivePrepared prepared, LiveMix mix)
    {
        var mixer = new LiveMixer(Rate);
        mixer.Load(prepared);
        mixer.SetMix(mix);
        mixer.Play(0);
        mixer.Skip();
        return mixer;
    }


    private static LiveLaneState GroupedLane(string id) => new()
    {
        Id = id, Devices = [], L = new float[LiveMixer.Chunk], R = new float[LiveMixer.Chunk], DelayLine = new float[2], Group = 0,
    };

    private static LiveGroupState Group(params LiveChainDevice[] devices) => new()
    {
        Id = "group:g1", Devices = devices, L = new float[LiveMixer.Chunk], R = new float[LiveMixer.Chunk], DelayLine = new float[2],
    };

    private static LiveChainDevice Halve()
    {
        var device = new LiveChainDevice { Id = "u", Native = NativeProcessor.Create("native:utility", "{\"gainDb\":-6.0206}", Rate), Bypass = false };
        return device;
    }

    private static LiveMix GroupMix(double group = 1) => new(1, 1, 1, [], new() { ["kick"] = 1, ["snare"] = 1, ["group:g1"] = group }, [], null, false);

    [Fact]
    public void Plug_ins_run_at_the_songs_tempo_and_place_in_the_bar_as_in_the_export()
    {
        // 124 BPM, the first downbeat at 0.518 s.
        const double beat = 60 / 124.0, first = 0.518;
        var beats = Enumerable.Range(0, 200).Select(i => first + i * beat).ToList();
        var prepared = new LivePrepared { Rate = Rate, Lanes = [Lane()], SongSeconds = 60, Tempo = LiveTempo.From(beats, 4) };
        var mixer = new LiveMixer(Rate);
        mixer.Load(prepared);
        mixer.SetMix(Mix());
        // Bar 5, beat 3 and a half.
        long frame = (long)Math.Round((first + 18.5 * beat) * Rate);
        mixer.Play(frame / (double)Rate);
        mixer.Read(new float[2 * LiveMixer.Chunk]);
        var live = mixer.Context!.Value;
        var export = ChainRenderer.ContextAt(0, Rate, 124, 2.5, 4, playing: true);
        Assert.Equal(export.Tempo, live.Tempo);
        Assert.Equal(export.ProjectTimeMusic - export.BarPositionMusic, live.ProjectTimeMusic - live.BarPositionMusic, 3);
        Assert.Equal(export.TimeSigNumerator, live.TimeSigNumerator);
        // A chunk later the beats have moved on by it.
        mixer.Read(new float[2 * LiveMixer.Chunk]);
        Assert.Equal(live.ProjectTimeMusic + LiveMixer.Chunk / (double)Rate / beat, mixer.Context!.Value.ProjectTimeMusic, 6);
        // Stopped, a note tried out still has moving time.
        mixer.Stop();
        mixer.Read(new float[2 * LiveMixer.Chunk]);
        double stopped = mixer.Context!.Value.ProjectTimeMusic;
        mixer.Read(new float[2 * LiveMixer.Chunk]);
        Assert.True(mixer.Context!.Value.ProjectTimeMusic > stopped);
        // Before the first beat.
        Assert.InRange(prepared.Tempo!.At(0, Rate).ProjectTimeMusic, 254, 255);
    }

    [Fact]
    public void A_groups_devices_run_on_its_tracks_summed_and_its_level_comes_after()
    {
        // Two tracks of 0.2 together are 0.4 on the bus; the utility halves it; the group's level (0.5) halves it again.
        var hits = new[] { new LiveHitState(100, 0, Impulse(10, 0.2f), 0, 10, 1, 1, 1, 1), new LiveHitState(100, 1, Impulse(10, 0.2f), 0, 10, 1, 1, 1, 1) };
        var prepared = new LivePrepared { Rate = Rate, Lanes = [GroupedLane("kick"), GroupedLane("snare")], Groups = [Group(Halve())], Hits = hits, SongSeconds = 10 };
        var mixer = Start(prepared, GroupMix(0.5));
        var output = Read(mixer, 960);
        Assert.Equal(0.1f, output[200], 3);
        Assert.True(prepared.Groups[0].Meter > 0.09f);
    }

    private static LiveChainDevice MainLimiter(double ceilingDb)
    {
        var device = new LiveChainDevice { Id = "lim", Native = NativeProcessor.Create("native:limiter", $"{{\"ceilingDb\":{ceilingDb},\"releaseMs\":60,\"lookaheadMs\":1.5}}", Rate), Bypass = false };
        return device;
    }

    [Fact]
    public void Mains_devices_run_once_on_every_track_summed_not_once_per_track()
    {
        // Two tracks of 0.6 are 1.2 together. One limiter at -6 dB (0.5) on the sum holds the sum at 0.5;
        // a limiter per track would have let each through at 0.5 and summed to 1.0.
        var loud = new[] { Enumerable.Repeat(0.6f, 2000).ToArray(), Enumerable.Repeat(0.6f, 2000).ToArray() };
        var hits = new[] { new LiveHitState(0, 0, loud, 0, 2000, 1, 1, 1, 1), new LiveHitState(0, 1, loud, 0, 2000, 1, 1, 1, 1) };
        var main = new LiveGroupState { Id = "main", Devices = [MainLimiter(-6.0206)] };
        var prepared = new LivePrepared
        {
            Rate = Rate, Lanes = [Lane(), new LiveLaneState { Id = "snare", Devices = [], L = new float[LiveMixer.Chunk], R = new float[LiveMixer.Chunk], DelayLine = new float[2] }],
            Main = main, Hits = hits, MaxLatency = main.Latency, SongSeconds = 10,
        };
        var output = Read(Start(prepared, GroupMix()), 1900);
        var tail = output.Skip(2 * 400).Take(2 * 1000).ToArray();           // after the look-ahead has settled
        Assert.InRange(tail.Max(Math.Abs), 0.45f, 0.5013f);
        Assert.True(main.Meter > 0.4f);                                       // Main's meter is the sum after its devices
    }

    [Fact]
    public void A_limiter_reports_how_far_it_turned_the_sound_down()
    {
        var limiter = NativeProcessor.Create("native:limiter", "{\"ceilingDb\":-6.0206,\"releaseMs\":60,\"lookaheadMs\":1.5}", Rate)!;
        var l = Enumerable.Repeat(1f, 480).ToArray(); var r = (float[])l.Clone();
        limiter.Process(l, r, 480);
        Assert.InRange(limiter.TakeReductionDb(), 5.9f, 6.1f);
        Assert.Equal(0, limiter.TakeReductionDb());
    }

    [Fact]
    public void A_group_without_devices_only_carries_its_level_over_its_tracks()
    {
        var hits = new[] { new LiveHitState(100, 0, Impulse(10, 0.2f), 0, 10, 1, 1, 1, 1), new LiveHitState(100, 1, Impulse(10, 0.2f), 0, 10, 1, 1, 1, 1) };
        var prepared = new LivePrepared { Rate = Rate, Lanes = [GroupedLane("kick"), GroupedLane("snare")], Groups = [Group()], Hits = hits, SongSeconds = 10 };
        var output = Read(Start(prepared, GroupMix(0.5)), 960);
        Assert.Equal(0.2f, output[200], 3);                 // (0.2 + 0.2) * 0.5
        Assert.True(prepared.Groups[0].Meter > 0.09f);      // it still shows its loudest track
    }

    [Fact]
    public void A_hit_sounds_on_its_own_frame_with_its_pan()
    {
        var mixer = Start(new LivePrepared { Rate = Rate, Lanes = [Lane()], Hits = [Hit(1000, Impulse(100), 1f, 0.5f)], SongSeconds = 10 }, Mix());
        var output = Read(mixer, 4800);
        Assert.Equal(2000, Array.FindIndex(output, v => v != 0));      // frame 1000, left channel
        Assert.Equal(0.5f, output[2000], 3);
        Assert.Equal(0.25f, output[2001], 3);
        Assert.Equal(4800 / (double)Rate, mixer.Position(0), 6);
    }

    [Fact]
    public void A_hit_on_no_track_plays_nothing_and_stops_nothing()
    {
        var sample = Impulse(10);
        foreach (int lane in new[] { -1, -4, 1, 99, int.MinValue })
        {
            LiveHitState[] hits = [Hit(100, sample), new(200, lane, sample, 0, 10, 1, 1, 1, 1), new(210, lane, null, 0, 0, 1, 1, 1, 1, PostGain: 0.1f), Hit(300, sample), Hit(2000, sample)];
            var mixer = Start(new LivePrepared { Rate = Rate, Lanes = [Lane()], Hits = hits, SongSeconds = 10 }, Mix());
            var output = Read(mixer, 4800);
            Assert.Equal([100, 300, 2000], Enumerable.Range(0, 4800).Where(i => output[2 * i] != 0));
            Assert.Equal(0.5f, output[2 * 2000], 5);
            Assert.True(mixer.IsPlaying);
        }
    }

    [Fact]
    public void The_loop_wraps_and_plays_its_hits_again()
    {
        var sample = Impulse(10);
        var mixer = Start(new LivePrepared { Rate = Rate, Lanes = [Lane()], Hits = [Hit(100, sample), Hit(5000, sample)], SongSeconds = 10 },
                          Mix(loop: [0, 0.02]));
        var output = Read(mixer, 960 * 3);
        var onsets = Enumerable.Range(0, 960 * 3).Where(i => output[2 * i] > 0.1f).ToList();
        Assert.Equal([100, 1060, 2020], onsets);
    }

    /// <summary>A kick (0, the hitnormal), a snare (1), a bass (2, a synth with the hitnormal) and a lead (3, a synth); the kick and the snare in a group.</summary>
    private static LivePrepared Filled(params (long Frame, int[] Lanes, float[] Levels)[] moments) => Filled(false, null, moments);

    private static LivePrepared Filled(bool skin, int[]? which, params (long Frame, int[] Lanes, float[] Levels)[] moments) => new()
    {
        Rate = Rate, SongSeconds = 10, Lanes = [GroupedLane("kick"), GroupedLane("snare"), GroupedLane("bass"), GroupedLane("lead")], Groups = [Group()],
        Fill = new()
        {
            Sounds = [new(Impulse(10, 0.4f)), new(Impulse(10, 0.2f)), new([[], []])], Which = which ?? new int[moments.Length], Skin = skin, Level = 0.5f, UnderSynths = 0.25f, Normal = [true, false, true, false], Synth = [false, false, true, true],
            Frames = [.. moments.Select(m => m.Frame)], Lanes = [.. moments.Select(m => m.Lanes)], Levels = [.. moments.Select(m => m.Levels)],
        },
    };

    private static LiveMix FillMix(double pattern = 1, double group = 1, double snare = 1, double[]? loop = null, bool fill = true, params string[] muted) =>
        new(1, 1, pattern, [], new() { ["snare"] = snare, ["group:g1"] = group }, [.. muted], loop, false, Limit: false, Fill: fill);

    [Fact]
    public void A_moment_without_a_hitnormal_gets_the_default_one_as_loud_as_its_loudest_sound()
    {
        // The snare alone at 0.8, the kick with it, the bass alone, the bass with the snare, the lead alone, and the snare over 100 %.
        LivePrepared Moments() => Filled((100, [1], [0.8f]), (200, [0, 1], [1, 0.8f]), (300, [2], [0.6f]), (400, [2, 1], [0.6f, 1]), (500, [3], [0.1f]), (600, [1], [2]));
        float[] At(LiveMix mix)
        {
            var output = Read(Start(Moments(), mix), 960);
            Assert.All(Enumerable.Range(0, 960).Where(i => i is < 100 or > 600 || i % 100 != 0), i => Assert.Equal(0, output[2 * i]));
            return [.. Enumerable.Range(1, 6).Select(i => output[200 * i])];
        }
        static void Same(float[] expected, float[] heard) => Assert.All(expected.Zip(heard), x => Assert.Equal(x.First, x.Second, 4));
        float full = (float)AHS.Core.Audio.LineBoost.Line(2), half = (float)AHS.Core.Audio.LineBoost.Line(1);
        Same([0.4f * 0.5f * 0.8f, 0, 0.4f * 0.25f * 0.6f, 0, 0.4f * 0.5f * 0.1f, 0.4f * 0.5f * full], At(FillMix()));
        // The track's, the group's and Main's faders move it with the sounds.
        Same([0.4f * 0.5f * 0.1f, 0, 0.4f * 0.25f * 0.15f, 0, 0.4f * 0.5f * 0.025f, 0.4f * 0.5f * 0.25f], At(FillMix(pattern: 0.5, group: 0.5, snare: 0.5)));
        // The kick muted: its moment has no hitnormal now. The snare muted: the bass is alone.
        Same([0.4f * 0.5f * 0.8f, 0.4f * 0.5f * 0.8f, 0.4f * 0.25f * 0.6f, 0, 0.4f * 0.5f * 0.1f, 0.4f * 0.5f * full], At(FillMix(muted: "kick")));
        Same([0, 0, 0.4f * 0.25f * 0.6f, 0.4f * 0.25f * 0.6f, 0.4f * 0.5f * 0.1f, 0], At(FillMix(muted: "snare")));
        Same([0, 0, 0, 0, 0, 0], At(FillMix(muted: ["kick", "snare", "bass", "lead"])));
        Same([0, 0, 0, 0, 0, 0], At(FillMix(pattern: 0)));
        Same([0, 0, 0, 0, 0, 0], At(FillMix(fill: false)));                 // a track is soloed
        Assert.Equal(1, half);
    }

    [Fact]
    public void The_default_hitnormal_comes_round_with_the_loop_in_step_with_delayed_tracks_and_past_every_device()
    {
        var mixer = Start(Filled((100, [1], [1]), (5000, [1], [1])), FillMix(loop: [0, 0.02]));
        var output = Read(mixer, 960 * 3);
        Assert.Equal([100, 1060, 2020], Enumerable.Range(0, 960 * 3).Where(i => output[2 * i] > 0.1f));

        // Main's limiter looks 72 frames ahead, so its tracks come that much later: the hit and the added hitnormal still meet. It turns the hit down only.
        var main = new LiveGroupState { Id = "main", Devices = [MainLimiter(-20)] };
        var prepared = new LivePrepared
        {
            Rate = Rate, SongSeconds = 10, Lanes = [Lane()], Main = main, MaxLatency = main.Latency, Hits = [Hit(1000, Impulse(10, 0.9f))],
            Fill = new() { Sounds = [new(Impulse(10, 0.4f))], Which = [0], Normal = [false], Synth = [false], Frames = [1000], Lanes = [[0]], Levels = [[1]] },
        };
        Assert.True(main.Latency > 0);
        output = Read(Start(prepared, Mix() with { Limit = false }), 1920);
        int at = Enumerable.Range(0, 1920).MaxBy(i => output[2 * i]);
        Assert.Equal(1000 + main.Latency, at);
        Assert.Equal(0.4f + 0.1f, output[2 * at], 2);
    }

    [Fact]
    public void The_skins_hitnormal_is_the_one_of_the_moments_set_and_no_quieter_than_osus_quietest_line()
    {
        // The snare alone at 50 %, at 2 %, at 150 %, and where the skin's file for the set is empty.
        var skin = Filled(true, [0, 1, 0, 2], (100, [1], [0.5f]), (200, [1], [0.02f]), (300, [1], [1.5f]), (400, [1], [1]));
        var output = Read(Start(skin, FillMix()), 960);
        Assert.Equal(0.4f * 0.5f * 0.5f, output[200], 5);
        Assert.Equal(0.2f * 0.5f * 0.08f, output[400], 5);
        Assert.Equal(0.4f * 0.5f * (float)AHS.Core.Audio.LineBoost.Line(1.5), output[600], 5);
        Assert.Equal(0, output[800]);
    }

    [Fact]
    public void A_lanes_slot_and_the_hitnormals_level_come_after_its_devices_before_and_after_Main()
    {
        // The lane's level reaches its group's limiter, the one of all the lanes comes after Main's.
        LivePrepared Prepared(float slot, float all) => new()
        {
            Rate = Rate, SongSeconds = 10, Lanes = [new() { Id = "kick", Devices = [], L = new float[LiveMixer.Chunk], R = new float[LiveMixer.Chunk], Level = slot }],
            Main = new() { Id = "main", Devices = [MainLimiter(-6)] }, MaxLatency = 72, Hits = [Hit(1000, Impulse(10, 0.4f))], Level = all,
        };
        float Peak(float slot, float all) => Read(Start(Prepared(slot, all), Mix() with { Limit = false }), 1920).Max(Math.Abs);
        Assert.Equal(0.4f, Peak(1, 1), 3);
        Assert.Equal(0.4f * 0.8f, Peak(1, 0.8f), 3);
        Assert.Equal(0.4f * 1.25f * 0.8f, Peak(1.25f, 0.8f), 3);
        Assert.Equal(0.501f * 0.8f, Peak(2, 0.8f), 2);          // held at -6 dB, then turned down
    }

    [Fact]
    public void Stacked_hits_are_limited_below_full_scale()
    {
        var loud = new[] { Enumerable.Repeat(0.9f, 400).ToArray(), Enumerable.Repeat(0.9f, 400).ToArray() };
        var mixer = Start(new LivePrepared { Rate = Rate, Lanes = [Lane()], Hits = [.. Enumerable.Range(0, 4).Select(_ => Hit(0, loud))], SongSeconds = 10 }, Mix());
        var output = Read(mixer, 400);
        Assert.True(output.Max(Math.Abs) <= 0.8913f, $"peak {output.Max(Math.Abs)}");
        Assert.True(output.Max(Math.Abs) > 0.88f);
    }

    [Fact]
    public void A_muted_lane_starts_no_hits_and_stop_silences_everything()
    {
        var song = new[] { Enumerable.Repeat(0.3f, Rate).ToArray(), Enumerable.Repeat(0.3f, Rate).ToArray() };
        var mixer = Start(new LivePrepared { Rate = Rate, Song = song, Lanes = [Lane()], Hits = [Hit(10, Impulse(10, 0.9f))], SongSeconds = 1 },
                          new LiveMix(1, 0, 1, [], new() { ["kick"] = 1 }, ["kick"], null, false));
        Assert.All(Read(mixer, 480), v => Assert.Equal(0f, v));        // song at 0, the lane muted
        mixer.SetMix(Mix());
        mixer.Stop();
        Assert.All(Read(mixer, 480), v => Assert.Equal(0f, v));
        Assert.False(mixer.IsPlaying);
    }
}

/// <summary>
/// What a lane's devices receive. Question from testing: Pro-Q 3's analyser on a kick lane looked as
/// wide as the whole song. A device that records its input shows it gets the lane's hits and nothing
/// of the song, stems or other lanes.
/// </summary>
public sealed class LaneInputTests
{
    private sealed class Recorder : NativeProcessor
    {
        public readonly List<float> Heard = [];
        public override void Process(float[] l, float[] r, int n) { for (int i = 0; i < n; i++) Heard.Add(l[i]); }
    }

    [Fact]
    public void A_lane_device_hears_only_its_lanes_hits()
    {
        const int rate = 48000;
        var song = new[] { Enumerable.Repeat(0.5f, rate).ToArray(), Enumerable.Repeat(0.5f, rate).ToArray() };
        var recorder = new Recorder();
        LiveLaneState Lane(string id, NativeProcessor? device) => new()
        {
            Id = id, Devices = device is null ? [] : [new LiveChainDevice { Id = "rec", Native = device, Bypass = false }],
            L = new float[LiveMixer.Chunk], R = new float[LiveMixer.Chunk], DelayLine = new float[2],
        };
        float[][] Hit(float v) { var d = new float[200]; Array.Fill(d, v); return [d, (float[])d.Clone()]; }
        var prepared = new LivePrepared
        {
            Rate = rate, Song = song, SongSeconds = 1,
            Lanes = [Lane("kick", recorder), Lane("snare", null)],
            Hits = [new(1000, 0, Hit(0.25f), 0, 200, 1, 1, 1, 1), new(1000, 1, Hit(0.125f), 0, 200, 1, 1, 1, 1)],
        };
        var mixer = new LiveMixer(rate);
        mixer.Load(prepared);
        mixer.SetMix(new LiveMix(1, 1, 1, [], new() { ["kick"] = 1, ["snare"] = 1 }, [], null, false));
        mixer.Play(0);
        mixer.Skip();
        var buffer = new float[4800 * 2];
        mixer.Read(buffer);
        // The device heard silence, then exactly the kick hit (0.25) for its 200 frames: no song (0.5), no snare (0.125).
        Assert.All(recorder.Heard.Take(1000), v => Assert.Equal(0f, v));
        Assert.All(recorder.Heard.Skip(1000).Take(199), v => Assert.Equal(0.25f, v, 5));
        Assert.All(recorder.Heard.Skip(1200), v => Assert.Equal(0f, v));
        // The output has all three: song + kick + snare.
        Assert.Equal(0.5f + 0.25f + 0.125f, buffer[2 * 1010], 3);
    }
}
