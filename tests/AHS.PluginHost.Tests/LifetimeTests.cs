using AHS.PluginHost.Live;
using NAudio.Vst3;

namespace AHS.PluginHost.Tests;

/// <summary>Plug-in lifetimes in the host: files that stay, instances freed only once the audio thread is past, and commands that are never lost.</summary>
[Collection("NativeSeams")]
public sealed class LifetimeTests
{
    [Fact]
    public void A_plug_ins_file_stays_until_the_process_ends()
    {
        var loaded = new List<string>();
        var ended = new List<nint>();
        var (load, exit) = (Vst3Module.SharedLibrary.LoadNative, Vst3Module.SharedLibrary.ExitNative);
        Vst3Module.SharedLibrary.LoadNative = path => { loaded.Add(Path.GetFileName(path)); return (loaded.Count, !path.Contains("Plain")); };
        Vst3Module.SharedLibrary.ExitNative = ended.Add;
        try
        {
            string At(string name) => Path.Combine(Path.GetTempPath(), "ahs-test", name);
            string path = At("Plug.vst3");
            var first = Vst3Module.SharedLibrary.Acquire(path);
            var second = Vst3Module.SharedLibrary.Acquire(path.ToUpperInvariant());      // Windows paths: same file, any case
            Assert.Same(first, second);
            Assert.Equal(["Plug.vst3"], loaded);
            Assert.Equal(2, Vst3Module.SharedLibrary.Count(path));

            second.Release();                 // one of two lanes with the same plug-in is removed
            Assert.Equal(1, Vst3Module.SharedLibrary.Count(path));
            first.Release();                  // and the other: what the plug-in left behind may still call into its file
            first.Release();                  // a second release does nothing
            Assert.Equal(0, Vst3Module.SharedLibrary.Count(path));
            Assert.Empty(ended);

            Assert.Same(first, Vst3Module.SharedLibrary.Acquire(path));       // put on a lane again
            Assert.Equal(["Plug.vst3"], loaded);
            first.Release();

            Vst3Module.SharedLibrary.Acquire(At("Plain.vst3")).Release();     // one without InitDll and ExitDll
            Vst3Module.SharedLibrary.Acquire(At("Last.vst3")).Release();
            Vst3Module.SharedLibrary.Acquire(At("Used.vst3"));                // something still runs in it (its dialog is open)
            Vst3Module.ExitAll();
            Assert.Equal([3, 1], ended);
        }
        finally
        {
            Vst3Module.SharedLibrary.LoadNative = load;
            Vst3Module.SharedLibrary.ExitNative = exit;
        }
    }

    [Fact]
    public void A_file_that_came_with_a_plug_in_stays_too()
    {
        // Any library that is not here yet: a plug-in brings it and lets it go again.
        Trail.LookAtFiles("before");
        string name = ((string[])["msports.dll", "mscat32.dll", "mswsock.dll", "loghours.dll"]).First(n => GetModuleHandle(n) == 0);
        nint file = System.Runtime.InteropServices.NativeLibrary.Load(Path.Combine(Environment.SystemDirectory, name));
        Trail.LookAtFiles("a plug-in");
        System.Runtime.InteropServices.NativeLibrary.Free(file);
        Assert.NotEqual(0, GetModuleHandle(name));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern nint GetModuleHandle(string name);

    [Fact]
    public async Task A_swapped_out_device_waits_for_the_callback_that_was_running_at_the_swap()
    {
        var mixer = new LiveMixer(48000);
        using var inside = new ManualResetEventSlim();
        using var leave = new ManualResetEventSlim();
        // A device that holds the audio thread inside its block, as a plug-in's process() does.
        var holding = new LiveChainDevice { Id = "hold", Native = new Blocking(inside, leave), Bypass = false };
        var lane = new LiveLaneState { Id = "a", Devices = [holding], L = new float[LiveMixer.Chunk], R = new float[LiveMixer.Chunk], DelayLine = new float[2] };
        mixer.Load(new LivePrepared { Rate = 48000, Lanes = [lane], SongSeconds = 10 });
        var callback = Task.Run(() => mixer.Read(new float[LiveMixer.Chunk * 2]));
        Assert.True(inside.Wait(5000));

        // The load swaps the arrangement while that callback still runs the old one.
        mixer.Load(new LivePrepared { Rate = 48000, SongSeconds = 10 });
        long swap = mixer.Epoch;
        Assert.True(mixer.InCallback);
        Assert.False(LiveEngine.AudioPast(mixer, swap, mixer));      // freeing the old device now would crash the callback

        leave.Set();
        await callback.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(LiveEngine.AudioPast(mixer, swap, mixer));
        Assert.True(LiveEngine.AudioPast(mixer, swap, current: null));  // and a closed engine's mixer is never read again
    }

    [Fact]
    public void With_no_callback_running_a_swapped_out_device_can_go_at_once()
    {
        var mixer = new LiveMixer(48000);
        mixer.Read(new float[LiveMixer.Chunk * 2]);
        mixer.Load(new LivePrepared { Rate = 48000, SongSeconds = 10 });
        Assert.True(LiveEngine.AudioPast(mixer, mixer.Epoch, mixer));
    }

    [Fact]
    public void Two_quick_taps_over_playback_both_sound()
    {
        var mixer = new LiveMixer(48000);
        mixer.Load(new LivePrepared { Rate = 48000, SongSeconds = 10 });
        float[][] one = [[0.25f, 0.25f, 0.25f, 0], [0.25f, 0.25f, 0.25f, 0]];
        mixer.Preview(one, 0, 4, 1, over: true);
        mixer.Preview(one, 0, 4, 1, over: true);     // before the audio thread took the first
        mixer.Skip();
        var buffer = new float[LiveMixer.Chunk * 2];
        mixer.Read(buffer);
        Assert.Equal(0.5f, buffer[0], 3);
    }

    [Fact]
    public void A_preview_that_stops_playback_replaces_one_still_waiting()
    {
        var mixer = new LiveMixer(48000);
        mixer.Load(new LivePrepared { Rate = 48000, SongSeconds = 10 });
        float[][] one = [[0.25f, 0.25f, 0], [0.25f, 0.25f, 0]];
        mixer.Preview(one, 0, 3, 1);
        mixer.Preview(one, 0, 3, 1);
        mixer.Skip();
        var buffer = new float[LiveMixer.Chunk * 2];
        mixer.Read(buffer);
        Assert.Equal(0.25f, buffer[0], 3);
    }

    [Fact]
    public void A_rewrapped_device_shares_its_clock_with_the_one_before()
    {
        var before = new LiveChainDevice { Id = "synth", Bypass = false };
        var after = new LiveChainDevice { Id = "synth", Bypass = true, ClockCell = before.ClockCell };
        before.Clock += 256;          // the audio thread still runs the old wrapper until the new arrangement is in
        Assert.Equal(256, after.Clock);
    }

    [Theory]
    [InlineData(0x3UL, 2)]        // stereo side-chain
    [InlineData(0x1UL, 1)]        // mono side-chain: one channel, not two
    [InlineData(0x3FUL, 6)]       // 5.1 aux output
    [InlineData(0UL, 2)]          // a bus that reports no arrangement still gets stereo memory
    public void An_aux_bus_gets_its_own_channel_count(ulong arrangement, int channels) =>
        Assert.Equal(channels, Vst3Plugin.AuxChannels([0x3UL, arrangement], 1));

    [Fact]
    public void An_aux_bus_wider_than_the_pointer_slots_is_held_to_them() =>
        Assert.Equal(32, Vst3Plugin.AuxChannels([0x3UL, ulong.MaxValue], 1));

    private sealed class Blocking(ManualResetEventSlim inside, ManualResetEventSlim leave) : NativeProcessor
    {
        public override int Latency => 0;
        public override void Set(uint id, double value) { }
        public override void Process(float[] l, float[] r, int n)
        {
            inside.Set();
            leave.Wait(5000);
        }
    }
}

/// <summary>The transport and automation an offline render gives a plug-in, block by block.</summary>
public sealed class RenderClockTests
{
    [Fact]
    public void The_transport_runs_with_the_note_instead_of_standing_at_zero()
    {
        var first = ChainRenderer.ContextAt(0, 44100, 150, 1.5, 4, playing: true);
        var later = ChainRenderer.ContextAt(44100, 44100, 150, 1.5, 4, playing: true);      // one second on: 2.5 beats
        Assert.True(first.IsPlaying);
        Assert.Equal(2.5, later.ProjectTimeMusic - first.ProjectTimeMusic, 6);
        Assert.Equal(44100L, later.ProjectTimeSamples - first.ProjectTimeSamples);
        Assert.Equal(150, later.Tempo);
        Assert.Equal(1.5, first.ProjectTimeMusic % 4, 6);        // the note's place in its bar
        Assert.Equal(first.ProjectTimeMusic - 1.5, first.BarPositionMusic, 6);
        Assert.True(first.ProjectTimeSamples > 0);                // never a time before the song's start
    }

    [Fact]
    public void A_ramp_holds_each_value_from_its_time_on()
    {
        var ramp = new AHS.Plugins.ParameterRamp(7, [0, 0.5, 1], [0.1, 0.4, 0.9]);
        Assert.Equal(0.1, ramp.At(-1));
        Assert.Equal(0.1, ramp.At(0.49));
        Assert.Equal(0.4, ramp.At(0.5));
        Assert.Equal(0.9, ramp.At(5));
    }
}

/// <summary>Edits while playing, the loop and Stop: no clicks, no lost audio at the loop's end, no hanging notes.</summary>
public sealed class EditAndStopTests
{
    private const int Rate = 48000;

    [Fact]
    public void Looping_with_plug_in_latency_plays_the_song_up_to_the_loops_end_then_from_its_start()
    {
        // The song's samples count up, so the output says which song frame was heard.
        const float unit = 1e-5f;
        var song = new float[Rate];
        for (int i = 0; i < song.Length; i++) song[i] = i * unit;
        var mixer = new LiveMixer(Rate);
        mixer.Load(new LivePrepared { Rate = Rate, Song = [song, song], SongSeconds = 1, MaxLatency = 960 });
        mixer.SetMix(new AHS.Plugins.LiveMix(1, 1, 1, [], [], [], [0.5, 0.6], false));
        mixer.Play(0.5);
        mixer.Skip();
        var output = new float[Rate * 2];
        for (int at = 0; at < Rate; at += 256) mixer.Read(output.AsSpan(at * 2, Math.Min(256, Rate - at) * 2));
        var heard = Enumerable.Range(0, Rate).Select(i => (int)Math.Round(output[2 * i] / unit)).ToList();
        int jumps = 0;
        for (int i = 961; i < heard.Count; i++)
        {
            if (heard[i] == heard[i - 1] + 1) continue;
            Assert.Equal(28799, heard[i - 1]);       // every frame up to the loop's end was heard
            Assert.Equal(24000, heard[i]);           // then the loop's start
            jumps++;
        }
        Assert.True(jumps >= 5);
        Assert.All(heard.Skip(961), f => Assert.InRange(f, 24000, 28799));
    }

    [Fact]
    public void An_edit_while_playing_neither_replays_nor_skips_hits()
    {
        float[][] click = [[0.5f, 0, 0, 0], [0.5f, 0, 0, 0]];
        LivePrepared Arrangement() => new()
        {
            Rate = Rate, SongSeconds = 10,
            Lanes = [new LiveLaneState { Id = "kick", Devices = [], L = new float[LiveMixer.Chunk], R = new float[LiveMixer.Chunk], DelayLine = new float[2] }],
            Hits = [new LiveHitState(100, 0, click, 0, 4, 1, 1, 1, 1), new LiveHitState(1000, 0, click, 0, 4, 1, 1, 1, 1)],
        };
        var mixer = new LiveMixer(Rate);
        mixer.Load(Arrangement());
        mixer.SetMix(new AHS.Plugins.LiveMix(1, 1, 1, [], new() { ["kick"] = 1 }, [], null, false));
        mixer.Play(0);
        mixer.Skip();
        var output = new float[2048 * 2];
        mixer.Read(output.AsSpan(0, 512 * 2));
        mixer.Load(Arrangement());               // the same hits again: an edit elsewhere
        mixer.Read(output.AsSpan(512 * 2, 1536 * 2));
        var peaks = Enumerable.Range(0, 2048).Where(i => output[2 * i] > 0.25f).ToList();
        Assert.Equal([100, 1000], peaks);
    }

    [Fact]
    public void A_lane_keeps_its_level_and_delay_line_through_an_edit_that_keeps_its_delay()
    {
        var old = new LaneCarry { PostGain = 0.3f, PostTarget = 0.3f, PanL = 0.5f, DelayLine = new float[200] };
        Assert.Same(old, LiveEngine.Carried((old, 100), 100));
        var moved = LiveEngine.Carried((old, 100), 150);         // the slowest chain changed: a new line, the glides go on
        Assert.NotSame(old, moved);
        Assert.Equal(300, moved.DelayLine.Length);
        Assert.Equal(0.3f, moved.PostGain);
        Assert.Equal(0.5f, moved.PanL);
        Assert.Equal(1f, LiveEngine.Carried(null, 10).PostGain);  // a new lane starts at its defaults
    }

    [Fact]
    public void Stop_drops_notes_still_to_come_and_ends_sounding_ones_with_their_own_note_off()
    {
        // (sample, on, note id): a note sounding since 100 (its off at 9000), and one to start at 5000.
        var events = new List<(long Sample, bool On, int Id)> { (9000, false, 1), (5000, true, 2), (12000, false, 2), (500, false, 7) };
        Vst3Plugin.StopAt(events, 0, 2000, e => e.On, e => !e.On, e => e.Sample, (e, at) => (at, e.On, e.Id));
        Assert.Equal([(2000L, false, 1), (2000L, false, 2), (500L, false, 7)], events);
        // From a place on: what is before it stays.
        events = [(9000, true, 1), (9000, false, 1), (5000, true, 2), (9000, false, 2)];
        Vst3Plugin.StopAt(events, 2, 2000, e => e.On, e => !e.On, e => e.Sample, (e, at) => (at, e.On, e.Id));
        Assert.Equal([(9000L, true, 1), (9000L, false, 1), (2000L, false, 2)], events);
    }
}
