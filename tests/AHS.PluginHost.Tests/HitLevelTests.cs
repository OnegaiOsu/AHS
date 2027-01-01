using AHS.PluginHost.Live;
using AHS.Plugins;

namespace AHS.PluginHost.Tests;

/// <summary>A hit's volume and pan after its track's devices: they are there with its first sample, also when the devices take their time.</summary>
public sealed class HitLevelTests
{
    private const int Rate = 48000, Chunk = LiveMixer.Chunk, Glide = Rate / 500;

    /// <summary>A lane with a limiter that looks so far ahead (0: no device), and turns nothing down unless told so.</summary>
    private static LiveLaneState Lane(double aheadMs, double ceilingDb = 0) => new()
    {
        Id = "kick", L = new float[Chunk], R = new float[Chunk], DelayLine = new float[2],
        Devices = aheadMs == 0 ? [] : [new() { Id = "lim", Bypass = false, Native = Limiter(aheadMs, ceilingDb) }],
    };

    private static NativeProcessor Limiter(double aheadMs, double ceilingDb) =>
        NativeProcessor.Create("native:limiter", FormattableString.Invariant($"{{\"ceilingDb\":{ceilingDb},\"releaseMs\":60,\"lookaheadMs\":{aheadMs}}}"), Rate)!;

    private static LiveHitState Hit(long frame, float[][] data, float volume, float left = 1, float right = 1) =>
        new(frame, 0, data, 0, data[0].Length, 1, 1, 1, 1, PostGain: volume, PanL: left, PanR: right);

    private static LivePrepared Song(LiveLaneState lane, params LiveHitState[] hits) =>
        new() { Rate = Rate, SongSeconds = 20, Lanes = [lane], MaxLatency = lane.Latency, Hits = hits };

    private static LiveMix Mix(double[]? loop = null, List<string>? muted = null) => new(1, 1, 1, [], new() { ["kick"] = 1 }, muted ?? [], loop, false, Limit: false);

    /// <summary>What is heard from the place it plays from on, a side at a time.</summary>
    private static (float[] L, float[] R) Play(LivePrepared song, int frames, double[]? loop = null, double from = 0, int block = 480)
    {
        var mixer = new LiveMixer(Rate);
        mixer.Load(song);
        mixer.SetMix(Mix(loop));
        mixer.Play(from);
        mixer.Read(new float[2 * (mixer.Lookahead + song.MaxLatency)]);
        return Read(mixer, frames, block);
    }

    private static (float[] L, float[] R) Read(LiveMixer mixer, int frames, int block = 480)
    {
        var buffer = new float[2 * frames];
        for (int at = 0; at < frames; at += block) mixer.Read(buffer.AsSpan(2 * at, 2 * Math.Min(block, frames - at)));
        return ([.. buffer.Where((_, i) => i % 2 == 0)], [.. buffer.Where((_, i) => i % 2 == 1)]);
    }

    [Theory]
    [InlineData(0, 480), InlineData(1.5, 480), InlineData(10, 480), InlineData(40, 480), InlineData(0, 64), InlineData(1.5, 100), InlineData(10, 64)]
    public void Each_hit_has_its_own_from_its_first_sample_to_its_last(double aheadMs, int block)
    {
        // 200 frames of sound every 300, so there are often two in a chunk: quiet, loud, left and right by turns.
        var flat = MixerStateTests.Flat(200, 0.5f);
        LiveHitState[] hits = [.. Enumerable.Range(0, 40).Select(i => Hit(i * 300, flat, i % 2 == 0 ? 0.1f : 1, i % 3 == 0 ? 0.25f : 1, i % 3 == 1 ? 0.25f : 1))];
        var (left, right) = Play(Song(Lane(aheadMs), hits), 40 * 300, block: block);
        foreach (var h in hits)
            for (int i = 0; i < 200; i++)
            {
                Assert.Equal(0.5f * h.PostGain * h.PanL, left[h.Frame + i], 4);
                Assert.Equal(0.5f * h.PostGain * h.PanR, right[h.Frame + i], 4);
            }
    }

    [Theory, InlineData(0), InlineData(10)]
    public void Hits_closer_than_the_glide_start_at_their_own_all_the_same(double aheadMs)
    {
        // Each rings on under the next: only the new one's first sample is at the level of a click, on the right.
        var click = new[] { new float[1], new[] { 0.5f } };
        LiveHitState[] hits = [.. Enumerable.Range(0, 200).Select(i => Hit(i * 37, click, 0.1f + i % 7 * 0.1f))];
        var (_, right) = Play(Song(Lane(aheadMs), hits), 200 * 37);
        Assert.All(hits, h => Assert.Equal(0.5f * h.PostGain, right[h.Frame], 4));
    }

    [Theory, InlineData(0), InlineData(1.5), InlineData(10)]
    public void What_rings_on_goes_to_the_next_ones_level_without_a_click(double aheadMs)
    {
        var (left, _) = Play(Song(Lane(aheadMs), Hit(0, MixerStateTests.Flat(4000, 0.5f), 1), Hit(1999, MixerStateTests.Flat(10, 0), 0.2f)), 4000);
        Assert.Equal(0.5f, left[1999 - Glide - 1], 4);
        Assert.Equal(0.1f, left[1999], 4);
        Assert.InRange(Enumerable.Range(1, 3999).Max(i => Math.Abs(left[i] - left[i - 1])), 0, 0.4f / Glide * 1.05f);
    }

    [Theory]
    [InlineData(0, 1000), InlineData(10, 1000), InlineData(0, 300), InlineData(10, 300), InlineData(10, 150)]
    public void Round_a_loop_too(double aheadMs, int length)
    {
        // The first hit is on the loop's start: its level begins to come before the loop's end.
        var click = MixerStateTests.Flat(1, 0.5f);
        LiveHitState[] hits = [Hit(48000 - 1, click, 0.7f), Hit(48000, click, 1), Hit(48000 + length / 2, click, 0.1f), Hit(48000 + length, click, 0.4f)];
        var (left, _) = Play(Song(Lane(aheadMs), hits), 20 * length, loop: [1, 1 + (length + 0.5) / Rate], from: 1);
        for (int i = 0; i < 20 * length; i++) Assert.Equal((i % length) switch { 0 => 0.5f, var at when at == length / 2 => 0.05f, _ => 0 }, left[i], 4);
    }

    /// <summary>The export makes each hit's file by itself through the track's devices, takes their latency off and gives it to osu! with its volume and pan.</summary>
    [Theory, InlineData(1.5), InlineData(10)]
    public void Playback_is_the_export_on_a_track_with_a_limiter_and_quiet_and_loud_hits(double aheadMs)
    {
        const double ceiling = -12;
        float[] Drum(double hz) => [.. Enumerable.Range(0, 6000).Select(i => (float)(0.9 * Math.Cos(2 * Math.PI * hz * i / Rate) * Math.Exp(-i / 1000.0)))];
        float[][] drum = [Drum(60), Drum(90)];
        LiveHitState[] hits = [.. Enumerable.Range(0, 16).Select(i => Hit(i * 12011 + 7, drum, i % 2 == 0 ? 0.08f : 1, i % 4 < 2 ? 0.3f : 1, i % 4 < 2 ? 1 : 0.3f))];
        int n = 16 * 12011 + 7;
        float[] wantL = new float[n], wantR = new float[n];
        foreach (var h in hits)
        {
            var limiter = Limiter(aheadMs, ceiling);
            float[] l = [.. drum[0], .. new float[limiter.Latency]], r = [.. drum[1], .. new float[limiter.Latency]];
            limiter.Process(l, r, l.Length);
            for (int i = 0; i < 6000; i++)
            {
                wantL[h.Frame + i] += l[limiter.Latency + i] * h.PostGain * h.PanL;
                wantR[h.Frame + i] += r[limiter.Latency + i] * h.PostGain * h.PanR;
            }
        }
        var (left, right) = Play(Song(Lane(aheadMs, ceiling), hits), n);
        for (int i = 0; i < n; i++)
        {
            Assert.InRange(left[i] - wantL[i], -5e-4, 5e-4);
            Assert.InRange(right[i] - wantR[i], -5e-4, 5e-4);
        }
    }

    /// <summary>The song has the same hits, each already at its level: slowed down, the lane's must be the same sound at the same place.</summary>
    [Theory]
    [InlineData(0.5, 0), InlineData(0.5, 10), InlineData(0.75, 0), InlineData(0.75, 10)]
    public void Slowed_down_each_hit_still_has_its_own(double speed, double aheadMs)
    {
        float[] drum = [.. Enumerable.Range(0, 1500).Select(i => (float)(0.6 * Math.Cos(i * 0.05) * Math.Exp(-i / 300.0)))];
        LiveHitState[] hits = [.. Enumerable.Range(0, 24).Select(i => Hit(4800 + i * 6011, [drum, drum], i % 2 == 0 ? 0.1f : 1, 0, i % 3 == 0 ? 0.3f : 1))];
        var song = new float[4 * Rate];
        foreach (var h in hits) for (int i = 0; i < drum.Length; i++) song[h.Frame + i] = drum[i] * h.PostGain * h.PanR;
        var lane = Lane(aheadMs);
        var mixer = new LiveMixer(Rate);
        mixer.Load(new() { Rate = Rate, Song = [song, new float[song.Length]], SongSeconds = 4, Lanes = [lane], MaxLatency = lane.Latency, Hits = hits });
        mixer.SetMix(Mix() with { Speed = speed });
        mixer.Play(0);
        var (left, right) = Read(mixer, (int)(3.5 * Rate / speed));
        Assert.InRange(left.Max(Math.Abs), 0.4f, 0.7f);
        for (int i = 0; i < left.Length; i++) Assert.InRange(right[i] - left[i], -1e-3f, 1e-3f);
    }

    [Fact]
    public void A_hit_that_is_not_played_changes_nothing()
    {
        // Muted, and unmuted again so late that the next hit is nearer than the glide.
        var mixer = new LiveMixer(Rate);
        mixer.Load(Song(Lane(0), Hit(0, MixerStateTests.Flat(3000, 0.5f), 1), Hit(1000, MixerStateTests.Flat(1, 0.5f), 0.2f), Hit(2 * 1024 + 20, MixerStateTests.Flat(1, 0), 0.4f)));
        mixer.SetMix(Mix());
        mixer.Play(0);
        var (before, _) = Read(mixer, 512, Chunk);
        mixer.SetMix(Mix(muted: ["kick"]));
        var (muted, _) = Read(mixer, 1536, Chunk);
        mixer.SetMix(Mix());
        var (after, _) = Read(mixer, 512, Chunk);
        float[] all = [.. before, .. muted, .. after];
        int late = mixer.Lookahead;
        for (int i = 0; i < 2048; i++) Assert.Equal(0.5f, all[i + late], 4);
        Assert.Equal(0.2f, all[2 * 1024 + 20 + late], 4);
    }

    [Fact]
    public void An_edit_keeps_the_levels_of_the_hits_still_in_the_devices()
    {
        // The hit at 400 comes out 480 later. At 512 an edit elsewhere makes this lane wait longer: its line is another one.
        LiveChainDevice[] devices = Lane(10).Devices;
        LaneCarry? carry = null;
        int had = 0;
        LivePrepared Arrangement(int delay) => new()
        {
            Rate = Rate, SongSeconds = 20, MaxLatency = 480 + delay,
            Lanes = [new() { Id = "kick", Devices = devices, L = new float[Chunk], R = new float[Chunk], Delay = delay, Carry = carry = LiveEngine.Carried(carry is { } c ? (c, had) : null, had = delay) }],
            Hits = [Hit(400, MixerStateTests.Flat(50, 0.5f), 0.2f, 0.5f)],
        };
        var mixer = new LiveMixer(Rate);
        mixer.Load(Arrangement(100));
        mixer.SetMix(Mix());
        mixer.Play(0);
        Read(mixer, 512);
        mixer.Load(Arrangement(300));
        var (left, _) = Read(mixer, 1024);
        int at = 400 + 480 + 300 + mixer.Lookahead - 512;
        Assert.Equal([0f, 0.05f, 0.05f, 0f], new[] { at - 1, at, at + 49, at + 50 }.Select(i => MathF.Round(left[i], 4)));
    }

    [Fact]
    public void Levels_wait_in_order_move_with_the_latency_and_never_run_out_of_room()
    {
        var carry = new LaneCarry();
        carry.Behind(100);
        carry.Put(1100, 0.5f, 1, 0);
        carry.Put(1300, 0.7f, 0, 1);
        carry.Put(1200, -1, 1, 1);                              // a note tried out: the level stays, the pan is the middle
        carry.Put(1300, 0.8f, 0, 1);
        carry.Behind(150);
        carry.Move(1149, 10);
        Assert.Equal(0.75f, carry.PostGain, 4);
        Assert.Equal(1240, carry.Move(1150, 10));
        Assert.Equal((0.5f, 1f, 0f), (carry.PostGain, carry.PanL, carry.PanR));
        carry.Move(1250, 10);
        Assert.Equal((0.5f, 1f, 1f), (carry.PostGain, carry.PanL, carry.PanR));
        Assert.Equal(long.MaxValue, carry.Move(1350, 10));
        Assert.Equal((0.8f, 0f, 1f), (carry.PostGain, carry.PanL, carry.PanR));
        // A hit on every second frame, more than there is room for in the latency: the last one's level is there in the end.
        LiveHitState[] hits = [.. Enumerable.Range(0, 3000).Select(i => Hit(2 * i, MixerStateTests.Flat(1, 0), i % 5 * 0.1f)), Hit(8000, MixerStateTests.Flat(1, 0.5f), 0.6f)];
        Assert.Equal(0.3f, Play(Song(Lane(40), hits), 8100).L[8000], 4);
    }
}
