using HSAssist.Core.Automation;
using HSAssist.PluginHost.Live;
using HSAssist.Plugins;

namespace HSAssist.PluginHost.Tests;

/// <summary>Automation as playback plays it: a device's parameter follows its curve all the time.</summary>
public sealed class LiveCurveTests
{
    private const int Rate = 48000;

    /// <summary>A built-in that writes down what it is told.</summary>
    private sealed class Listener : NativeProcessor
    {
        public readonly List<double> Told = [];
        public override void Set(uint id, double normalized) => Told.Add(normalized);
        public override void Process(float[] l, float[] r, int n) { }
    }

    private static LiveCurve Curve(double step, params (double Time, double Value, bool Hold)[] points) =>
        new("d", 0, [.. points.Select(p => p.Time)], [.. points.Select(p => p.Value)], [.. points.Select((p, i) => (p, i)).Where(x => x.p.Hold).Select(x => x.i)], step);

    private static LiveCurveState State(LiveCurve curve, NativeProcessor? native = null, int behind = 0, long[]? starts = null, long lead = 0) =>
        new("kick", curve, Rate, () => starts ?? [], lead) { Native = native, Behind = behind };

    private static LiveMixer Mixer(LiveCurveState curve, LiveChainDevice device, double seconds = 10, params LiveHitState[] hits)
    {
        var mixer = new LiveMixer(Rate);
        mixer.Load(new LivePrepared
        {
            Rate = Rate, SongSeconds = seconds, Curves = [curve], Hits = hits,
            Lanes = [new LiveLaneState { Id = "kick", Devices = [device], L = new float[LiveMixer.Chunk], R = new float[LiveMixer.Chunk], Carry = new LaneCarry { DelayLine = new float[2] } }],
        });
        return mixer;
    }

    private static float[] Read(LiveMixer mixer, int frames)
    {
        var buffer = new float[frames * 2];
        for (int at = 0; at < frames; at += LiveMixer.Chunk) mixer.Read(buffer.AsSpan(at * 2, Math.Min(LiveMixer.Chunk, frames - at) * 2));
        return buffer;
    }

    [Fact]
    public void A_curve_moves_a_device_while_one_sound_rings()
    {
        // A second-long sound; Utility's gain slides from -36 to 0 dB (0.75 of its range) during it. It used to stay where the hit found it.
        float[][] flat = [Enumerable.Repeat(0.5f, Rate).ToArray(), Enumerable.Repeat(0.5f, Rate).ToArray()];
        var utility = NativeProcessor.Create("native:utility", "{}", Rate)!;
        var mixer = Mixer(State(Curve(0, (0, 0, false), (1, 0.75, false)), utility), new LiveChainDevice { Id = "d", Native = utility, Bypass = false }, 10,
                          new LiveHitState(0, 0, flat, 0, Rate, 1, 1, 1, 1));
        mixer.Play(0);
        var output = Read(mixer, Rate);
        double Db(double at) => 20 * Math.Log10(output[2 * (int)(at * Rate)] / 0.5);
        foreach (double at in new[] { 0.25, 0.5, 0.75, 0.99 }) Assert.Equal(-36 + 36 * at, Db(at), 0.5);
    }

    [Fact]
    public void Only_changes_go_out_and_a_new_play_says_it_again()
    {
        var heard = new Listener();
        var mixer = Mixer(State(Curve(0.25, (0, 0, false), (1, 1, false)), heard), new LiveChainDevice { Id = "d", Native = heard, Bypass = false });
        mixer.Play(0);
        Read(mixer, 2 * Rate);
        Assert.Equal([0, 0.25, 0.5, 0.75, 1], heard.Told);
        mixer.Play(1.5);
        Read(mixer, 512);
        Assert.Equal([0, 0.25, 0.5, 0.75, 1, 1], heard.Told);
    }

    [Fact]
    public void A_held_knob_is_left_alone_until_it_is_let_go()
    {
        var heard = new Listener();
        var curve = State(Curve(0.25, (0, 0, false), (1, 1, false)), heard);
        var mixer = Mixer(curve, new LiveChainDevice { Id = "d", Native = heard, Bypass = false });
        mixer.Play(0);
        Read(mixer, Rate / 4);
        curve.Held = true;
        Read(mixer, Rate / 2);
        Assert.Equal([0, 0.25], heard.Told);
        curve.Held = false;
        Read(mixer, 512);
        Assert.Equal([0, 0.25, 0.75], heard.Told);
    }

    [Fact]
    public void A_device_behind_latency_gets_its_curve_that_much_later()
    {
        var heard = new Listener();
        var mixer = Mixer(State(Curve(0, (0, 0, true), (0.1, 1, false)), heard, behind: 4800), new LiveChainDevice { Id = "d", Native = heard, Bypass = false });
        mixer.Play(0);
        Read(mixer, 9600 - LiveMixer.Chunk);
        Assert.Equal([0], heard.Told);
        Read(mixer, LiveMixer.Chunk * 2);
        Assert.Equal([0, 1], heard.Told);
    }

    [Fact]
    public void A_loop_plays_the_curves_loop_part_only()
    {
        var heard = new Listener();
        var mixer = Mixer(State(Curve(0, (0, 0, true), (0.5, 0.5, true), (1, 1, false)), heard), new LiveChainDevice { Id = "d", Native = heard, Bypass = false });
        mixer.SetMix(new LiveMix(1, 1, 1, [], new() { ["kick"] = 1 }, [], [0.25, 1], false));
        mixer.Play(0.25);
        Read(mixer, 2 * Rate);
        Assert.Equal([0, 0.5, 0, 0.5, 0, 0.5], heard.Told);
    }

    // Values jump at 1000 and 5000 (a hit each), and at 9000 with the next hit only at 20000.
    private static readonly (double, double, bool)[] Steps = [(0, 0.1, true), (1000.0 / Rate, 0.2, true), (5000.0 / Rate, 0.3, true), (9000.0 / Rate, 0.4, false)];

    [Fact]
    public void A_value_that_jumps_for_a_hit_goes_out_early_but_never_into_the_hit_before()
    {
        var curve = State(Curve(0, Steps), starts: [900, 1000, 5000, 20000], lead: 300);
        Assert.Equal([0.1, 0.1, 0.2, 0.2], new long[] { 0, 900, 901, 1000 }.Select(f => curve.At(f)));
        Assert.Equal([0.2, 0.3, 0.3], new long[] { 4699, 4700, 5000 }.Select(f => curve.At(f)));
        // With time enough before the next hit the jump is where it was drawn.
        Assert.Equal([0.3, 0.4], new long[] { 8999, 9000 }.Select(f => curve.At(f)));
        // Past the loop's end nothing is heard, so nothing goes out ahead of it.
        Assert.Equal(0.2, curve.At(4800, end: 5000));
        // A built-in takes a new value at once: no lead.
        Assert.Equal(0.1, State(Curve(0, Steps), starts: [1000], lead: 0).At(999));
    }

    [Fact]
    public void Two_jumps_before_one_hit_keep_their_order()
    {
        var leads = LiveCurveState.Leads(new AutomationCurve([new(0, 0, true), new(4900.0 / Rate, 0.5, true), new(5000.0 / Rate, 1)], 0), Rate, () => [5000], 300);
        Assert.Equal([new(4700, 4900, 0.5), new(4900, 5000, 1)], leads);
    }

    [Fact]
    public void While_stopped_a_device_is_where_its_curve_is_at_the_playhead()
    {
        var heard = new Listener();
        var mixer = Mixer(State(Curve(0, (0, 0, false), (10, 1, false)), heard), new LiveChainDevice { Id = "d", Native = heard, Bypass = false });
        Read(mixer, 1024);
        mixer.RestAt(5);
        Read(mixer, 1024);
        mixer.RestAt(2.5);
        Read(mixer, 1024);
        Assert.Equal([0, 0.5, 0.25], heard.Told.Select(v => Math.Round(v, 4)));
        // Playing goes on from where it starts, and stays where it stops.
        mixer.Play(8);
        Read(mixer, 256);
        mixer.RestAt(1);                // too late: it plays
        mixer.Stop();
        Read(mixer, 1024);
        Assert.Equal(0.8, heard.Told[^1], 0.001);
    }

    [Fact]
    public void A_jump_where_the_playhead_stands_counts()
    {
        var heard = new Listener();
        // 0.1 s is not a whole number in binary: the playhead put on the point must be on it, not a frame before.
        var mixer = Mixer(State(Curve(0, (0, 0.1, true), (0.1, 0.7, true)), heard, starts: [4800], lead: 4000), new LiveChainDevice { Id = "d", Native = heard, Bypass = false });
        mixer.RestAt(0.1);
        Read(mixer, 256);
        mixer.RestAt(0.099);            // and nothing goes out early while nothing is about to sound
        Read(mixer, 256);
        Assert.Equal([0.7, 0.1], heard.Told);
    }

    [Fact]
    public void A_knob_turned_while_stopped_stays_until_the_playhead_moves()
    {
        var heard = new Listener();
        var curve = State(Curve(0, (0, 0.5, false)), heard);
        var mixer = Mixer(curve, new LiveChainDevice { Id = "d", Native = heard, Bypass = false });
        Read(mixer, 256);
        curve.Held = true;
        Read(mixer, 256);
        curve.Held = false;
        Read(mixer, 1024);
        Assert.Equal([0.5], heard.Told);
        Assert.True(double.IsNaN(curve.Now));       // nor is the window put back
        mixer.RestAt(3);
        Read(mixer, 256);
        Assert.Equal([0.5, 0.5], heard.Told);
        Assert.Equal(0.5, curve.Now);
    }

    [Fact]
    public void An_edit_elsewhere_leaves_a_turned_knob_and_an_edit_of_its_curve_does_not()
    {
        var heard = new Listener();
        var device = new LiveChainDevice { Id = "d", Native = heard, Bypass = false };
        var curve = State(Curve(0, (0, 0.5, false)), heard);
        var mixer = Mixer(curve, device);
        Read(mixer, 256);
        curve.Held = true;
        Read(mixer, 256);
        curve.Held = false;
        void Load(LiveCurve next)
        {
            var made = State(next, heard);
            made.GoOnFrom(curve);
            curve = made;
            mixer.Load(new LivePrepared { Rate = Rate, SongSeconds = 10, Curves = [made], Lanes = mixer.Prepared!.Lanes });
        }
        Load(Curve(0, (0, 0.5, false)));
        Load(Curve(0, (0, 0.5, false)));            // two before the audio thread came round
        Read(mixer, 256);
        Assert.Equal([0.5], heard.Told);
        Load(Curve(0, (0, 0.6, false)));
        Read(mixer, 256);
        Assert.Equal([0.5, 0.6], heard.Told);
        Assert.Equal(0.6, curve.Now);
    }
}
