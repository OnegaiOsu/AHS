using AHS.PluginHost.Live;
using AHS.Plugins;
using NAudio.Vst3;
using NAudio.Wave;

namespace AHS.PluginHost.Tests;

/// <summary>What a plug-in gets from the host and gives it back: its sound, its silence, its two halves, and its end.</summary>
[Collection("NativeSeams")]
public sealed class PluginSidesTests : IDisposable
{
    private readonly Rig _rig = new();
    public void Dispose() => _rig.Dispose();

    private LoadedPlugin Load(string name = "fx") => new(_rig.File(name), StandIn.ClassId, 44100, 256, HostOptions.Live);
    private static float[] Filled(float value, int n = 256) { var f = new float[n]; Array.Fill(f, value); return f; }
    private static List<string> Of(string half) => [.. StandIn.Log.Where(l => l.StartsWith(half))];

    // ---- Its two halves ----

    [Fact]
    public void Both_halves_lose_the_host_and_each_other_before_they_go()
    {
        StandIn.TwoHalves = true;
        Load().Dispose();
        Assert.Equal(["sound connected", "sound disconnected", "sound gone"], Of("sound"));
        Assert.Equal(["knobs has a host", "knobs connected", "knobs has no host", "knobs disconnected", "knobs gone"], Of("knobs"));
        var all = StandIn.Log.ToList();
        Assert.True(all.IndexOf("knobs has no host") < all.IndexOf("sound disconnected"));
        Assert.True(Math.Max(all.IndexOf("knobs disconnected"), all.IndexOf("sound disconnected")) < Math.Min(all.IndexOf("knobs gone"), all.IndexOf("sound gone")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_half_that_was_connected_is_disconnected_also_when_the_other_refused(bool sound)
    {
        StandIn.TwoHalves = true;
        (StandInSound.Refuses, StandInKnobs.Refuses) = (sound, !sound);
        Load().Dispose();
        string refused = sound ? "sound" : "knobs", other = sound ? "knobs" : "sound";
        Assert.DoesNotContain(Of(refused), l => l.Contains("disconnected"));
        Assert.Contains($"{other} disconnected", StandIn.Log);
        Assert.Contains($"{other} gone", StandIn.Log);
    }

    // ---- One channel in ----

    [Fact]
    public void A_plug_in_with_one_input_hears_both_sides()
    {
        StandIn.Mono = true;
        float heard = 0;
        StandIn.OnSound = (_, sound) => heard = sound[0][100];
        using var loaded = Load();
        Assert.Equal(1, loaded.Plugin.InputChannelCount);
        loaded.Plugin.ProcessStereo(Filled(0.5f), Filled(0), 256, silentInput: false);
        Assert.Equal(0.25f, heard);
        loaded.Plugin.ProcessStereo(Filled(0), Filled(0.5f), 256, silentInput: false);
        Assert.Equal(0.25f, heard);
        loaded.Plugin.ProcessStereo(Filled(0.3f), Filled(0.3f), 256, silentInput: false);
        Assert.Equal(0.3f, heard);                  // the same on both sides: as loud as it was, to the last bit
        loaded.Plugin.ProcessStereo(Filled(0.3f), Filled(0.3f), 256, silentInput: true);
        Assert.Equal(0f, heard);
    }

    [Theory]
    [InlineData(0.5f, 0f, 0.25f)]
    [InlineData(0f, 0.5f, 0.25f)]
    [InlineData(0.3f, 0.3f, 0.3f)]
    public void A_sound_made_through_it_has_both_sides_too(float left, float right, float each)
    {
        StandIn.Mono = true;
        StandIn.OnSound = (_, _) => { };
        string wav = Path.ChangeExtension(_rig.File("fx"), ".in.wav"), made = Path.ChangeExtension(wav, ".out.wav");
        using (var writer = new NAudio.Wave.WaveFileWriter(wav, NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(44100, 2)))
            for (int i = 0; i < 2000; i++) { writer.WriteSample(left); writer.WriteSample(right); }
        _rig.Get(Ops.Render, new RenderArgs([new(_rig.File("fx"), StandIn.ClassId, "")], wav, made, new RenderRules(Rate: 44100)));
        using var reader = new NAudio.Wave.WaveFileReader(made);
        var frame = new float[reader.WaveFormat.Channels * 100];
        Assert.Equal(frame.Length, reader.ToSampleProvider().Read(frame));
        Assert.All(frame, v => Assert.Equal(each, v));
    }

    // ---- Silence ----

    [Fact]
    public void It_is_told_in_every_block_which_sides_are_silent()
    {
        StandIn.OnSound = (_, _) => { };
        using var loaded = Load();
        var plugin = StandIn.All.Values.Last();
        (ulong, ulong) Told(float left, float right, bool silent = false)
        {
            Assert.Equal(0, loaded.Plugin.ProcessStereo(Filled(left), Filled(right), 256, silent));
            return plugin.Told;
        }
        // Not while it takes up its settings: some do nothing in a silent block, and would do it in the sound after it.
        void Settles()
        {
            for (int i = 0; i < 35; i++) Assert.Equal((0ul, 0ul), Told(0, 0));         // 0.2 s
            Assert.Equal((3ul, 0ul), Told(0, 0));
        }
        Settles();
        loaded.LoadState(StandIn.Settings(0.4));
        Settles();
        loaded.Plugin.QueueProcessorParameter(StandInComponent.Knob, 0.3);
        Settles();
        Assert.Equal((0ul, 0ul), Told(0.1f, 0.1f));
        Assert.Equal((3ul, 0ul), Told(0, 0));
        Assert.Equal((3ul, 0ul), Told(0.1f, 0.1f, silent: true));
        Assert.Equal((2ul, 0ul), Told(0.1f, 0));
        Assert.Equal((1ul, 0ul), Told(0, 0.1f));
        plugin.Says = 3;                            // its output is silent now
        Assert.Equal((0ul, 0ul), Told(0.1f, 0.1f));
        Assert.Equal(3ul, loaded.Plugin.LastOutputSilenceFlags);
        plugin.Says = null;                         // and then it says nothing of it
        Assert.Equal((0ul, 0ul), Told(0.1f, 0.1f));
        Assert.Equal(0ul, loaded.Plugin.LastOutputSilenceFlags);
        var side = new float[256 * 2];
        for (int i = 0; i < 256; i++) side[2 * i] = 0.1f;
        loaded.Plugin.Process(side, new float[256 * 2], 256);
        Assert.Equal((2ul, 0ul), plugin.Told);
    }

    // ---- What it reports by itself ----

    private static void Block(LoadedPlugin loaded) => Assert.Equal(0, loaded.Plugin.ProcessStereo(new float[256], new float[256], 256, silentInput: true));

    [Fact]
    public void A_reported_value_reaches_its_window_and_counts_as_no_edit()
    {
        using var loaded = Load();
        var (host, plugin) = (loaded.Plugin, StandIn.All.Values.Last());
        var said = new List<string>();
        host.ControlMoved += (id, value) => said.Add($"moved {id}");
        host.ControlHeld += (id, held) => said.Add($"held {id}");
        host.RestartRequested += (_, flags) => said.Add($"restart {flags}");
        int shown = 0;
        plugin.Shown = (id, value) => { shown++; plugin.Echo(id, value); };           // it answers as if a hand had turned it
        plugin.Reports.Enqueue((StandInComponent.Meter, 0.25));
        plugin.Reports.Enqueue((StandInComponent.Meter, 0.75));
        plugin.Reports.Enqueue((StandInComponent.Knob, 0.5));
        plugin.Reports.Enqueue((99, 0.5));                                            // no parameter of its
        Block(loaded);
        Assert.Equal((0d, 0d), (plugin.Level, plugin.Value));                         // not from the audio thread
        host.ShowReported();
        Assert.Equal((0.75, 0.5), (plugin.Level, plugin.Value));
        Assert.Equal(2, shown);
        Assert.Empty(said);
        Assert.False(host.HasQueuedValues);                                           // and its processor is told nothing
        host.ShowReported();
        plugin.Reports.Enqueue((StandInComponent.Meter, 0.75));
        Block(loaded);
        host.ShowReported();
        Assert.Equal(2, shown);                                                       // the same again: nothing to show
        plugin.Echo(StandInComponent.Knob, 0.1);                                      // a real one still counts
        Assert.Contains("moved 1", said);
    }

    [Fact]
    public void A_curves_knob_is_left_to_the_curve_until_it_is_set()
    {
        using var loaded = Load();
        var (host, plugin) = (loaded.Plugin, StandIn.All.Values.Last());
        host.QueueProcessorParameter(StandInComponent.Knob, 0.3);
        plugin.Reports.Enqueue((StandInComponent.Knob, 0.9));
        Block(loaded);
        host.ShowReported();
        Assert.Equal(0, plugin.Value);
        host.Parameters.GetById(StandInComponent.Knob).NormalizedValue = 0.6;
        plugin.Reports.Enqueue((StandInComponent.Knob, 0.8));
        Block(loaded);
        host.ShowReported();
        Assert.Equal(0.6, plugin.Value);                                              // just set: it stays for a moment
        Thread.Sleep(600);
        host.ShowReported();
        Assert.Equal(0.8, plugin.Value);
    }

    [Fact]
    public void What_was_reported_before_a_value_or_new_settings_is_not_shown_after_them()
    {
        using var loaded = Load();
        var (host, plugin) = (loaded.Plugin, StandIn.All.Values.Last());
        plugin.Reports.Enqueue((StandInComponent.Knob, 0.9));
        Block(loaded);
        loaded.LoadState(StandIn.Settings(0.4));
        host.ShowReported();
        Assert.Equal(0.4, plugin.Value);
        plugin.Reports.Enqueue((StandInComponent.Knob, 0.9));
        Block(loaded);
        host.Parameters.GetById(StandInComponent.Knob).NormalizedValue = 0.2;
        Block(loaded);
        Thread.Sleep(600);
        host.ShowReported();
        Assert.Equal(0.2, plugin.Value);
    }

    [Fact]
    public void Nothing_is_allocated_for_it_in_a_block()
    {
        using var loaded = Load();
        var (host, plugin) = (loaded.Plugin, StandIn.All.Values.Last());
        var (left, right) = (new float[256], new float[256]);
        for (int i = 0; i < 64; i++) plugin.Reports.Enqueue(((uint)(1 + i % 2), i / 64d));
        host.ProcessStereo(left, right, 256, silentInput: true);
        host.ProcessStereo(left, right, 256, silentInput: true);
        for (int i = 0; i < 4; i++) plugin.Reports.Enqueue(((uint)(1 + i % 2), 0.5));
        long before = GC.GetAllocatedBytesForCurrentThread();
        host.ProcessStereo(left, right, 256, silentInput: true);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void A_window_opens_with_what_was_reported_before_and_nothing_is_saved_for_it()
    {
        _rig.Get(Ops.LiveOpen, new LiveOutput("offline"));
        Rig.Done(_rig.Load(_rig.Device("a")), "the plug-in is loaded");
        var plugin = StandIn.All[1];
        plugin.Reports.Enqueue((StandInComponent.Meter, 0.75));
        // Something is set by the app, so that its processor runs without a device.
        _rig.Get(Ops.DeviceParameters, new DeviceParametersArgs(_rig.File("a"), StandIn.ClassId, "", "key/a", new() { [StandInComponent.Knob] = 0.4 }, "lane", "a"));
        Rig.Until(() => plugin.Reports.IsEmpty, "its processor runs");
        Assert.Equal(0, plugin.Level);
        int told = _rig.Told(Ops.SettingsChanged);
        Rig.Done(_rig.Open("a"), "its window opens");
        Assert.Equal(0.75, plugin.Level);
        plugin.Reports.Enqueue((StandInComponent.Meter, 0.5));
        Thread.Sleep(1000);
        Assert.Equal(told, _rig.Told(Ops.SettingsChanged));
        Assert.Equal(0, _rig.Told(Ops.KnobMoved) + _rig.Told(Ops.KnobsSet) + _rig.Told(Ops.EditorTouched));
        Assert.Equal(0.4, plugin.Value);
    }

    [Fact]
    public void A_click_saves_nothing_of_what_it_reports_all_the_time_and_a_turn_is_saved()
    {
        _rig.Get(Ops.LiveOpen, new LiveOutput("offline"));
        Rig.Done(_rig.Load(_rig.Device("a")), "the plug-in is loaded");
        var plugin = StandIn.All[1];
        int asked = plugin.Saves;
        Rig.Done(_rig.Open("a"), "its window opens");
        bool knob = true;
        using var stop = new ManualResetEventSlim();
        var playback = new Thread(() =>
        {
            var random = new Random(1);
            var mixer = _rig.Plugins.Live.MixerForProbe;
            var block = new float[2 * LiveMixer.Chunk];
            while (!stop.Wait(3))
            {
                if (Volatile.Read(ref knob)) plugin.Reports.Enqueue((StandInComponent.Knob, random.NextDouble()));
                plugin.Reports.Enqueue((StandInComponent.Meter, random.NextDouble()));
                mixer.Read(block);
            }
        }) { IsBackground = true };
        playback.Start();
        try
        {
            Rig.Until(() => Volatile.Read(ref plugin.Saves) > asked, "it is asked what it has at first");
            double first = Volatile.Read(ref plugin.Value);
            Rig.Until(() => Volatile.Read(ref plugin.Value) != first, "its knob moves");
            Rig.Message(plugin.View!.Handle, StandInView.Click);
            Rig.Until(() => _rig.Told(Ops.EditorTouched) == 2, "the click is looked at");
            Assert.Equal(0, _rig.Told(Ops.SettingsChanged) + _rig.Told(Ops.KnobMoved) + _rig.Told(Ops.KnobsSet));

            // The meter goes on, and a hand turns the knob.
            Volatile.Write(ref knob, false);
            Rig.Until(() => plugin.Reports.All(r => r.Id == StandInComponent.Meter), "its knob stops");
            Thread.Sleep(300);
            plugin.View!.Clicked = () => plugin.Turn(0.3);
            Rig.Message(plugin.View!.Handle, StandInView.Click);
            Rig.Until(() => _rig.Told(Ops.SettingsChanged) == 1, "the turn is saved");
            Assert.Equal(StandIn.Settings(0.3), (string?)_rig.Events.Last(e => (string?)e["event"] == Ops.SettingsChanged)["state"]);
        }
        finally
        {
            stop.Set();
            playback.Join();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void What_a_click_did_late_and_without_a_word_is_saved_with_the_next_one(bool meter)
    {
        _rig.Get(Ops.LiveOpen, new LiveOutput("offline"));
        Rig.Done(_rig.Load(_rig.Device("a")), "the plug-in is loaded");
        var plugin = StandIn.All[1];
        int asked = plugin.Saves;
        Rig.Done(_rig.Open("a"), "its window opens");
        using var stop = new ManualResetEventSlim();
        var playback = new Thread(() =>
        {
            var random = new Random(1);
            var mixer = _rig.Plugins.Live.MixerForProbe;
            var block = new float[2 * LiveMixer.Chunk];
            while (!stop.Wait(3))
            {
                if (meter) plugin.Reports.Enqueue((StandInComponent.Meter, random.NextDouble()));
                mixer.Read(block);
            }
        }) { IsBackground = true };
        playback.Start();
        try
        {
            Rig.Until(() => Volatile.Read(ref plugin.Saves) > asked, "it is asked what it has at first");
            Thread.Sleep(300);
            Rig.Message(plugin.View!.Handle, StandInView.Click);
            Rig.Until(() => _rig.Told(Ops.EditorTouched) == 2, "the first click is looked at");
            Assert.Equal(0, _rig.Told(Ops.SettingsChanged));
            Volatile.Write(ref plugin.Value, 0.9);
            Thread.Sleep(300);
            Rig.Message(plugin.View!.Handle, StandInView.Click);
            Rig.Until(() => _rig.Told(Ops.EditorTouched) == 4, "the second click is looked at");
            Assert.Equal(1, _rig.Told(Ops.SettingsChanged));
            Assert.Equal(StandIn.Settings(0.9), (string?)_rig.Events.Last(e => (string?)e["event"] == Ops.SettingsChanged)["state"]);
        }
        finally
        {
            stop.Set();
            playback.Join();
        }
    }

    [Fact]
    public void Where_a_curve_left_its_knob_is_not_saved_and_what_came_late_beside_it_is()
    {
        _rig.Get(Ops.LiveOpen, new LiveOutput("offline"));
        var curve = new LiveCurve("a", StandInComponent.Knob, [0, 10], [0, 1], [], 0);
        _rig.Get(Ops.LiveLoad, new LiveArrangement(null, [], [new LiveLane("lane", [_rig.Device("a", StandIn.Settings(0.3))], Curves: [curve])], [], [], 4, 10));
        var plugin = StandIn.All[1];
        Rig.Done(_rig.Open("a"), "its window opens");
        using var stop = new ManualResetEventSlim();
        var playback = new Thread(() =>
        {
            var mixer = _rig.Plugins.Live.MixerForProbe;
            var block = new float[2 * LiveMixer.Chunk];
            while (!stop.Wait(3)) mixer.Read(block);
        }) { IsBackground = true };
        playback.Start();
        try
        {
            int clicks = 0;
            void Click()
            {
                Rig.Message(plugin.View!.Handle, StandInView.Click);
                clicks++;
                Rig.Until(() => _rig.Told(Ops.EditorTouched) == 2 * clicks, $"click {clicks} is looked at");
            }
            Rig.Until(() => Volatile.Read(ref plugin.Value) < 0.001, "its knob is where the curve begins");
            Thread.Sleep(1000);
            Click();
            for (int round = 0; round < 2; round++)
            {
                _rig.Get(Ops.LivePlay, new LivePlayArgs(1 + round));
                Rig.Until(() => Volatile.Read(ref plugin.Value) > 0.12 + round * 0.1, "its knob follows the curve");
                _rig.Get(Ops.LiveStop);
                Click();
                _rig.Get(Ops.LiveAt, new LivePlayArgs(5 + round));
                Rig.Until(() => Math.Abs(Volatile.Read(ref plugin.Value) - 0.5 - round * 0.1) < 0.001, "its knob is where the playhead stands");
                Click();
            }
            Assert.Equal(0, _rig.Told(Ops.SettingsChanged));

            // A preset that is there only after the click was looked at.
            foreach (string preset in new[] { "Pad", "Organ" })
            {
                plugin.Preset = preset;
                Thread.Sleep(300);
                Click();
                byte[] told = Convert.FromBase64String((string)_rig.Events.Last(e => (string?)e["event"] == Ops.SettingsChanged)["state"]!);
                Assert.EndsWith($" {preset}", System.Text.Encoding.ASCII.GetString(told[12..^4]));
            }
            Assert.Equal(2, _rig.Told(Ops.SettingsChanged));
        }
        finally
        {
            stop.Set();
            playback.Join();
        }
    }

    // ---- Its end while it still runs ----

    [Fact]
    public async Task A_plug_in_that_does_not_come_back_keeps_its_memory()
    {
        using var inside = new ManualResetEventSlim();
        using var leave = new ManualResetEventSlim();
        var loaded = Load();
        var plugin = loaded.Plugin;
        StandIn.OnProcess = _ => { inside.Set(); leave.Wait(20_000); };
        StandIn.OnSound = (_, sound) => Array.Fill(sound[0], 0.5f);
        var (left, right) = (Filled(0.1f), Filled(0.1f));
        var block = Task.Run(() => plugin.ProcessStereo(left, right, 256, silentInput: false));
        Assert.True(inside.Wait(5000));
        loaded.Dispose();
        Assert.DoesNotContain("1 gone", StandIn.Log);
        Assert.Throws<ObjectDisposedException>(() => plugin.ProcessStereo(Filled(0), Filled(0), 256, silentInput: false));
        GC.Collect();
        GC.WaitForPendingFinalizers();
        leave.Set();
        Assert.Equal(0, await block.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0.5f, left[100]);              // its block ended in memory that is still its own
        Assert.Throws<ObjectDisposedException>(() => plugin.ProcessStereo(Filled(0), Filled(0), 256, silentInput: false));
        Assert.Throws<ObjectDisposedException>(() => plugin.Process(new float[512], new float[512], 256));
        Vst3Module.ExitAll();
        Assert.DoesNotContain("file told of the end", StandIn.Log);
        loaded.Dispose();                           // a second time does nothing
    }

    [Fact]
    public async Task One_that_comes_back_in_time_goes_as_ever()
    {
        using var inside = new ManualResetEventSlim();
        var loaded = Load();
        StandIn.OnProcess = _ => { inside.Set(); Thread.Sleep(300); StandIn.Log.Enqueue("block over"); };
        var block = Task.Run(() => loaded.Plugin.ProcessStereo(Filled(0.1f), Filled(0.1f), 256, silentInput: false));
        Assert.True(inside.Wait(5000));
        loaded.Dispose();
        var all = StandIn.Log.ToList();
        Assert.InRange(all.IndexOf("block over"), 0, all.IndexOf("1 gone"));
        await block;
    }
}
