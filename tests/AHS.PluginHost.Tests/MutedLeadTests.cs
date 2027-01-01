using AHS.PluginHost.Live;
using AHS.Plugins;

namespace AHS.PluginHost.Tests;

/// <summary>A value that jumps for a hit goes out early, but not under a held one. What is muted holds nothing up, and nothing goes out early for it.</summary>
[Collection("NativeSeams")]
public sealed class MutedLeadTests : IDisposable
{
    private const int Rate = 48000;
    private readonly Rig _rig = new();
    private readonly string _wav = Path.Combine(Path.GetTempPath(), $"ahs-muted-{Guid.NewGuid():N}.wav");

    public void Dispose()
    {
        _rig.Dispose();
        File.Delete(_wav);
    }

    private void Mix(string muted) => _rig.Get(Ops.LiveMix, new LiveMix(1, 1, 1, [], [], [.. muted.Split(' ', StringSplitOptions.RemoveEmptyEntries)], null, false));

    /// <summary>
    /// A curve on Main and one on the group "g" jump at 1.5 s, where "hit" has a sample; "late" has one at 1.6 s. "pad" has a
    /// sound from 0.5 to 1.45 s and "low" one from 0.6 to 1.35 s. All but "late" are in the group.
    /// </summary>
    /// <param name="switches">What is muted from a time on.</param>
    /// <returns>When each of the two values went out, seconds.</returns>
    private (double Main, double Group) Played(params (double At, string Muted)[] switches)
    {
        if (!File.Exists(_wav))
        {
            using (var w = new NAudio.Wave.WaveFileWriter(_wav, NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2))) w.WriteSamples([.. Enumerable.Repeat(0.1f, 2 * Rate)], 0, 2 * Rate);
            _rig.Get(Ops.LiveOpen, new LiveOutput("offline", SampleRate: Rate));
            LiveCurve Jumps(string device) => new(device, 0, [0, 1.5], [0.1, 0.9], [0, 1], 0);
            LiveHit Hit(int lane, double from, double to) => new(from, lane, _wav, 0, (int)Math.Round((to - from) * Rate), 1, 1, 1, 1);
            _rig.Get(Ops.LiveLoad, new LiveArrangement(null, [],
                [new("hit", [], Group: "g"), new("pad", [], Group: "g"), new("low", [], Group: "g"), new("late", [])],
                [Hit(1, 0.5, 1.45), Hit(2, 0.6, 1.35), Hit(0, 1.5, 1.55), Hit(3, 1.6, 1.65)], [0, 0.5], 4, 10,
                [new("g", [_rig.Device("e")], [Jumps("e")])], new LiveGroup("main", [_rig.Device("m")], [Jumps("m")])));
        }
        var mixer = _rig.Plugins.Live.MixerForProbe;
        Mix(switches is [(0, var first), ..] ? first : "");
        mixer.Play(0);
        var buffer = new float[LiveMixer.Chunk * 2];
        double Went(string device) => mixer.Prepared!.Curves.Single(c => c.Device == device).Now;
        double main = 0, group = 0;
        for (long at = 0; at < 1.7 * Rate; at += LiveMixer.Chunk)
        {
            foreach (var (time, muted) in switches) if (time * Rate > at - LiveMixer.Chunk && time * Rate <= at) Mix(muted);
            mixer.Read(buffer);
            if (main == 0 && Went("m") > 0.5) main = (double)at / Rate;
            if (group == 0 && Went("e") > 0.5) group = (double)at / Rate;
        }
        mixer.Stop();
        return (main, group);
    }

    private static void At(double wanted, double went) => Assert.InRange(went, wanted - 1.01 * LiveMixer.Chunk / Rate, wanted + 1.01 * LiveMixer.Chunk / Rate);

    [Fact]
    public void A_sound_nobody_hears_holds_up_no_jump()
    {
        void Both(double wanted, params (double, string)[] switches) { var (main, group) = Played(switches); At(wanted, main); At(wanted, group); }
        Both(1.45);
        Both(1.35, (0, "pad"));
        Both(1.45, (0, "low"));
        // Both muted, or another track soloed.
        Both(1.2, (0, "pad low"));
        Both(1.2, (0, "pad low late"));
    }

    [Fact]
    public void A_hit_nobody_hears_gets_no_value_early()
    {
        // The group's own curve has no later hit to be early for, Main's has the one at 1.6 s. The whole group muted leaves Main that one.
        var (main, group) = Played((0, "hit pad low"));
        At(1.3, main);
        At(1.5, group);
        (main, group) = Played((0, "hit"));
        At(1.45, main);
        At(1.5, group);
    }

    [Fact]
    public void A_switch_while_playing_counts_for_the_notes_from_there_on()
    {
        void Main(double wanted, params (double, string)[] switches) => At(wanted, Played(switches).Main);
        Main(1.35, (0.3, "pad"));                       // before the sound
        Main(1.2, (0.3, "pad low"), (1, ""));           // muted as they started: they are not heard afterwards either
        Main(1.45, (1, "pad low"));                     // they sound on when their tracks are muted under them
        Main(1.45, (0.9, "pad"), (1, ""), (1.1, "pad"));
        Main(1.35, (0.3, "pad"), (0.55, ""));
    }
}
