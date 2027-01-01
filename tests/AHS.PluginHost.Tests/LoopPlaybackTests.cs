using AHS.PluginHost.Live;
using AHS.Plugins;
using NAudio.Vst3;

namespace AHS.PluginHost.Tests;

/// <summary>Behind plug-ins that take their time everything is as without them, only later: from the place it is played from, and round loops of any length.</summary>
public sealed class LatencyPlaybackTests
{
    private const int Rate = 48000, Chunk = LiveMixer.Chunk;

    /// <summary>A song that says where it is, clicks, hits, and hitnormals added where there is none; every path as late as the slowest one.</summary>
    private static LivePrepared Song(int latency)
    {
        float[] ramp = [.. Enumerable.Range(0, 4 * Rate).Select(i => 0.1f + 0.2f * i / (4 * Rate))];
        return new()
        {
            Rate = Rate, Song = [ramp, ramp], SongSeconds = 4, MaxLatency = latency, Stems = [("drums", [ramp, ramp])],
            Lanes = [new LiveLaneState { Id = "kick", Devices = [], L = new float[Chunk], R = new float[Chunk], Delay = latency, DelayLine = new float[2 * Math.Max(1, latency)] }],
            Hits = [.. Enumerable.Range(0, 380).Select(i => MixerStateTests.Hit(i * 501, 0, MixerStateTests.Flat(40, 0.1f + i % 3 * 0.05f)))],
            Clicks = [.. Enumerable.Range(0, 100).Select(i => (i * 1900L, i % 4 == 0))],
            Fill = new()
            {
                Sounds = [new(MixerStateTests.Flat(30, 0.2f))], Which = new int[90], Level = 1, Normal = [false], Synth = [false],
                Frames = [.. Enumerable.Range(0, 90).Select(i => i * 2100L)], Lanes = [.. Enumerable.Repeat(new[] { 0 }, 90)], Levels = [.. Enumerable.Repeat(new[] { 0.5f }, 90)],
            },
        };
    }

    private static LiveMix Mix(int[]? loop) =>
        new(1, 1, 1, new() { ["drums"] = 0.5 }, new() { ["kick"] = 1 }, [], loop is [var a, var b] ? [(a + 0.5) / Rate, (b + 0.5) / Rate] : null, true, Limit: false);

    /// <summary>What comes out, with another loop from a block on.</summary>
    private static float[] Play(int latency, int from, int[]? loop, int frames, (int Block, int[]? Loop)? then = null)
    {
        var mixer = new LiveMixer(Rate);
        mixer.Load(Song(latency));
        mixer.SetMix(Mix(loop));
        mixer.Play((from + 0.5) / Rate);
        var output = new float[2 * frames];
        for (int at = 0; at < frames; at += Chunk)
        {
            if (then is { } other && at == other.Block * Chunk) mixer.SetMix(Mix(other.Loop));
            mixer.Read(output.AsSpan(2 * at, 2 * Math.Min(Chunk, frames - at)));
        }
        return output[(2 * mixer.Lookahead)..];
    }

    private static void Same(int latency, int from, int[]? loop, (int Block, int[]? Loop)? then = null)
    {
        const int frames = 40 * Chunk;
        float[] want = Play(0, from, loop, frames, then), heard = Play(latency, from, loop, frames + latency, then);
        for (int i = 0; i < 2 * latency; i++) if (heard[i] != 0) Assert.Fail($"sound {i / 2} frames after Play, before the place it was sent to");
        for (int i = 0; i < want.Length; i++)
            if (Math.Abs(want[i] - heard[2 * latency + i]) > 1e-5) Assert.Fail($"{heard[2 * latency + i]} and not {want[i]} at {i / 2}");
        Assert.Contains(want, x => x > 0.1f);
    }

    [Theory, InlineData(72), InlineData(1000), InlineData(5000), InlineData(70000)]
    public void Played_from_the_middle_it_starts_at_the_playhead(int latency) => Same(latency, 50000, null);

    [Theory]
    [InlineData(1000, 3000), InlineData(1000, 1000), InlineData(1000, 700), InlineData(1000, 300), InlineData(5000, 1100), InlineData(5000, 37), InlineData(300, 1), InlineData(70000, 2000)]
    public void Round_a_loop_shorter_or_longer_than_the_latency_it_stays_in_step(int latency, int length)
    {
        Same(latency, 50000, [50000, 50000 + length]);
        Same(latency, 50000 + length / 2, [50000, 50000 + length]);
        Same(latency, 49000, [50000, 50000 + length]);
    }

    [Fact]
    public void It_stays_in_step_when_the_loop_changes_under_it()
    {
        foreach (int latency in new[] { 72, 1000, 5000 })
            for (int block = 1; block < 30; block += 4)
            {
                Same(latency, 50100, [50000, 51500], (block, null));
                Same(latency, 50100, [50000, 51500], (block, [50200, 50900]));
                Same(latency, 50100, [50000, 51500], (block, [100, 900]));              // behind it: back to that at once
                Same(latency, 50100, null, (block, [50000, 50700]));
            }
    }

    private sealed class Listener : NativeProcessor
    {
        public readonly List<double> Told = [];
        public override void Set(uint id, double normalized) => Told.Add(normalized);
        public override void Process(float[] l, float[] r, int n) { }
    }

    [Fact]
    public void A_curve_behind_more_latency_than_the_loop_is_long_goes_round_with_it()
    {
        // The value jumps in the middle of a loop of four chunks, and is another one before and after the loop.
        const int start = 48000, length = 4 * Chunk;
        double At(int frame) => (start + frame) / (double)Rate;
        List<double> Told(int behind)
        {
            var heard = new Listener();
            var curve = new LiveCurve("d", 0, [0, At(0), At(length / 2), At(length)], [0, 0.2, 0.8, 1], [0, 1, 2], 0);
            var mixer = new LiveMixer(Rate);
            mixer.Load(new LivePrepared
            {
                Rate = Rate, SongSeconds = 10, Curves = [new("kick", curve, Rate, () => [], 0) { Native = heard, Behind = behind }],
                Lanes = [new LiveLaneState { Id = "kick", Devices = [new LiveChainDevice { Id = "d", Native = heard, Bypass = false }], L = new float[Chunk], R = new float[Chunk], DelayLine = new float[2] }],
            });
            mixer.SetMix(new(1, 1, 1, [], [], [], [At(0), At(length) + 0.5 / Rate], false));
            mixer.Play(At(0));
            for (int i = 0; i < 16 + behind / Chunk; i++) mixer.Read(new float[2 * Chunk]);
            return heard.Told;
        }
        Assert.Equal([0.2, 0.8, 0.2, 0.8, 0.2, 0.8, 0.2, 0.8], Told(0));
        Assert.Equal(Told(0), Told(10 * Chunk));
    }
}

/// <summary>An instrument's notes round a loop.</summary>
[Collection("NativeSeams")]
public sealed class LoopNotesTests : IDisposable
{
    private const int Rate = 48000, Chunk = LiveMixer.Chunk, Start = 48000;
    private readonly Rig _rig = new();
    private readonly LiveMixer _mixer = new(Rate);
    private readonly List<(bool On, int Pitch, int Id, long At)> _notes = [];
    private LoadedPlugin? _loaded;

    public void Dispose() { _loaded?.Dispose(); _rig.Dispose(); }

    private static double At(int frame) => (Start + frame + 0.5) / Rate;
    private static LiveMix Mix(int? end) => new(1, 1, 1, [], new() { ["lane"] = 1 }, [], end is { } to ? [At(0), At(to)] : null, false, Limit: false);

    /// <summary>Plays from the loop's start; the notes' places count from there, through all rounds.</summary>
    private void Play(int? loop, params LiveHitState[] hits) => Play(0, loop, hits);

    private void Play(uint latency, int? loop, LiveHitState[] hits)
    {
        StandIn.Instrument = true;
        StandIn.OnCreate = p => p.Latency = latency;
        _loaded = new(_rig.File("synth"), StandIn.ClassId, Rate, Chunk, HostOptions.Live);
        _loaded.Plugin.BlockObserver = (at, _, events, count) =>
        {
            for (int i = 0; i < count; i++) _notes.Add((events[i].Type == 0, events[i].Pitch, events[i].NoteId, at + events[i].SampleOffset));
        };
        _mixer.Load(new LivePrepared
        {
            Rate = Rate, SongSeconds = 20, Hits = hits, MaxLatency = (int)latency,
            Lanes = [new LiveLaneState { Id = "lane", Devices = [], Instrument = new LiveChainDevice { Id = "synth", Plugin = _loaded.Plugin, Bypass = false }, L = new float[Chunk], R = new float[Chunk], DelayLine = new float[2] }],
        });
        _mixer.SetMix(Mix(loop));
        _mixer.Play(At(0));
    }

    private static LiveHitState Note(int at, int pitch, int frames) => new(Start + at, 0, null, 0, 0, 1, 1, 1, 0.8f, Note: pitch, NoteFrames: frames);

    private void Read(int frames) { for (int at = 0; at < frames; at += Chunk) _mixer.Read(new float[2 * Chunk]); }

    [Theory, InlineData(1000), InlineData(4 * Chunk), InlineData(100), InlineData(5000)]
    public void A_held_note_ends_at_the_loops_end_and_the_next_one_is_not_cut(int length)
    {
        // One from the loop's start on and longer than it, one that begins just before its end, one that ends by itself.
        Play(length, Note(0, 60, length + 50), Note(length / 2, 62, 20), Note(length - 5, 64, 30000));
        Read(10 * length);
        for (int round = 0; round < 9; round++)
        {
            long from = round * length;
            var notes = _notes.Where(n => n.At >= from && n.At < from + length || !n.On && n.At == from + length).GroupBy(n => n.Id).Where(g => g.Any(n => n.On)).ToList();
            Assert.Equal([(60, from, from + length), (62, from + length / 2, from + length / 2 + 20), (64, from + length - 5, from + length)],
                         notes.Select(g => (g.First().Pitch, g.Single(n => n.On).At, g.Single(n => !n.On).At)));
        }
        // Where a note ends and begins again, it ends first.
        Assert.All(_notes.Index().Where(n => n.Item is { On: true, Pitch: 60, At: > 0 }), n => Assert.Contains(_notes.Take(n.Index), before => !before.On && before.Pitch == 60 && before.At == n.Item.At));
    }

    [Fact]
    public void A_loop_set_or_let_go_while_a_note_is_held_ends_it_there_or_not()
    {
        Play(null, Note(0, 60, 3000));
        Read(2 * Chunk);
        _mixer.SetMix(Mix(1000));
        Read(1024);
        Assert.Equal([(true, 0L), (false, 1000), (true, 1000)], _notes.Select(n => (n.On, n.At)));
        // The loop goes: this one is as long as it was drawn.
        _mixer.SetMix(Mix(null));
        Read(4000);
        Assert.Equal((false, 4000L), (_notes[^1].On, _notes[^1].At));
        Assert.Equal(4, _notes.Count);
    }

    [Fact]
    public void A_sample_in_an_instruments_place_comes_as_late_as_its_notes()
    {
        Play(700, null, [new(Start + 100, 0, MixerStateTests.Flat(10, 0.25f), 0, 10, 1, 1, 1, 1)]);
        var output = new float[2 * 2000];
        _mixer.Read(output);
        Assert.Equal(100 + 700 + _mixer.Lookahead, Array.FindIndex(output, x => x != 0) / 2);
    }
}
