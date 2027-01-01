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
