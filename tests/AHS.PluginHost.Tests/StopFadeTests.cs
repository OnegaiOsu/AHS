using AHS.PluginHost.Live;
using AHS.Plugins;

namespace AHS.PluginHost.Tests;

/// <summary>Stop, and another place in the song: what plays fades out over about 2 ms, and the new place starts on time and as it is.</summary>
public sealed class StopFadeTests
{
    private const int Rate = 48000, Chunk = LiveMixer.Chunk, Short = Rate / 400;       // 2.5 ms

    private static LiveLaneState Lane(string id, float[][]? audio = null, int delay = 0) => new()
    {
        Id = id, Devices = [], L = new float[Chunk], R = new float[Chunk], DelayLine = new float[2 * Math.Max(1, delay)], Delay = delay, Source = audio,
    };

    internal static LiveMix Mix(double speed = 1) => new(1, 1, 1, new() { ["bass"] = 1 }, [], [], null, false, Speed: speed);

    /// <summary>A song, a stem, a frozen track and a hit, each at a steady 0.1 over the first five seconds, and nothing after.</summary>
    internal static LivePrepared Steady(params LiveHitState[] more)
    {
        float[][] half = [new float[10 * Rate], new float[10 * Rate]];
        foreach (var side in half) Array.Fill(side, 0.1f, 0, 5 * Rate);
        return new()
        {
            Rate = Rate, Song = half, Stems = [("bass", half)], Lanes = [Lane("kick"), Lane("midi:1", half)], SongSeconds = 10,
            Hits = [MixerStateTests.Hit(0, 0, MixerStateTests.Flat(5 * Rate, 0.1f)), .. more],
        };
    }

    private static LiveMixer Start(LivePrepared prepared, double speed = 1)
    {
        var mixer = new LiveMixer(Rate);
        mixer.Load(prepared);
        mixer.SetMix(Mix(speed));
        mixer.Play(0);
        return mixer;
    }

    /// <summary>The left side, read in blocks.</summary>
    private static float[] Read(LiveMixer mixer, int frames, int block = Chunk)
    {
        var all = new float[2 * frames];
        for (int at = 0; at < frames; at += block) mixer.Read(all.AsSpan(2 * at, 2 * Math.Min(block, frames - at)));
        return [.. Enumerable.Range(0, frames).Select(i => all[2 * i])];
    }

    private static float Step(float[] sound) => sound.Zip(sound.Skip(1), (a, b) => Math.Abs(b - a)).Max();

    [Theory]
    [InlineData(Chunk, true)]
    [InlineData(64, true)]
    [InlineData(480, true)]
    [InlineData(Chunk, false)]
    [InlineData(64, false)]
    [InlineData(480, false)]
    public void What_plays_fades_out(int block, bool stop)
    {
        var mixer = Start(Steady());
        float[] before = Read(mixer, 20 * block, block);
        Assert.Equal(0.4f, before[^1], 3);
        if (stop) mixer.Stop(); else mixer.Play(7);
        float[] after = Read(mixer, 10 * block, block);
        float[] whole = [before[^1], .. after];
        Assert.True(Step(whole) < 0.4f / 40, $"a step of {Step(whole)}");
        Assert.All(after.Skip(Short + mixer.Lookahead), v => Assert.Equal(0f, v));
    }

    [Fact]
    public void The_new_place_starts_on_time_and_whole()
    {
        var hit = MixerStateTests.Hit(7 * Rate, 0, MixerStateTests.Flat(2000, 0.5f));
        var (jumped, fresh) = (Start(Steady(hit)), new LiveMixer(Rate));
        Read(jumped, 5000);
        fresh.Load(Steady(hit));
        fresh.SetMix(Mix());
        jumped.Play(7);
        fresh.Play(7);
        float[] a = Read(jumped, 3000), b = Read(fresh, 3000);
        Assert.Equal(0f, b[fresh.Lookahead - 1]);
        Assert.Equal(0.5f, b[fresh.Lookahead], 5);
        for (int i = fresh.Lookahead; i < a.Length; i++) Assert.Equal(b[i], a[i], 6);
    }

    [Fact]
    public void A_second_jump_while_the_first_one_fades_makes_no_step()
    {
        var mixer = Start(Steady());
        float last = Read(mixer, 5000)[^1];
        mixer.Play(7);
        float[] first = Read(mixer, 32, 32);
        mixer.Play(8);
        float[] whole = [last, .. first, .. Read(mixer, 1000)];
        Assert.True(Step(whole) < 0.4f / 20, $"a step of {Step(whole)}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Slowed_down_it_fades_out_too(bool stop)
    {
        var song = Enumerable.Range(0, 10 * Rate).Select(i => i < 5 * Rate ? (float)(0.4 * Math.Sin(i * 0.02)) : 0).ToArray();
        var mixer = Start(new() { Rate = Rate, Song = [song, song], SongSeconds = 10 }, 0.5);
        Read(mixer, Rate);
        float most = Step(Read(mixer, 4096)), last = 0;
        for (int i = 0; i < 100 && Math.Abs(last) < 0.3f; i++) last = Read(mixer, 16, 16)[^1];       // not where it passes zero
        Assert.True(Math.Abs(last) >= 0.3f);
        if (stop) mixer.Stop(); else mixer.Play(7);
        float[] after = Read(mixer, Rate / 10), whole = [last, .. after];
        Assert.True(Step(whole) < 2 * most + 0.01f, $"a step of {Step(whole)}, {most} in the song");
        Assert.All(after.Skip(Short), v => Assert.Equal(0f, v, 4));
    }

    [Fact]
    public void What_was_not_heard_is_not_heard_when_its_level_changes_with_the_stop()
    {
        var mixer = Start(Steady());
        mixer.SetMix(new(1, 0, 1, [], [], ["kick", "midi:1"], null, false));
        Read(mixer, 480);
        mixer.Play(0.5);
        Read(mixer, 5000);
        mixer.SetMix(Mix());
        mixer.Stop();
        Assert.All(Read(mixer, 1000), v => Assert.Equal(0f, v));
    }

    /// <summary>The output was let go, a file was made on playback's own mixer (to its end, or stopped), and the output opens again.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Nothing_of_a_file_that_was_rendered_is_heard_after_it(bool play)
    {
        var mixer = Start(Steady());
        Read(mixer, 5000);
        mixer.Stop();
        Read(mixer, 5000);
        mixer.Rendering = true;
        mixer.Play(0);
        Read(mixer, 5000);
        mixer.Stop();
        mixer.Rendering = false;
        mixer.Reopened();
        if (play) mixer.Play(7);
        float[] after = Read(mixer, 1000);
        Assert.True(after.All(v => v == 0), $"up to {after.Max()} for {after.Count(v => v != 0)} frames");
    }

    /// <summary>The same with a song that waits for a slow plug-in's track, and with one that was stopped while slowed down as the output was let go.</summary>
    [Theory]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(0.5, true)]
    [InlineData(0.5, false)]
    public void Nothing_that_was_on_its_way_is_heard_when_the_output_opens_again(double speed, bool render)
    {
        var song = MixerStateTests.Flat(5 * Rate, 0.1f);
        var mixer = Start(new() { Rate = Rate, SongSeconds = 10, MaxLatency = 1000, Song = song, Lanes = [Lane("midi:1", song, 1000)], Hits = [] }, speed);
        Assert.InRange(Read(mixer, 40_000)[^1], 0.17f, 0.23f);
        mixer.Stop();
        if (render)
        {
            mixer.SetMix(Mix());
            mixer.Rendering = true;
            mixer.Play(0);
            Read(mixer, 5000);
            mixer.Stop();
            mixer.Rendering = false;
        }
        mixer.Reopened();
        Assert.All(Read(mixer, 5000), v => Assert.Equal(0f, v));
        // And it plays as ever.
        mixer.Play(0);
        Assert.InRange(Read(mixer, 40_000)[^1], 0.17f, 0.23f);
    }

    [Fact]
    public void A_stop_before_anything_played_is_silent()
    {
        var mixer = new LiveMixer(Rate);
        mixer.Load(Steady());
        mixer.SetMix(Mix());
        mixer.Stop();
        Assert.All(Read(mixer, 1000), v => Assert.Equal(0f, v));
    }

    /// <summary>The output was let go, a file was made on playback's own mixer (to its end, or stopped), and the output opens again.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Nothing_of_a_file_that_was_rendered_is_heard_after_it(bool play)
    {
        var mixer = Start(Steady());
        Read(mixer, 5000);
        mixer.Stop();
        Read(mixer, 5000);
        mixer.Rendering = true;
        mixer.Play(0);
        Read(mixer, 5000);
        mixer.Stop();
        mixer.Rendering = false;
        mixer.Reopened();
        if (play) mixer.Play(7);
        float[] after = Read(mixer, 1000);
        Assert.True(after.All(v => v == 0), $"up to {after.Max()} for {after.Count(v => v != 0)} frames");
    }

    /// <summary>Everything waits for a slow plug-in on another track: the sound of the old place is still on its way at the jump.</summary>
    [Theory]
    [InlineData(1000, 1)]
    [InlineData(5000, 1)]
    [InlineData(1000, 0.5)]
    public void With_a_plug_ins_latency_the_new_place_is_as_from_a_fresh_start_and_the_old_one_fades(int late, double speed)
    {
        LivePrepared Late() => new()
        {
            Rate = Rate, SongSeconds = 10, MaxLatency = late, Song = MixerStateTests.Flat(5 * Rate, 0.1f), Lanes = [Lane("kick", delay: late), Lane("midi:1", MixerStateTests.Flat(5 * Rate, 0.1f), late)],
            Hits = [MixerStateTests.Hit(0, 0, MixerStateTests.Flat(5 * Rate, 0.1f)), MixerStateTests.Hit(7 * Rate, 0, MixerStateTests.Flat(2000, 0.5f))],
        };
        var (jumped, fresh) = (Start(Late(), speed), new LiveMixer(Rate));
        float last = Read(jumped, 40_000)[^1];
        Assert.InRange(last, 0.25f, 0.35f);
        fresh.Load(Late());
        fresh.SetMix(Mix(speed));
        jumped.Play(6.9);
        fresh.Play(6.9);
        float[] a = Read(jumped, 40_000), b = Read(fresh, 40_000);
        Assert.Contains(b, v => v > 0.45f);
        Assert.True(Step([last, .. a[..(4 * Short)]]) < 0.3f / 40, $"a step of {Step([last, .. a[..(4 * Short)]])}");
        for (int i = 4 * Short; i < a.Length; i++) Assert.Equal(b[i], a[i], 5);
    }

    /// <summary>The device changed while the song plays round a loop, behind a slow plug-in: a moment later all is as if it had not.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1000)]
    public void A_song_goes_on_in_step_when_the_output_opens_again(int late)
    {
        float[] Run(bool again)
        {
            float[][] sound = [new float[10 * Rate], new float[10 * Rate]];
            for (int i = 0; i < sound[0].Length; i++) sound[0][i] = sound[1][i] = (float)(0.2 * Math.Sin(i * 0.01));
            var mixer = new LiveMixer(Rate);
            mixer.Load(new()
            {
                Rate = Rate, SongSeconds = 10, MaxLatency = late, Song = sound, Lanes = [Lane("kick", delay: late), Lane("midi:1", sound, late)],
                Hits = [.. Enumerable.Range(0, 90).Select(i => MixerStateTests.Hit(i * 5000, 0, MixerStateTests.Flat(700, 0.3f)))],
            });
            mixer.SetMix(Mix() with { Loop = [0.5, 1.3] });
            mixer.Play(0.1);
            var all = new List<float>();
            for (int i = 0; i < 12; i++)
            {
                all.AddRange(Read(mixer, 7700, 256)[(late + 800)..]);      // by then what it had begun is over
                if (again) mixer.Reopened();
            }
            return [.. all];
        }
        float[] whole = Run(false), cut = Run(true);
        Assert.Contains(whole, v => v > 0.4f);
        int wrong = Enumerable.Range(0, whole.Length).Count(i => Math.Abs(whole[i] - cut[i]) > 1e-4f);
        Assert.True(wrong == 0, $"{wrong} of {whole.Length} frames are others, the first {Enumerable.Range(0, whole.Length).FirstOrDefault(i => Math.Abs(whole[i] - cut[i]) > 1e-4f)}");
    }

    /// <summary>At other rates and block sizes, at full speed and slowed down: quick jumps, Stops and Plays one after the other.</summary>
    [Fact]
    public void Jumps_and_stops_in_any_order_make_no_step_at_any_rate()
    {
        var wrong = new List<string>();
        foreach (int rate in new[] { 44100, 48000, 96000, 192000 })
            foreach (double speed in new[] { 1, 0.5 })
                for (int seed = 0; seed < 12; seed++)
                {
                    var random = new Random(seed);
                    // Slow enough by itself that a step stands out, and silent for a moment every 0.1 s: the song starts there, so that only ends are looked at.
                    float[][] sound = [new float[10 * rate], new float[10 * rate]];
                    for (int i = 0; i < sound[0].Length; i++)
                    {
                        double rises = Math.Max(0, i / (double)rate % 0.1 - 0.03) / 0.07;
                        sound[0][i] = sound[1][i] = (float)(0.3 * Math.Pow(Math.Sin(Math.PI * rises), 2) * Math.Cos(2 * Math.PI * 30 * i / rate));
                    }
                    var mixer = new LiveMixer(rate);
                    mixer.Load(new() { Rate = rate, Song = sound, SongSeconds = 10, Lanes = [], Hits = [] });
                    mixer.SetMix(Mix(speed));
                    int block = new[] { 64, 128, 441, 480, 1024 }[random.Next(5)];
                    var all = new List<float>();
                    for (int i = 0; i < 30; i++)
                    {
                        if (random.Next(2) == 0) mixer.Stop(); else mixer.Play(random.Next(1, 40) / 10.0 + 0.001);
                        all.AddRange(Read(mixer, block * random.Next(1, 12), block));
                    }
                    float step = Step([.. all]);
                    int where = Enumerable.Range(1, all.Count - 1).MaxBy(i => Math.Abs(all[i] - all[i - 1]));
                    if (step > 0.3f / (rate / 1000f) * 1.5f) wrong.Add($"{rate} Hz, speed {speed}, seed {seed}, blocks of {block}: a step of {step:0.000} at {where}, from {all[where - 1]:0.000}");
                    if (all.Any(v => !float.IsFinite(v) || Math.Abs(v) > 0.7f)) wrong.Add($"{rate} Hz, speed {speed}, seed {seed}: too loud, {all.Max()}");
                }
        Assert.True(wrong.Count == 0, $"{wrong.Count} wrong: {string.Join("; ", wrong.Take(12))}");
    }

    [Fact]
    public void A_file_that_is_rendered_gets_nothing_of_what_played_before()
    {
        var mixer = Start(Steady());
        Read(mixer, 5000);
        mixer.Stop();
        mixer.Rendering = true;
        mixer.Play(7);
        Assert.All(Read(mixer, 1000), v => Assert.Equal(0f, v));
    }
}

/// <summary>The fades are made on the audio thread, which must not allocate (<see cref="Alone"/>).</summary>
[Collection("Alone")]
public sealed class StopFadeAllocationTests
{
    [Fact]
    public void Nothing_is_allocated_for_them()
    {
        var mixer = new LiveMixer(48000);
        mixer.Load(StopFadeTests.Steady());
        mixer.SetMix(StopFadeTests.Mix());
        var buffer = new float[2 * LiveMixer.Chunk];
        long Session()
        {
            long made = 0;
            void Run(Action what)
            {
                what();
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 100; i++) mixer.Read(buffer);
                made += GC.GetAllocatedBytesForCurrentThread() - before;
            }
            foreach (double speed in new[] { 1, 0.5 })
            {
                Run(() => mixer.SetMix(StopFadeTests.Mix(speed)));
                Run(() => mixer.Play(1));
                Run(() => mixer.Play(2));
                Run(mixer.Stop);
                Run(() => mixer.Play(1));
                Run(mixer.Stop);
            }
            return made;
        }
        Session();                                                  // compiled
        GC.Collect();
        Assert.Equal(0, Session());
    }
}
