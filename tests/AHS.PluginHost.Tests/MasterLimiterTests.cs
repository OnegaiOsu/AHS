using AHS.Plugins;
using AHS.PluginHost.Live;

namespace AHS.PluginHost.Tests;

internal static class Lookahead
{
    /// <summary>Reads over what comes before the first sound: the master limiter's look-ahead. What is read then starts where the transport did.</summary>
    public static void Skip(this LiveMixer mixer) => mixer.Read(new float[2 * mixer.Lookahead]);
}

/// <summary>What holds playback under full scale at the very end: how it turns down and recovers, and what its look-ahead does to the playhead.</summary>
public sealed class MasterLimiterTests
{
    private const int Rate = 48000, Ahead = 72;           // 1.5 ms

    private static LiveMix Mix(double master = 1, double speed = 1, bool limit = true, double[]? loop = null) => new(master, 1, 1, [], [], [], loop, false, Limit: limit, Speed: speed);

    private static LiveMixer Start(float[] song, LiveMix mix, double from = 0)
    {
        var mixer = new LiveMixer(Rate);
        mixer.Load(new LivePrepared { Rate = Rate, Song = [song, song], SongSeconds = song.Length / (double)Rate });
        mixer.SetMix(mix);
        mixer.Play(from);
        return mixer;
    }

    private static float[] Read(LiveMixer mixer, int frames, int block = 480)
    {
        var all = new float[2 * frames];
        for (int at = 0; at < frames; at += block) mixer.Read(all.AsSpan(2 * at, 2 * Math.Min(block, frames - at)));
        return [.. Enumerable.Range(0, frames).Select(i => all[2 * i])];
    }

    /// <summary>An even sound with a louder stretch of 10 ms in it.</summary>
    private static float[] Loud(float even, float loud)
    {
        var song = Enumerable.Repeat(even, 2 * Rate).ToArray();
        Array.Fill(song, loud, 20000, 480);
        return song;
    }

    [Theory]
    [InlineData(1, 1.8f, 0.891f), InlineData(2, 0.8f, 1)]          // the song itself, and the global volume up
    public void It_turns_down_before_a_peak_step_by_step_and_recovers_smoothly(double master, float loud, float most)
    {
        float even = 0.2f;
        var output = Read(Start(Loud(even, loud), Mix(master)), Rate + 24000);
        Assert.True(output.Max() <= most + 1e-4f, $"{output.Max()}");
        // The gain, where the even sound is.
        double Gain(int song) => output[song + Ahead] / (even * master);
        double held = 1 - most / (loud * master);
        Assert.Equal(1, Gain(20000 - Ahead - 2), 5);
        for (int i = 20000 - 100; i < 19999; i++) Assert.InRange(Gain(i) - Gain(i + 1), -1e-5, held / Ahead + 1e-4);
        Assert.InRange(Gain(19999), 1 - held, 1 - held + 2.5 * held / Ahead);
        // The same share each moment, however far down it was: all but a twentieth in 80 ms.
        double left = 1 - Gain(20480 + 100);
        Assert.InRange((1 - Gain(20480 + 100 + 1280)) / left, 0.33, 0.40);
        Assert.Equal(even * (float)master, output[^1], 5);
    }

    [Fact]
    public void Slowed_down_it_does_the_same()
    {
        var song = Enumerable.Range(0, 3 * Rate).Select(i => (float)((i / 24000 % 2 == 0 ? 0.2 : 0.8) * Math.Sin(i * Math.PI / 60))).ToArray();
        // The same at half the volume has nothing to hold: the gain is what is between them.
        float[] output = Read(Start(song, Mix(2, speed: 0.5)), 4 * Rate), free = Read(Start(song, Mix(1, speed: 0.5)), 4 * Rate);
        Assert.InRange(output.Max(Math.Abs), 0.95f, 1.0001f);
        double before = 1, lowest = 1;
        int at = 0;
        for (int i = 0; i < output.Length; i++)
        {
            if (Math.Abs(free[i]) < 0.05) continue;
            double gain = output[i] / (2.0 * free[i]);
            Assert.InRange(gain, before - (i - at) * 0.6 / Ahead - 1e-4, before + (i - at) * 0.001 + 1e-4);
            (before, at, lowest) = (gain, i, Math.Min(lowest, gain));
        }
        Assert.InRange(lowest, 0.5, 0.7);
    }

    [Fact]
    public void The_playhead_is_at_what_is_heard()
    {
        // Each sample says where it is from.
        var song = Enumerable.Range(0, 2 * Rate).Select(i => i / (4f * Rate)).ToArray();
        foreach (bool limit in (bool[])[true, false])
        {
            var mixer = Start(song, Mix(limit: limit), from: 0.5);
            for (int b = 0; b < 40; b++)
            {
                var piece = Read(mixer, 333, 333);
                if (b > 0) Assert.InRange(piece[^1] * 4 + 1.0 / Rate - mixer.Position(0), -1e-6, 1e-6);
                else Assert.InRange(mixer.Position(0), 0.5, 0.5 + 333.0 / Rate);
            }
        }
    }

    [Fact]
    public void In_a_loop_the_playhead_stays_inside_and_goes_round_once_a_round()
    {
        var mixer = Start(new float[2 * Rate], Mix(loop: [0.5, 0.6]), from: 0.5);
        double before = 0.5;
        int rounds = 0;
        for (int b = 0; b < 100; b++)
        {
            mixer.Read(new float[2 * 480]);
            double now = mixer.Position(0);
            Assert.InRange(now, 0.5, 0.6);
            if (now < before) rounds++;
            before = now;
        }
        Assert.InRange(rounds, 9, 10);
    }

    [Fact]
    public void Turning_it_on_or_off_while_it_plays_neither_clicks_nor_moves_the_playhead()
    {
        var song = Enumerable.Range(0, 2 * Rate).Select(i => (float)(1.5 * Math.Sin(i * 0.01))).ToArray();
        var mixer = Start(song, Mix());
        var all = new List<float>();
        double place = 0;
        for (int b = 0; b < 190; b++)
        {
            if (b % 40 == 5) mixer.SetMix(Mix(limit: b % 80 != 5));
            all.AddRange(Read(mixer, 480));
            double now = mixer.Position(0);
            if (b > 0) Assert.Equal(0.01, now - place, 6);
            place = now;
        }
        Assert.True(Enumerable.Range(1, all.Count - 1).Max(i => Math.Abs(all[i] - all[i - 1])) < 0.03);         // the sound's own steps are 0.015
        Assert.True(all.Max() > 1.4f);                      // it was off
    }

    [Fact]
    public void What_it_does_not_have_to_hold_comes_out_as_it_is()
    {
        var random = new Random(4);
        var song = Enumerable.Range(0, Rate).Select(_ => (float)(random.NextDouble() * 1.7 - 0.85)).ToArray();
        var output = Read(Start(song, Mix()), 24000);
        Assert.Equal(song[..(24000 - Ahead)], output[Ahead..]);
    }

    [Fact]
    public void A_render_without_it_is_not_late()
    {
        var song = Loud(0.5f, 1.8f);
        var mixer = new LiveMixer(Rate) { Offline = true };
        mixer.Load(new LivePrepared { Rate = Rate, Song = [song, song], SongSeconds = 2 });
        mixer.SetMix(Mix(limit: false));
        mixer.Play(0);
        Assert.Equal(song[..24000], Read(mixer, 24000));
        Assert.Equal(0.5, mixer.Position(0), 6);
    }
}
