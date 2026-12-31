using AHS.PluginHost.Live;
using AHS.Plugins;
using NAudio.Vst3;

namespace AHS.PluginHost.Tests;

/// <summary>What the audio thread allocates for the notes of an instrument (<see cref="Alone"/>, as <see cref="MixerAllocationTests"/>).</summary>
[Collection("Alone")]
public sealed class NoteAllocationTests : IDisposable
{
    private const int Rate = 48000, Chunk = LiveMixer.Chunk;
    private readonly Rig _rig = new();
    private readonly List<LoadedPlugin> _loaded = [];

    public void Dispose() { foreach (var l in _loaded) l.Dispose(); _rig.Dispose(); }

    /// <summary>A mixer with an instrument that plays every pitch, several notes of each at a time.</summary>
    private LiveMixer Playing()
    {
        StandIn.Instrument = true;
        var loaded = new LoadedPlugin(_rig.File("synth"), StandIn.ClassId, Rate, Chunk, HostOptions.Live);
        _loaded.Add(loaded);
        Assert.True(loaded.Plugin.IsInstrument);
        loaded.WarmUp(Chunk);
        var mixer = new LiveMixer(Rate);
        mixer.Load(new LivePrepared
        {
            Rate = Rate, SongSeconds = 20, Tempo = LiveTempo.From([.. Enumerable.Range(0, 40).Select(i => i * 0.5)], 4),
            Lanes = [new LiveLaneState { Id = "lane", Devices = [], Instrument = new LiveChainDevice { Id = "synth", Plugin = loaded.Plugin, Bypass = false, Rest = new() { After = 5 * Chunk } }, L = new float[Chunk], R = new float[Chunk], DelayLine = new float[2] }],
            Hits = [.. Enumerable.Range(0, 4000).Select(i => new LiveHitState(i * 100, 0, null, 0, 0, 1, 1, 1, 0.8f, Note: i % 128, NoteFrames: 20000))],
        });
        mixer.SetMix(new LiveMix(1, 1, 1, [], new() { ["lane"] = 1 }, [], null, false));
        return mixer;
    }

    private static readonly float[] Buffer = new float[2 * Chunk];

    /// <summary>What the callbacks of a session allocated, in each of its parts.</summary>
    private static List<(string Part, long Bytes)> Session(LiveMixer mixer)
    {
        var (whole, slow, looped) = (new LiveMix(1, 1, 1, [], new() { ["lane"] = 1 }, [], null, false), new LiveMix(1, 1, 1, [], new() { ["lane"] = 1 }, [], null, false, Speed: 0.5),
                                     new LiveMix(1, 1, 1, [], new() { ["lane"] = 1 }, [], [1, 1.1], false));
        var made = new List<(string, long)>(16);
        void Run(string part, int blocks)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < blocks; i++) mixer.Read(Buffer);
            made.Add((part, GC.GetAllocatedBytesForCurrentThread() - before));
        }
        mixer.Play(0); Run("play", 200);
        mixer.Play(3); Run("jump", 200);
        mixer.Stop(); Run("stop", 20);
        mixer.PreviewNotes("lane", [60, 64, 67], 0.8f, 0.2); Run("note", 60);
        mixer.Play(1); mixer.SetMix(looped); Run("loop", 200);
        mixer.SetMix(slow); Run("slower", 200);
        mixer.SetMix(whole); Run("as it is again", 200);
        mixer.Stop(); Run("stop again", 20);
        return made;
    }

    [Fact]
    public void Play_stop_and_jumps_allocate_nothing_on_the_audio_thread()
    {
        var (warm, fresh) = (Playing(), Playing());
        Session(warm);                                              // compiled
        GC.Collect();                                               // one still running in the background ends too
        int collections = GC.CollectionCount(0);
        var again = Session(warm);
        var first = Session(fresh);                                 // an instrument's very first notes
        Assert.Equal(collections, GC.CollectionCount(0));           // measured with none in between
        Assert.All(again.Concat(first), part => Assert.Equal((part.Part, 0), part));
    }

    [Fact]
    public void Every_note_still_ends_with_its_own_note_off_after_a_stop()
    {
        StandIn.Instrument = true;
        var loaded = new LoadedPlugin(_rig.File("synth"), StandIn.ClassId, Rate, Chunk, HostOptions.Live);
        _loaded.Add(loaded);
        var plugin = loaded.Plugin;
        var seen = new List<(int Type, int Pitch, int Id, long At)>();
        plugin.BlockObserver = (at, _, events, count) => { for (int i = 0; i < count; i++) seen.Add((events[i].Type, events[i].Pitch, events[i].NoteId, at + events[i].SampleOffset)); };
        float[] left = new float[Chunk], right = new float[Chunk];
        void Block() => plugin.ProcessStereo(left, right, Chunk, silentInput: true);
        plugin.ScheduleNoteOn(0, 60, 0.8f); plugin.ScheduleNoteOff(5000, 60);
        plugin.ScheduleNoteOn(10, 60, 0.8f); plugin.ScheduleNoteOff(6000, 60);
        plugin.ScheduleNoteOn(3000, 62, 0.8f); plugin.ScheduleNoteOff(4000, 62);
        Block();
        plugin.StopScheduledNotes(Chunk);
        plugin.ScheduleNoteOn(Chunk + 20, 60, 0.8f); plugin.ScheduleNoteOff(Chunk + 40, 60);
        Block();
        Assert.Equal([(0, 60, 1, 0L), (0, 60, 2, 10L)], seen.Take(2));
        Assert.Equal([1, 2, 3], seen.Where(e => e.Type == 1 && e.At == Chunk).Select(e => e.Id).Order());      // the one that never began too: a note-off without a note does nothing
        Assert.Equal([(0, 60, 4, Chunk + 20L), (1, 60, 4, Chunk + 40L)], seen.TakeLast(2));
        Assert.Empty(plugin.PendingNotes());
    }
}
