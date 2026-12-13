using HSAssist.Server.Playback;

namespace HSAssist.Tests.Playback;

/// <summary>The native engine's mixer, read like an output device would, with no device.</summary>
public sealed class NativeMixerTests
{
    private const int Rate = 48000;

    private static MixState Mix(double[]? loop = null, bool metronome = false) =>
        new("layered", loop, metronome, Master: 1, Song: 1, Pattern: 1, Stems: [], Lanes: new() { ["kick"] = 1 }, MutedLanes: [], Trial: null);

    private static float[][] Impulse(int length)
    {
        var data = new float[length];
        data[0] = 0.5f;
        return [data, (float[])data.Clone()];
    }

    private static float[] Read(Mixer mixer, int frames)
    {
        var buffer = new float[frames * 2];
        for (int at = 0; at < frames; at += 480) mixer.Read(buffer, at * 2, Math.Min(480, frames - at) * 2);
        return buffer;
    }

    [Fact]
    public void A_hit_sounds_on_its_own_frame_with_its_pan()
    {
        var sample = Impulse(100);
        var arrangement = new Arrangement
        {
            Rate = Rate, LaneNames = ["kick"],
            Hits = [new HitEvent(1000, 0, sample, 0, 100, 1f, 0.5f, 1)],
        };
        var mixer = new Mixer(Rate);
        mixer.Start(arrangement, 0, Mix());
        var output = Read(mixer, 4800);
        int first = Array.FindIndex(output, v => v != 0);
        Assert.Equal(2000, first);                         // frame 1000, left channel
        Assert.Equal(0.5f, output[2000], 3);
        Assert.Equal(0.25f, output[2001], 3);              // right at half
        Assert.Equal(4800 / (double)Rate, mixer.PositionSeconds(0), 6);
    }

    [Fact]
    public void The_loop_wraps_the_position_and_plays_its_hits_again()
    {
        var sample = Impulse(10);
        var arrangement = new Arrangement
        {
            Rate = Rate, LaneNames = ["kick"],
            Hits = [new HitEvent(100, 0, sample, 0, 10, 1f, 1f, 1), new HitEvent(5000, 0, sample, 0, 10, 1f, 1f, 1)],
        };
        var mixer = new Mixer(Rate);
        // Loop 0..0.02 s (960 frames): the hit at 100 plays every pass, the one at 5000 never.
        mixer.Start(arrangement, 0, Mix(loop: [0, 0.02]));
        var output = Read(mixer, 960 * 3);
        var onsets = Enumerable.Range(0, 960 * 3).Where(i => output[2 * i] > 0.1f).ToList();
        Assert.Equal([100, 1060, 2020], onsets);
        Assert.True(mixer.PositionSeconds(0) < 0.02);
    }

    [Fact]
    public void Stacked_hits_are_limited_below_full_scale()
    {
        var loud = new[] { Enumerable.Repeat(0.9f, 400).ToArray(), Enumerable.Repeat(0.9f, 400).ToArray() };
        var arrangement = new Arrangement
        {
            Rate = Rate, LaneNames = ["kick"],
            Hits = [.. Enumerable.Range(0, 4).Select(_ => new HitEvent(0, 0, loud, 0, 400, 1f, 1f, 1))],
        };
        var mixer = new Mixer(Rate);
        mixer.Start(arrangement, 0, Mix());
        var output = Read(mixer, 400);
        Assert.True(output.Max(Math.Abs) <= 0.8913f, $"peak {output.Max(Math.Abs)}");
        Assert.True(output.Max(Math.Abs) > 0.88f);
    }

    [Fact]
    public void Stop_silences_everything_on_the_next_block()
    {
        var long_ = new[] { Enumerable.Repeat(0.3f, Rate).ToArray(), Enumerable.Repeat(0.3f, Rate).ToArray() };
        var arrangement = new Arrangement { Rate = Rate, Song = long_ };
        var mixer = new Mixer(Rate);
        mixer.Start(arrangement, 0, Mix());
        Assert.Contains(Read(mixer, 480), v => v != 0);
        mixer.StopAll();
        Assert.All(Read(mixer, 480), v => Assert.Equal(0f, v));
        Assert.False(mixer.Playing);
    }
}
