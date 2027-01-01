using AHS.Plugins;
using AHS.PluginHost.Live;

namespace AHS.PluginHost.Tests;

/// <summary>The mixer while things change under it: lanes moved, seeks, previews, the end of the song, and what it allocates.</summary>
public sealed class MixerStateTests
{
    private const int Rate = 48000;

    private static LiveLaneState Lane(string id, float[][]? source = null, int delay = 0) => new()
    {
        Id = id, Devices = [], L = new float[LiveMixer.Chunk], R = new float[LiveMixer.Chunk], Delay = delay, Source = source,
        Carry = new LaneCarry { DelayLine = new float[Math.Max(1, delay) * 2] },
    };

    internal static float[][] Flat(int length, float value) => [Enumerable.Repeat(value, length).ToArray(), Enumerable.Repeat(value, length).ToArray()];

    internal static LiveHitState Hit(long frame, int lane, float[][] data, int fadeOut = 0, double step = 1) =>
        new(frame, lane, data, 0, data[0].Length, 1, 1, step, 1, FadeOut: fadeOut);

    private static float[] Read(LiveMixer mixer, int frames)
    {
        var buffer = new float[frames * 2];
        for (int at = 0; at < frames; at += LiveMixer.Chunk) mixer.Read(buffer.AsSpan(at * 2, Math.Min(LiveMixer.Chunk, frames - at) * 2));
        return buffer;
    }

    private static LiveMix Mix(Dictionary<string, double> lanes, List<string>? muted = null, double master = 1, bool limit = true) =>
        new(master, 1, 1, [], lanes, muted ?? [], null, false, Limit: limit);

    [Fact]
    public void Levels_and_mutes_stay_with_their_lane_when_lanes_change_places()
    {
        var long1 = Flat(Rate, 0.2f);
        var mixer = new LiveMixer(Rate);
        mixer.Load(new LivePrepared { Rate = Rate, Lanes = [Lane("kick"), Lane("snare")], Hits = [Hit(0, 0, long1)], SongSeconds = 10 });
        mixer.SetMix(Mix(new() { ["kick"] = 0.5, ["snare"] = 1 }, muted: ["snare"]));
        mixer.Play(0);
        Assert.Equal(0.1f, Read(mixer, 512)[^2], 3);
        // The lanes swap places while playing and no new mix comes: the kick is still at half, the snare still muted.
        mixer.Load(new LivePrepared { Rate = Rate, Lanes = [Lane("snare"), Lane("kick")], Hits = [Hit(0, 1, long1), Hit(700, 0, long1)], SongSeconds = 10 });
        Assert.Equal(0.1f, Read(mixer, 1024)[^2], 3);
    }

    [Fact]
    public void A_removed_lanes_ringing_sample_ends_with_it()
    {
        var mixer = new LiveMixer(Rate);
        mixer.Load(new LivePrepared { Rate = Rate, Lanes = [Lane("kick"), Lane("snare")], Hits = [Hit(0, 0, Flat(Rate, 0.2f))], SongSeconds = 10 });
        mixer.Play(0);
        Read(mixer, 512);
        mixer.Load(new LivePrepared { Rate = Rate, Lanes = [Lane("snare")], SongSeconds = 10 });
        mixer.Skip();
        Assert.All(Read(mixer, 512), v => Assert.Equal(0f, v));
    }

    [Fact]
    public void A_seek_leaves_nothing_of_the_old_place_in_the_delay()
    {
        var mixer = new LiveMixer(Rate);
        mixer.Load(new LivePrepared { Rate = Rate, Lanes = [Lane("kick", delay: 400)], Hits = [Hit(0, 0, Flat(1000, 0.2f))], SongSeconds = 10 });
        mixer.Play(0);
        Assert.Contains(Read(mixer, 1024), v => v > 0.1f);
        mixer.Play(5);
        Assert.All(Read(mixer, 1024)[(2 * mixer.Lookahead)..], v => Assert.Equal(0f, v));          // but for a short fade
    }

    [Fact]
    public void A_preview_sounds_before_anything_is_loaded()
    {
        var mixer = new LiveMixer(Rate);
        mixer.Preview(Flat(100, 0.25f), 0, 100, 1);
        Assert.True(mixer.Previewing);
        mixer.Skip();
        Assert.Equal(0.25f, Read(mixer, 256)[0], 3);
        Assert.False(mixer.Previewing);
    }

    [Fact]
    public void A_sample_plays_to_its_last_frame_and_fades_where_it_is_cut()
    {
        var mixer = new LiveMixer(Rate);
        mixer.Load(new LivePrepared { Rate = Rate, Lanes = [Lane("kick")], Hits = [Hit(0, 0, Flat(100, 0.5f)), Hit(256, 0, Flat(100, 0.5f), fadeOut: 10)], SongSeconds = 10 });
        mixer.Play(0);
        mixer.Skip();
        var output = Read(mixer, 512);
        Assert.Equal(0.5f, output[2 * 99], 3);                      // the last frame was dropped before
        Assert.Equal(0f, output[2 * 100]);
        Assert.Equal(0.5f, output[2 * (256 + 89)], 3);
        Assert.Equal(0.25f, output[2 * (256 + 94)], 3);             // half way down the ten-frame fade
        Assert.Equal(0f, output[2 * (256 + 99)], 3);
    }

    [Fact]
    public void Nothing_leaves_over_full_scale_with_the_global_box_up_unless_the_limiters_are_off()
    {
        var song = Flat(Rate, 0.9f);
        LiveMixer Start(bool limit)
        {
            var mixer = new LiveMixer(Rate);
            mixer.Load(new LivePrepared { Rate = Rate, Song = song, SongSeconds = 1 });
            mixer.SetMix(Mix([], master: 2, limit: limit));
            mixer.Play(0);
            return mixer;
        }
        Assert.True(Read(Start(limit: true), 1024).Max() <= 1.0001f);
        Assert.Equal(1.8f, Read(Start(limit: false), 1024).Max(), 3);
    }

    [Fact]
    public void A_frozen_tracks_audio_plays_on_its_lane_from_any_place()
    {
        var ramp = new float[Rate];
        for (int i = 0; i < ramp.Length; i++) ramp[i] = i / (float)Rate * 0.5f;
        var mixer = new LiveMixer(Rate);
        mixer.Load(new LivePrepared { Rate = Rate, Lanes = [Lane("midi:1", [ramp, ramp])], SongSeconds = 1 });
        mixer.SetMix(Mix(new() { ["midi:1"] = 0.5 }));
        mixer.Play(0.5);
        mixer.Skip();
        Assert.Equal(0.125f, Read(mixer, 256)[0], 3);               // half of the ramp at 0.5 s
        mixer.SetMix(Mix(new() { ["midi:1"] = 0.5 }, muted: ["midi:1"]));
        mixer.Skip();
        Assert.All(Read(mixer, 256), v => Assert.Equal(0f, v));
    }

    [Fact]
    public void A_play_pressed_as_the_song_ends_is_not_undone()
    {
        var mixer = new LiveMixer(Rate);
        mixer.Load(new LivePrepared { Rate = Rate, SongSeconds = 0.01 });
        mixer.Play(0);
        for (int i = 0; i < 2 * Rate / LiveMixer.Chunk + 10; i++) mixer.Read(new float[LiveMixer.Chunk * 2]);
        Assert.False(mixer.IsPlaying);
        mixer.Play(0);
        mixer.Read(new float[LiveMixer.Chunk * 2]);
        Assert.True(mixer.IsPlaying);
        Assert.Equal((LiveMixer.Chunk - mixer.Lookahead) / (double)Rate, mixer.Position(0), 6);
    }

    [Fact]
    public void More_sounds_than_voices_steal_the_oldest_rather_than_drop_the_new_one()
    {
        var mixer = new LiveMixer(Rate);
        var hits = Enumerable.Range(0, 512).Select(_ => Hit(0, 0, Flat(Rate, 0f))).Append(Hit(300, 0, Flat(Rate, 0.25f))).ToArray();
        mixer.Load(new LivePrepared { Rate = Rate, Lanes = [Lane("kick")], Hits = hits, SongSeconds = 10 });
        mixer.Play(0);
        Assert.Equal(0.25f, Read(mixer, 1024)[^2], 3);
        Assert.Equal(1, mixer.Stolen);
    }

    [Theory]
    [InlineData(0.05), InlineData(1.5), InlineData(10)]
    public void The_limiter_does_what_scanning_its_whole_window_did(double lookaheadMs)
    {
        var random = new Random(7);
        int n = 6000;
        var l = new float[n]; var r = new float[n];
        for (int i = 0; i < n; i++) { l[i] = (float)(random.NextDouble() * 2 - 1) * (i / 700 % 2 == 0 ? 2f : 0.3f); r[i] = (float)(random.NextDouble() - 0.5); }
        var (wantL, wantR) = Scanned(l, r, lookaheadMs);
        var limiter = NativeProcessor.Create("native:limiter", FormattableString.Invariant($"{{\"ceilingDb\":-3,\"releaseMs\":20,\"lookaheadMs\":{lookaheadMs}}}"), Rate)!;
        for (int at = 0; at < n; at += 256)
        {
            int count = Math.Min(256, n - at);
            float[] a = l[at..(at + count)], b = r[at..(at + count)];
            limiter.Process(a, b, count);
            for (int i = 0; i < count; i++)
            {
                Assert.InRange(a[i] - wantL[at + i], -3e-5, 3e-5);
                Assert.InRange(b[i] - wantR[at + i], -3e-5, 3e-5);
            }
        }
        Assert.True(limiter.TakeReductionDb() > 3);
        Assert.Equal(0, limiter.TakeReductionDb());
    }

    private static (float[] L, float[] R) Scanned(float[] l, float[] r, double lookaheadMs)
    {
        float ceiling = (float)Math.Pow(10, -3.0 / 20);
        double release = 1 - Math.Exp(-3 / (20.0 / 1000 * Rate)), gain = 1;
        int ahead = Math.Max(1, (int)(lookaheadMs / 1000 * Rate));
        List<float> needs = [], least = [];
        var outL = new float[l.Length]; var outR = new float[l.Length];
        for (int i = 0; i < l.Length; i++)
        {
            float peak = Math.Max(Math.Abs(l[i]), Math.Abs(r[i]));
            needs.Add(peak > ceiling ? ceiling / peak : 1);
            float lowest = 1;
            for (int k = Math.Max(0, i - ahead); k <= i; k++) lowest = Math.Min(lowest, needs[k]);
            least.Add(lowest);
            // Its average over as long, with silence before the sound.
            double ramp = 0;
            for (int k = i - ahead; k <= i; k++) ramp += k < 0 ? 1 : least[k];
            gain = Math.Min(ramp / (ahead + 1), gain + (1 - gain) * release);
            outL[i] = i >= ahead ? (float)(l[i - ahead] * gain) : 0;
            outR[i] = i >= ahead ? (float)(r[i - ahead] * gain) : 0;
        }
        return (outL, outR);
    }

    [Fact]
    public void A_silent_device_rests_while_stopped_and_anything_that_arrives_wakes_it()
    {
        const int n = 256;
        var rest = new DeviceRest { After = DeviceRest.AfterFor(0, 0, 48000) };
        float[] silent = new float[n], sound = new float[n], faint = Enumerable.Repeat(5e-6f, n).ToArray();
        sound[17] = 0.01f;
        void Run(int blocks, float[] output) { for (int i = 0; i < blocks; i++) { Assert.False(rest.Skip(busy: false)); rest.Ran(output, output); } }
        int wait = (int)Math.Ceiling(5.0 * 48000 / n);
        Run(wait - 1, silent);
        Run(1, sound);                              // a last echo: the wait starts again
        Run(wait, faint);
        Assert.True(rest.Skip(busy: false));
        Assert.True(rest.Skip(busy: false));
        Assert.False(rest.Skip(busy: true));        // a note, a sound, Play
        Run(wait, silent);
        Assert.True(rest.Skip(busy: false));
        rest.Wake();                                // a new arrangement
        Assert.False(rest.Skip(busy: false));
        // Its tail and latency are waited for, an endless one 10 s, a very long one at most 30.
        Assert.Equal(8 * 48000 + 100, DeviceRest.AfterFor(8 * 48000, 100, 48000));
        Assert.Equal(10 * 48000, DeviceRest.AfterFor(uint.MaxValue, 100, 48000));
        Assert.Equal(30 * 48000, DeviceRest.AfterFor(100 * 48000, 100, 48000));
    }
}

/// <summary>Runs with no other test beside it.</summary>
[CollectionDefinition("Alone", DisableParallelization = true)]
public sealed class Alone;

/// <summary>
/// What the audio thread allocates. Alone: a garbage collection in the background, set off by another test, takes the
/// rest of the thread's 8 KB block away, and the runtime counts that as allocated.
/// </summary>
[Collection("Alone")]
public sealed class MixerAllocationTests
{
    private const int Rate = 48000;

    [Fact]
    public void Playing_allocates_nothing_on_the_audio_thread()
    {
        var sample = MixerStateTests.Flat(2000, 0.1f);
        var limiter = new LiveChainDevice { Id = "l", Native = NativeProcessor.Create("native:limiter", "{\"lookaheadMs\":10}", Rate), Bypass = false };
        var lane = new LiveLaneState { Id = "kick", Devices = [limiter], L = new float[LiveMixer.Chunk], R = new float[LiveMixer.Chunk], DelayLine = new float[2] };
        var mixer = new LiveMixer(Rate);
        mixer.Load(new LivePrepared
        {
            Rate = Rate, Song = MixerStateTests.Flat(Rate * 4, 0.1f), Stems = [("drums", MixerStateTests.Flat(Rate * 4, 0.1f))], Lanes = [lane],
            Hits = [.. Enumerable.Range(0, 200).Select(i => MixerStateTests.Hit(i * 500, 0, sample, fadeOut: 90, step: i % 2 == 0 ? 1 : 1.3))], SongSeconds = 4,
            Clicks = [.. Enumerable.Range(0, 8).Select(i => ((long)i * 12000, i % 4 == 0))],
        });
        mixer.SetMix(new LiveMix(1, 1, 1, new() { ["drums"] = 1 }, new() { ["kick"] = 1 }, [], [0, 1], true));
        mixer.Play(0);
        var buffer = new float[LiveMixer.Chunk * 2];
        for (int i = 0; i < 200; i++) mixer.Read(buffer);           // compiled and warm
        GC.Collect();                                               // one still running in the background ends too
        int collections = GC.CollectionCount(0);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 400; i++) mixer.Read(buffer);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(collections, GC.CollectionCount(0));           // measured with none in between
        Assert.Equal(0, allocated);
    }
}
