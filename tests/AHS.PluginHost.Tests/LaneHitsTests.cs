using AHS.PluginHost.Live;
using AHS.Plugins;

namespace AHS.PluginHost.Tests;

public sealed class LaneHitsTests
{
    private const int Rate = 48000;
    private readonly Dictionary<string, float[][]> _files = new() { ["a.wav"] = [new float[10], new float[10]], ["b.wav"] = [new float[20], new float[20]] };

    private static LiveArrangement Arrangement(float kickGain = 1) => new(null, [],
        [new LiveLane("kick", []), new LiveLane("snare", [new LiveDevice("u", "native:utility", "", "{}", false)]), new LiveLane("hat", [])],
        [
            new LiveHit(2, 0, "a.wav", 0, 0, kickGain, kickGain, 1, 1), new LiveHit(1, 0, "a.wav", 0, 0, kickGain, kickGain, 1, 1),
            new LiveHit(1, 1, "b.wav", 3, 0, 1, 1, 1, 0.5f), new LiveHit(3, 1, "gone.wav", 0, 0, 1, 1, 1, 1),
            new LiveHit(0.5, 2, null, 0, 0, 1, 1, 1, 1, Note: 60, NoteSeconds: 0.5),
        ], [], 4, 10);

    private float[][]? Audio(string path) => _files.GetValueOrDefault(path);
    private LiveHitState[] Load(LiveArrangement a, LaneHits? before, out LaneHits hits, params string[] unchanged)
    {
        hits = new LaneHits(a, Rate, unchanged.ToHashSet(), before);
        return hits.All(Audio);
    }

    [Fact]
    public void An_edit_to_one_lane_keeps_the_hits_of_the_others()
    {
        var first = Load(Arrangement(), null, out var one);
        Assert.Equal([24000L, 48000, 48000, 96000, 144000], first.Select(h => h.Frame));
        Assert.Equal([2, 0, 1, 0, 1], first.Select(h => h.Lane));
        Assert.Equal(20, first[2].End);
        Assert.Equal(0.5f, first[2].Velocity);
        Assert.Null(first[4].Data);

        var second = Load(Arrangement(kickGain: 0.5f), one, out var two, "snare", "hat");
        Assert.Equal(2, two.Kept);
        Assert.Equal([0.5f, 0.5f], second.Where(h => h.Lane == 0).Select(h => h.Left));
        Assert.All([0, 2, 4], i => Assert.Same(first[i], second[i]));
        // As if everything had been made again.
        Assert.Equal(Load(Arrangement(kickGain: 0.5f), null, out _).Select(h => (h.Frame, h.Lane, h.Left, h.Data, h.Note)), second.Select(h => (h.Frame, h.Lane, h.Left, h.Data, h.Note)));
    }

    [Fact]
    public void A_kept_lane_follows_its_place_and_its_samples()
    {
        var a = Arrangement();
        Load(a, null, out var one);
        // Another place in the list: the same hits, on the new lane number.
        var moved = a with { Lanes = [a.Lanes[2], a.Lanes[0], a.Lanes[1]], Hits = [.. a.Hits.Select(h => h with { Lane = (h.Lane + 1) % 3 })] };
        var states = Load(moved, one, out var two, "kick", "snare", "hat");
        Assert.Equal(3, two.Kept);
        Assert.Equal([0, 1, 2, 1, 2], states.Select(h => h.Lane));
        // A file written again: that lane's hits are made again.
        _files["a.wav"] = [new float[30], new float[30]];
        states = Load(moved, two, out var three, "kick", "snare", "hat");
        Assert.Equal(2, three.Kept);
        Assert.Equal([30, 30], states.Where(h => h.Lane == 1).Select(h => h.End));
    }

    [Theory, InlineData(100, 150), InlineData(150, 100), InlineData(100, 100), InlineData(0, 64), InlineData(64, 0)]
    public void What_waits_in_a_lanes_delay_goes_on_when_the_delay_changes(int before, int after)
    {
        // A ramp through one lane, so each sample that comes out says which one it is; the edit comes at frame 512.
        var ramp = Enumerable.Range(1, 4096).Select(i => i * 1e-4f).ToArray();
        LaneCarry? carry = null;
        int had = 0;
        LivePrepared Arrangement(int delay)
        {
            carry = LiveEngine.Carried(carry is { } c ? (c, had) : null, had = delay);
            return new()
            {
                Rate = Rate, SongSeconds = 10,
                Lanes = [new LiveLaneState { Id = "kick", Devices = [], L = new float[LiveMixer.Chunk], R = new float[LiveMixer.Chunk], Carry = carry, Delay = delay }],
                Hits = [new LiveHitState(0, 0, [ramp, ramp], 0, ramp.Length, 1, 1, 1, 1)],
            };
        }
        var mixer = new LiveMixer(Rate);
        mixer.Load(Arrangement(before));
        mixer.SetMix(new LiveMix(1, 1, 1, [], new() { ["kick"] = 1 }, [], null, false));
        mixer.Play(0);
        int late = mixer.Lookahead;
        var output = new float[(2048 + late) * 2];
        mixer.Read(output.AsSpan(0, 512 * 2));
        mixer.Load(Arrangement(Math.Max(before, after) + 1));      // two edits before the audio thread sees either
        mixer.Load(Arrangement(after));
        mixer.Read(output.AsSpan(512 * 2));
        int Heard(int frame) => (int)Math.Round(output[2 * (frame + late)] / 1e-4f);
        Assert.Equal(512 - before, Heard(511));
        // A longer delay waits for the difference, a shorter one skips it; then it goes on in step.
        for (int i = 512; i < 512 + after - before; i++) Assert.Equal(0, Heard(i));
        for (int i = Math.Max(512, 512 + after - before); i < 2048; i++) Assert.Equal(i + 1 - after, Heard(i));
    }
}
