using AHS.Plugins;
using AHS.PluginHost.Live;

namespace AHS.PluginHost.Tests;

/// <summary>
/// Playback slowed down: the finished mix is made longer, so a hit has to stay where the song has it at every speed, and the playhead
/// has to say what is heard. The song's clicks are on the left here and the lane's hits on the right, each found in the output by itself.
/// </summary>
public sealed class SlowPlaybackTests
{
    internal const int Rate = 48000;
    private static readonly double[] Speeds = [0.9, 0.75, 0.6, 0.5];

    /// <summary>A short click: a burst that dies away.</summary>
    private static float[] Burst()
    {
        var data = new float[240];
        for (int i = 0; i < data.Length; i++) data[i] = (float)(0.5 * Math.Exp(-i / 40.0) * Math.Sin(i * 0.7));
        return data;
    }

    /// <summary>Clicks in the song (left) and hits on a lane (right) at the same frames.</summary>
    internal static LivePrepared Clicks(long[] at, double seconds = 8, LiveGroupState? main = null)
    {
        float[] burst = Burst();
        var song = new float[(int)(seconds * Rate)];
        foreach (long frame in at) for (int i = 0; i < burst.Length && frame + i < song.Length; i++) song[frame + i] += burst[i];
        return new()
        {
            Rate = Rate, Song = [song, new float[song.Length]], SongSeconds = seconds, Main = main, MaxLatency = main?.Latency ?? 0,
            Lanes = [new() { Id = "kick", Devices = [], L = new float[LiveMixer.Chunk], R = new float[LiveMixer.Chunk], DelayLine = new float[2] }],
            Hits = [.. at.Select(frame => new LiveHitState(frame, 0, [burst, burst], 0, burst.Length, 0, 1, 1, 1))],
        };
    }

    internal static LiveMix Mix(double speed, double[]? loop = null) => new(1, 1, 1, [], new() { ["kick"] = 1 }, [], loop, false, Speed: speed);

    internal static LiveMixer Start(LivePrepared prepared, LiveMix mix, double from = 0)
    {
        var mixer = new LiveMixer(Rate);
        mixer.Load(prepared);
        mixer.SetMix(mix);
        mixer.Play(from);
        return mixer;
    }

    /// <summary>The output in buffers of 480, and where the playhead was after each of them.</summary>
    private static (float[] Left, float[] Right, List<double> Places) Read(LiveMixer mixer, double seconds, Action<int>? before = null)
    {
        int buffers = (int)(seconds * Rate / 480);
        float[] left = new float[buffers * 480], right = new float[buffers * 480], buffer = new float[960];
        var places = new List<double>();
        for (int b = 0; b < buffers; b++)
        {
            before?.Invoke(b);
            mixer.Read(buffer);
            for (int i = 0; i < 480; i++) { left[b * 480 + i] = buffer[2 * i]; right[b * 480 + i] = buffer[2 * i + 1]; }
            places.Add(mixer.Position(0));
        }
        return (left, right, places);
    }

    /// <summary>The middle of each sound, frames: runs of sound with 20 ms of silence between them.</summary>
    private static List<double> Middles(float[] side)
    {
        var found = new List<double>();
        double energy = 0, sum = 0;
        int quiet = 0;
        for (int i = 0; i < side.Length; i++)
        {
            double e = side[i] * (double)side[i];
            if (e < 1e-6) { if (++quiet == Rate / 50 && energy > 1e-3) found.Add(sum / energy); if (quiet >= Rate / 50) energy = sum = 0; continue; }
            quiet = 0;
            energy += e; sum += e * i;
        }
        return found;
    }

    private static double Middle(float[] sound) { double e = 0, s = 0; for (int i = 0; i < sound.Length; i++) { double p = sound[i] * (double)sound[i]; e += p; s += p * i; } return s / e; }

    [Fact]
    public void A_hit_is_heard_with_the_song_and_where_the_playhead_is_at_every_speed()
    {
        long[] at = [.. Enumerable.Range(1, 11).Select(i => (long)(i * 0.31 * Rate) + i * 13)];
        double own = Middle(Burst());
        foreach (double speed in Speeds)
        foreach (bool delayed in (bool[])[false, true])
        {
            // Delayed: Main's limiter looks ahead, so the song waits for the lanes.
            var main = delayed ? new LiveGroupState { Id = "main", Devices = [new() { Id = "l", Native = NativeProcessor.Create("native:limiter", "{\"ceilingDb\":-0.1}", Rate), Bypass = false }] } : null;
            var mixer = Start(Clicks(at, main: main), Mix(speed));
            var (song, hits, places) = Read(mixer, 8);
            var clicks = Middles(song);
            var tracks = Middles(hits);
            Assert.Equal(at.Length, clicks.Count);
            Assert.Equal(at.Length, tracks.Count);
            for (int i = 0; i < at.Length; i++)
            {
                // Together to a twentieth of a millisecond.
                Assert.InRange(tracks[i] - clicks[i], -0.05 * Rate / 1000, 0.05 * Rate / 1000);
                // As far apart as in the song, by its speed, to a millisecond of what is heard.
                Assert.InRange(clicks[i] - clicks[0] - (at[i] - at[0]) / speed, -Rate / 1000.0, Rate / 1000.0);
                // And the playhead was there: the place after the buffer, taken back to the click.
                int buffer = (int)(clicks[i] / 480);
                double place = places[buffer] - ((buffer + 1) * 480 - clicks[i]) / Rate * speed;
                Assert.InRange(place - (at[i] + own) / Rate, -0.001, 0.001);
            }
        }
    }

    [Fact]
    public void The_song_keeps_its_pitch_and_its_level()
    {
        var song = Enumerable.Range(0, 6 * Rate).Select(i => (float)(0.4 * Math.Sin(2 * Math.PI * 330 * i / Rate))).ToArray();
        foreach (double speed in Speeds)
        {
            var (left, right, _) = Read(Start(new() { Rate = Rate, Song = [song, song], SongSeconds = 6 }, Mix(speed)), 5);
            int crossings = 0, first = 0, last = 0;
            for (int i = Rate; i < 4 * Rate; i++) if (left[i - 1] < 0 && left[i] >= 0) { if (crossings++ == 0) first = i; last = i; }
            Assert.InRange((crossings - 1) * (double)Rate / (last - first), 329.9, 330.1);
            Assert.InRange(left[Rate..(4 * Rate)].Max(), 0.385f, 0.415f);
            Assert.Equal(left, right);
        }
    }

    [Fact]
    public void It_starts_after_a_few_silent_buffers_and_the_playhead_waits_for_it()
    {
        var mixer = Start(Clicks([Rate * 2]), Mix(0.5), from: 1.99);
        var (song, _, places) = Read(mixer, 0.5);
        int silent = places.TakeWhile(p => Math.Abs(p - 1.99) < 1e-4).Count();
        Assert.InRange(silent, 1, 6);                                      // at most 60 ms
        Assert.InRange((Middles(song).Single() - mixer.Lookahead) / Rate - silent * 0.01, 0.018, 0.024);
        Assert.InRange(places[^1], 1.99 + 0.5 * (0.5 - 0.06), 1.99 + 0.25);
    }

    [Fact]
    public void The_loop_goes_round_at_its_length_and_the_playhead_with_it()
    {
        // One second of the song with a click 0.2 s into it.
        var mixer = Start(Clicks([(long)(1.2 * Rate)]), Mix(0.5, loop: [1, 2]), from: 1);
        var (song, hits, places) = Read(mixer, 7);
        var clicks = Middles(song);
        Assert.Equal(4, clicks.Count);
        Assert.Equal(4, Middles(hits).Count);
        Assert.All(clicks.Zip(clicks.Skip(1)), pair => Assert.InRange((pair.Second - pair.First) / Rate, 1.999, 2.001));
        Assert.All(places, p => Assert.InRange(p, 1, 2));
        Assert.Equal(3, places.Zip(places.Skip(1)).Count(p => p.Second < p.First));
        for (int i = 0; i < 4; i++) Assert.InRange(places[(int)(clicks[i] / 480)], 1.199, 1.21);
    }

    [Fact]
    public void Another_speed_while_playing_goes_on_from_the_same_place()
    {
        var mixer = Start(Clicks([.. Enumerable.Range(1, 40).Select(i => (long)(i * 0.15 * Rate))]), Mix(1));
        double[] speeds = [1, 0.5, 0.75, 1];
        var (_, _, places) = Read(mixer, 4, b => { if (b % 100 == 0) mixer.SetMix(Mix(speeds[b / 100])); });
        for (int b = 1; b < places.Count; b++)
        {
            double step = places[b] - places[b - 1];
            // Never back and never ahead of the speed; it stands still for a moment after a change to a slower one.
            Assert.InRange(step, -1e-4, 0.01 * speeds[b / 100] + 1e-4);
            if (b % 100 is > 8) Assert.InRange(step, 0.01 * speeds[b / 100] - 1e-4, 0.01 * speeds[b / 100] + 1e-4);
        }
        Assert.True(mixer.IsPlaying);
    }

    [Fact]
    public void Stopping_is_heard_at_once_and_stays_where_it_was_heard()
    {
        var song = Enumerable.Range(0, 4 * Rate).Select(i => (float)(0.4 * Math.Sin(i * 0.05))).ToArray();
        var mixer = Start(new() { Rate = Rate, Song = [song, song], SongSeconds = 4 }, Mix(0.5));
        var (left, _, places) = Read(mixer, 1);
        Assert.True(left[^480..].Max() > 0.3f);
        mixer.Stop();
        (left, _, var after) = Read(mixer, 0.1);
        Assert.All(left[mixer.Lookahead..], v => Assert.Equal(0f, v));          // but for a short fade
        Assert.All(after, p => Assert.Equal(places[^1], p, 4));
        mixer.Play(after[^1]);
        (_, _, after) = Read(mixer, 0.5);
        Assert.InRange(after[^1], places[^1] + 0.21, places[^1] + 0.25);
    }

    [Fact]
    public void A_recorded_tap_is_heard_at_once_and_as_it_is()
    {
        float[] burst = Burst();
        var mixer = Start(Clicks([]), Mix(0.5) with { Master = 0.5 });
        Read(mixer, 0.3);
        mixer.Preview([burst, burst], 0, burst.Length, 0.8f, over: true);
        mixer.Skip();
        var (left, _, _) = Read(mixer, 0.02);
        for (int i = 0; i < burst.Length; i++) Assert.Equal(burst[i] * 0.4f, left[i], 5);
        Assert.All(left[burst.Length..], v => Assert.Equal(0f, v, 5));
        Assert.True(mixer.IsPlaying);
        // One that is only listened to stops the song and is not slowed down either.
        mixer.Preview([burst, burst], 0, burst.Length, 0.8f);
        mixer.Skip();
        (left, _, _) = Read(mixer, 0.02);
        for (int i = 0; i < burst.Length; i++) Assert.Equal(burst[i] * 0.4f, left[i], 5);
    }

    [Fact]
    public void The_global_volume_is_heard_at_once_and_nothing_goes_over_full_scale()
    {
        var random = new Random(3);
        var song = Enumerable.Range(0, 5 * Rate).Select(_ => (float)(random.NextDouble() * 1.8 - 0.9)).ToArray();
        var mixer = Start(new() { Rate = Rate, Song = [song, song], SongSeconds = 5 }, Mix(0.6) with { Master = 2 });
        Assert.InRange(Read(mixer, 1).Left.Max(Math.Abs), 0.8f, 1f);
        mixer.SetMix(Mix(0.6) with { Master = 0 });
        mixer.Skip();
        Assert.All(Read(mixer, 0.1).Left, v => Assert.Equal(0f, v));
    }

    [Fact]
    public void A_render_is_never_slowed_down()
    {
        var prepared = Clicks([4800]);
        var mixer = new LiveMixer(Rate) { Offline = true };
        mixer.Load(prepared);
        mixer.SetMix(Mix(0.5) with { Limit = false });
        mixer.Play(0);
        Assert.InRange(Middles(Read(mixer, 0.5).Right).Single() - 4800 - Middle(Burst()), -0.1, 0.1);
    }

    /// <summary>Counts how often it is asked for sound.</summary>
    private sealed class Counting : NativeProcessor
    {
        public int Frames;
        public override void Process(float[] l, float[] r, int n) => Frames += n;
    }

    [Fact]
    public void The_mix_is_made_evenly_and_not_in_bursts()
    {
        foreach (double speed in Speeds)
            foreach (int frames in (int[])[64, 128, 256, 480, 1024])
            {
                var count = new Counting();
                var mixer = Start(Clicks([4800], main: new() { Id = "main", Devices = [new() { Id = "count", Native = count, Bypass = false }] }), Mix(speed));
                var buffer = new float[2 * frames];
                for (int i = 0; i < Rate / 4 / frames; i++) mixer.Read(buffer);          // the start, where there has to be more
                int most = 0, from = count.Frames, callbacks = 2 * Rate / frames, part = Math.Min(frames, LiveMixer.Chunk);
                for (int i = 0; i < callbacks; i++) { int before = count.Frames; mixer.Read(buffer); most = Math.Max(most, count.Frames - before); }
                Assert.Equal((int)Math.Ceiling(frames * speed / part) * part, most);
                Assert.InRange((count.Frames - from) / (double)callbacks / frames, speed - 0.02, speed + 0.02);
            }
    }
}

/// <summary>What slowed down playback allocates on the audio thread (<see cref="Alone"/>, as <see cref="MixerAllocationTests"/>).</summary>
[Collection("Alone")]
public sealed class SlowPlaybackAllocationTests
{
    [Fact]
    public void Nothing_is_allocated_in_the_callback()
    {
        var mixer = SlowPlaybackTests.Start(SlowPlaybackTests.Clicks([.. Enumerable.Range(1, 20).Select(i => (long)(i * 0.1 * SlowPlaybackTests.Rate))]), SlowPlaybackTests.Mix(0.5));
        var buffer = new float[960];
        for (int i = 0; i < 40; i++) mixer.Read(buffer);
        GC.Collect();                                               // one still running in the background ends too
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 200; i++) mixer.Read(buffer);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
