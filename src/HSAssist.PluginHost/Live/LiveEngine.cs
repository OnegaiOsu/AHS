using System.Diagnostics;
using System.Runtime;
using HSAssist.Plugins;
using NAudio.CoreAudioApi;
using NAudio.Vst3;
using NAudio.Wave;

namespace HSAssist.PluginHost.Live;

/// <summary>
/// Live playback in the plug-in host: owns the audio output (WASAPI or ASIO) and one live instance
/// of every lane device, prepares arrangements for <see cref="LiveMixer"/> on the UI thread, and keeps
/// instances across edits (a device whose plug-in is unchanged keeps playing, tails and all, and its
/// open window stays connected). Runs on the host's UI thread, as every plug-in call outside the
/// audio callback does.
/// </summary>
internal sealed class LiveEngine(Control ui) : IDisposable
{
    private sealed class Instance
    {
        public Vst3Module? Module;
        public required LiveChainDevice Device;
        public required string Plugin;       // path|classId
        public required string AppliedState;
        /// <summary>Parameters the last arrangement's automation set on this instance.</summary>
        public HashSet<uint> Automated = [];
    }

    private IWavePlayer? _output;
    private LiveMixer? _mixer;
    private LiveOutput? _outputChoice;
    private string _outputName = "";
    private int _outputLatency;
    private string? _error;
    private readonly Dictionary<string, Instance> _instances = [];
    /// <summary>
    /// Decoded files, shared by every engine in the host (playback's and the MP3 render's throwaway one,
    /// which reads the same song and stems): requests run one at a time on the host's UI thread.
    /// </summary>
    private static readonly Dictionary<string, (DateTime Modified, float[][] Data)> _audio = new(StringComparer.OrdinalIgnoreCase);
    private readonly Stopwatch _sinceState = Stopwatch.StartNew();

    /// <summary>Main's lane id: its devices run once per lane (one instance each), keyed by that lane.</summary>
    internal const string MainLane = "main";

    /// <summary>
    /// The live instance of a lane device (lane/device id), for its editor window and parameter list. A
    /// Main device has one instance per lane: its window edits the first one and <see cref="Mirror"/>
    /// carries each change to the others, so Main's devices answer while playing.
    /// </summary>
    public Vst3Plugin? InstanceOf(string lane, string device) =>
        lane == MainLane ? MainInstances(device).Select(i => i.Device.Plugin).FirstOrDefault(p => p is not null)
            : _instances.TryGetValue(Key(lane, device), out var i) ? i.Device.Plugin : null;

    private IEnumerable<Instance> MainInstances(string device) =>
        _instances.Where(kv => kv.Key.EndsWith("/" + device, StringComparison.Ordinal) && !kv.Key.StartsWith(MainLane + "/", StringComparison.Ordinal)).Select(kv => kv.Value);

    private static void Release(Instance i) { i.Device.Plugin?.Dispose(); i.Module?.Dispose(); }

    /// <summary>Marks a live instance's state as current (its window changed it), so a reload does not overwrite it.</summary>
    public void Adopt(string lane, string device, string state)
    {
        if (lane == MainLane)
        {
            var all = MainInstances(device).ToList();
            var source = all.FirstOrDefault(i => i.Device.Plugin is not null);
            foreach (var i in all)
            {
                if (i != source && i.Device.Plugin is { } plugin && state.Length > 0 && i.AppliedState != state) plugin.LoadState(Convert.FromBase64String(state));
                i.AppliedState = state;
            }
            return;
        }
        if (_instances.TryGetValue(Key(lane, device), out var one)) one.AppliedState = state;
    }

    /// <summary>
    /// A Main device whose window is open: its state now goes to the instances on the other lanes, so
    /// what is moved in the window is heard on every lane at once.
    /// </summary>
    public void Mirror(string device)
    {
        var all = MainInstances(device).Where(i => i.Device.Plugin is not null).ToList();
        if (all.Count < 2) return;
        string state = Convert.ToBase64String(all[0].Device.Plugin!.SaveState());
        if (state != all[0].AppliedState) Adopt(MainLane, device, state);
    }

    private static string Key(string lane, string device) => $"{lane}/{device}";

    public LiveOpenResult Open(LiveOutput choice)
    {
        if (_mixer is not null && choice == _outputChoice && (choice.Driver == "offline" || _output?.PlaybackState == PlaybackState.Playing))
            return new(_mixer.Rate, _outputLatency, _outputName);
        // The audio callback allocates nothing in its steady state; the collector stays out of its way.
        GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
        _error = null;
        if (choice.Driver == "offline")
        {
            Close();
            _mixer = new LiveMixer(48000);
            _outputLatency = 0;
            _outputName = "offline";
            _outputChoice = choice;
            return new(48000, 0, _outputName);
        }
        ReleaseOutput();
        int rate, wasapiMs = 0;
        IWavePlayer player;
        if (choice.Driver == "asio")
        {
            var names = AsioOut.GetDriverNames();
            if (names.Length == 0) throw new InvalidOperationException("No ASIO driver is installed.");
            string name = names.FirstOrDefault(n => n == choice.Device) ?? names[0];
            var asio = AsioDevice.Open(name);
            rate = choice.SampleRate > 0 && asio.IsSampleRateSupported(choice.SampleRate) ? choice.SampleRate
                 : asio.IsSampleRateSupported(48000) ? 48000 : 44100;
            player = new AsioPlayer(asio, BufferFor(asio, choice.BufferFrames));
            _outputName = $"ASIO: {name}";
        }
        else
        {
            using var devices = new MMDeviceEnumerator();
            var device = string.IsNullOrEmpty(choice.Device) ? devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
                : devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).FirstOrDefault(d => d.FriendlyName == choice.Device)
                  ?? devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            bool exclusive = choice.Driver == "wasapi-exclusive";
            using (var client = device.CreateAudioClient()) rate = exclusive ? 48000 : client.MixFormat.SampleRate;
            wasapiMs = Math.Clamp(choice.BufferFrames > 0 ? (int)Math.Ceiling(choice.BufferFrames * 1000.0 / rate) : choice.LatencyMs, 3, 200);
            var builder = new WasapiPlayerBuilder().WithDevice(device).WithEventSync().WithLatency(wasapiMs)
                .WithMmcssThreadPriority("Pro Audio");
            builder = exclusive ? builder.WithExclusiveMode() : builder.WithSharedMode().WithLowLatency(true);
            player = builder.Build();
            _outputName = $"WASAPI{(exclusive ? " exclusive" : "")}: {device.FriendlyName}";
        }
        // The loaded arrangement and its plug-ins carry over when the rate is the same (the device was
        // only let go while idle); at another rate everything is made again.
        if (_mixer is null || _mixer.Rate != rate)
        {
            Close();
            _mixer = new LiveMixer(rate);
        }
        _mixer.CountDropouts = true;
        player.Init(_mixer);
        _outputLatency = player is AsioPlayer a ? a.LatencyFrames : (int)(wasapiMs / 1000.0 * rate);
        _output = player;
        _output.PlaybackStopped += (_, e) => { if (e.Exception is not null) _error = e.Exception.Message; };
        _output.Play();
        _outputChoice = choice;
        return new(rate, _outputLatency, _outputName);
    }

    /// <summary>A buffer size the driver takes: the asked one within its range and granularity, else its preferred one.</summary>
    private static int? BufferFor(AsioDevice asio, int asked)
    {
        var c = asio.Capabilities;
        if (asked <= 0) return null;
        int size = Math.Clamp(asked, c.BufferMinSize, c.BufferMaxSize);
        if (c.BufferGranularity == -1)       // powers of two only
            size = 1 << (int)Math.Round(Math.Log2(size));
        else if (c.BufferGranularity > 0)
            size = c.BufferMinSize + (size - c.BufferMinSize) / c.BufferGranularity * c.BufferGranularity;
        return Math.Clamp(size, c.BufferMinSize, c.BufferMaxSize);
    }

    /// <summary>An ASIO driver's rates and buffer sizes (the one playing now is asked directly; another is opened briefly).</summary>
    public global::HSAssist.Plugins.AsioInfo AsioInfo(string driver)
    {
        AsioDevice? own = (_output as AsioPlayer)?.Device;
        bool borrowed = own is null || own.DriverName != driver;
        var asio = borrowed ? AsioDevice.Open(driver) : own!;
        try
        {
            var c = asio.Capabilities;
            int[] rates = [.. new[] { 44100, 48000, 88200, 96000, 176400, 192000 }.Where(asio.IsSampleRateSupported)];
            return new global::HSAssist.Plugins.AsioInfo(driver, rates, (int)asio.CurrentSampleRate, c.BufferMinSize, c.BufferMaxSize, c.BufferPreferredSize, c.BufferGranularity);
        }
        finally { if (borrowed) asio.Dispose(); }
    }

    /// <summary>The driver's own control panel (its buffer size, clock and routing live there).</summary>
    public object AsioPanel(string driver)
    {
        AsioDevice? own = (_output as AsioPlayer)?.Device;
        if (own is not null && own.DriverName == driver) { own.ShowControlPanel(); return new { shown = true }; }
        var asio = AsioDevice.Open(driver);
        try { asio.ShowControlPanel(); }
        finally { asio.Dispose(); }
        return new { shown = true };
    }

    /// <summary>Lets the audio device go (other programs can use it), keeping the arrangement and its plug-ins for the next Play.</summary>
    public object? ReleaseOutput()
    {
        if (_output is null) return null;
        _mixer?.Stop();
        try { _output.Stop(); } catch (Exception) { /* already stopped */ }
        _output.Dispose();
        _output = null;
        _outputChoice = null;
        return null;
    }

    public bool DeviceOpen => _output is not null;

    /// <summary>Told how far a bounce is (0..1), every few thousand frames.</summary>
    public static Action<double>? Progress { get; set; }

    private static bool _cancel;

    /// <summary>The bounce running now stops at its next block (from the pipe thread).</summary>
    public static void Cancel() => Volatile.Write(ref _cancel, true);

    /// <summary>A bounce starts with no cancel pending.</summary>
    public static void ClearCancel() => Volatile.Write(ref _cancel, false);
    public bool HasMixer => _mixer is not null;
    public bool Playing => _mixer?.Playing == true;

    public void Close()
    {
        ReleaseOutput();
        _mixer = null;
        _outputChoice = null;
        foreach (var i in _instances.Values) Release(i);
        _instances.Clear();
    }

    private LiveMixer Mixer => _mixer ?? throw new InvalidOperationException("The live output is not open.");

    /// <summary>For the probe: the mixer the audio callback runs.</summary>
    internal LiveMixer MixerForProbe => Mixer;

    /// <summary>How live instances present themselves to the plug-in; the probe sets it to compare variants.</summary>
    internal static Func<bool, Vst3PluginOptions>? OptionsOverride { get; set; }

    /// <summary>A device on a real output runs in real time; the offline engine (a bounce or an export render) says so.</summary>
    private Vst3PluginOptions PluginOptions() =>
        OptionsOverride?.Invoke(_outputChoice?.Driver == "offline") ?? (_outputChoice?.Driver == "offline" ? new Vst3PluginOptions() : Vst3PluginOptions.Live);

    /// <summary>
    /// Prepares an arrangement and hands it to the audio thread. Devices whose plug-in is unchanged
    /// keep their live instance (a changed state is loaded into it); new ones are created at the
    /// engine's rate; ones no longer used are let go once the audio thread is past them.
    /// </summary>
    public object? Load(LiveArrangement a)
    {
        var mixer = Mixer;
        int rate = mixer.Rate;
        var used = new HashSet<string>();
        var lanes = new List<LiveLaneState>();
        var groups = (a.Groups ?? []).Select(grp => new LiveGroupState
        {
            Id = grp.Id,
            Devices = [.. grp.Devices.Where(d => d.Path.StartsWith("native:", StringComparison.Ordinal) || LaneChainInstalled(d.Path)).Select(d => Live(grp.Id, d, rate, used))],
            L = new float[LiveMixer.Chunk], R = new float[LiveMixer.Chunk],
        }).ToList();
        foreach (var lane in a.Lanes)
        {
            var devices = lane.Devices.Where(d => d.Path.StartsWith("native:", StringComparison.Ordinal) || LaneChainInstalled(d.Path))
                .Select(d => Live(lane.Id, d, rate, used)).ToArray();
            var instrument = lane.Instrument is { } i && LaneChainInstalled(i.Path) ? Live(lane.Id, i, rate, used) : null;
            lanes.Add(new LiveLaneState
            {
                Id = lane.Id, Devices = devices, Instrument = instrument, Note = lane.Note,
                NoteFrames = Math.Max(1, (int)(lane.NoteSeconds * rate)),
                L = new float[LiveMixer.Chunk], R = new float[LiveMixer.Chunk],
                Group = lane.Group is { } gid ? groups.FindIndex(x => x.Id == gid) : -1,
            });
        }
        // Delay compensation: every path is lined up with the slowest. A lane in a bus group meets its
        // group's other lanes first (they are summed), then the bus's own devices add their latency.
        int PathOf(LiveLaneState l) => l.Group >= 0 && groups[l.Group].Bus ? -1 : l.Latency;
        var memberMax = groups.Select((grp, gi) => lanes.Where(l => l.Group == gi).Select(l => l.Latency).DefaultIfEmpty(0).Max()).ToList();
        int maxLatency = Math.Max(lanes.Where(l => PathOf(l) >= 0).Select(PathOf).DefaultIfEmpty(0).Max(),
                                  groups.Select((grp, gi) => grp.Bus ? memberMax[gi] + grp.Latency : 0).DefaultIfEmpty(0).Max());
        foreach (var lane in lanes)
        {
            lane.Delay = (PathOf(lane) < 0 ? memberMax[lane.Group] : maxLatency) - lane.Latency;
            lane.DelayLine = new float[Math.Max(1, lane.Delay) * 2];
        }
        for (int gi = 0; gi < groups.Count; gi++)
        {
            groups[gi].Delay = groups[gi].Bus ? maxLatency - (memberMax[gi] + groups[gi].Latency) : 0;
            groups[gi].DelayLine = new float[Math.Max(1, groups[gi].Delay) * 2];
        }
        // A parameter automated before and not any more would keep its last automated value (the
        // instance lives on between loads): the device's saved state is loaded again to put it back.
        var automatedNow = new Dictionary<string, HashSet<uint>>();
        foreach (var h in a.Hits)
            if (h.Lane >= 0 && h.Lane < a.Lanes.Count)
                foreach (string k in (h.Parameters ?? []).Keys)
                    if (k.Split(':') is [var deviceId, var id] && uint.TryParse(id, out uint pid))
                    {
                        // Main's devices of a lane in a bus group run in the group's bus: its copies are the group's.
                        var hitLane = a.Lanes[h.Lane];
                        string owner = hitLane.Group is { } gid && groups.Any(x => x.Id == gid && x.Bus) && !hitLane.Devices.Any(d => d.Id == deviceId) && !(hitLane.Instrument?.Id == deviceId) ? gid : hitLane.Id;
                        string key = Key(owner, deviceId);
                        if (!automatedNow.TryGetValue(key, out var set)) automatedNow[key] = set = [];
                        set.Add(pid);
                    }
        foreach (var (key, instance) in _instances)
        {
            var now = automatedNow.GetValueOrDefault(key) ?? [];
            if (instance.Automated.Except(now).Any() && instance.Device.Plugin is { } plugin && instance.AppliedState.Length > 0)
                plugin.LoadState(Convert.FromBase64String(instance.AppliedState));
            instance.Automated = now;
        }
        LiveChainDevice? GroupDevice(LiveLaneState? lane, string id) =>
            lane is { Group: >= 0 } l && l.Group < groups.Count ? groups[l.Group].Devices.FirstOrDefault(d => d.Id == id) : null;
        var hits = a.Hits.Select(h =>
        {
            var lane = h.Lane >= 0 && h.Lane < lanes.Count ? lanes[h.Lane] : null;
            var parameters = (h.Parameters ?? []).Select(kv =>
            {
                var parts = kv.Key.Split(':');
                var device = lane?.Devices.FirstOrDefault(d => d.Id == parts[0]) ?? (lane?.Instrument?.Id == parts[0] ? lane.Instrument : null) ?? GroupDevice(lane, parts[0]);
                return device?.Plugin is { } plugin && parts.Length == 2 && uint.TryParse(parts[1], out uint id) ? (plugin, id, kv.Value) : default;
            }).Where(x => x.Item1 is not null).ToArray();
            // Built-in devices' automated parameters: set on the device as the hit starts, as plug-ins' are.
            var native = (h.Parameters ?? []).Select(kv =>
            {
                var parts = kv.Key.Split(':');
                var device = lane?.Devices.FirstOrDefault(d => d.Id == parts[0]) ?? GroupDevice(lane, parts[0]);
                return device?.Native is { } n && parts.Length == 2 && uint.TryParse(parts[1], out uint id) ? (n, id, kv.Value) : default;
            }).Where(x => x.Item1 is not null).ToArray();
            float[][]? data = h.Sample is { } path && File.Exists(path) ? Audio(path) : null;
            return new LiveHitState((long)Math.Round(h.Time * rate), h.Lane, data, h.Start, h.End > 0 ? h.End : data?[0].Length ?? 0,
                                    h.Left, h.Right, h.Step, h.Velocity, parameters,
                                    h.Note is { } note ? Math.Clamp(note, 0, 127) : -1, h.NoteSeconds is { } length ? Math.Max(1, (int)(length * rate)) : 0,
                                    h.PostGain, native.Length > 0 ? native : null);
        }).OrderBy(h => h.Frame).ToArray();
        int perBar = Math.Max(1, a.BeatsPerBar);
        var prepared = new LivePrepared
        {
            Rate = rate,
            Song = a.Song is { } song && File.Exists(song) ? Audio(song) : null,
            Stems = a.Stems.Where(s => File.Exists(s.Path)).Select(s => (s.Name, Audio(s.Path))).ToArray(),
            Lanes = [.. lanes], Groups = [.. groups], Hits = hits,
            Clicks = a.Beats.Select((t, i) => ((long)Math.Round(t * rate), i % perBar == 0)).ToArray(),
            SongSeconds = a.SongSeconds, MaxLatency = maxLatency,
        };
        mixer.Load(prepared);
        // Long files this arrangement does not play (a song or stems from before a mode or stem change)
        // leave the cache: the arrangement before keeps its own until the audio thread lets it go.
        var playing = new HashSet<string>(a.Stems.Select(s => s.Path).Append(a.Song ?? "").Concat(a.Hits.Select(h => h.Sample ?? "")), StringComparer.OrdinalIgnoreCase);
        foreach (var stale in _audio.Where(kv => !playing.Contains(kv.Key) && kv.Value.Data[0].Length > rate * 5).Select(kv => kv.Key).ToList())
            _audio.Remove(stale);
        // Instances no longer in any lane go once the audio thread has moved to the new arrangement.
        var gone = _instances.Where(kv => !used.Contains(kv.Key)).ToList();
        foreach (var (key, _) in gone) _instances.Remove(key);
        if (gone.Count > 0)
        {
            var timer = new System.Windows.Forms.Timer { Interval = 500 };
            timer.Tick += (_, _) =>
            {
                timer.Dispose();
                foreach (var (_, i) in gone) Release(i);
            };
            timer.Start();
        }
        return new { maxLatency, hits = hits.Length, lanes = lanes.Count, instances = _instances.Count };
    }

    private static bool LaneChainInstalled(string path) => Directory.Exists(path) || File.Exists(path);

    private LiveChainDevice Live(string lane, LiveDevice d, int rate, HashSet<string> used)
    {
        string key = Key(lane, d.Id), plugin = $"{d.Path}|{d.ClassId}";
        used.Add(key);
        if (NativeProcessor.Create(d.Path, d.State, rate) is { } native)
        {
            // A built-in: made anew from its settings each load (it holds no state worth keeping).
            if (_instances.Remove(key, out var stale)) Release(stale);
            var built = new LiveChainDevice { Id = d.Id, Native = native, Bypass = d.Bypass };
            _instances[key] = new Instance { Device = built, Plugin = plugin, AppliedState = d.State };
            return built;
        }
        if (_instances.TryGetValue(key, out var known) && known.Plugin == plugin && known.Device.Plugin is not null)
        {
            if (known.AppliedState != d.State && d.State.Length > 0)
            {
                known.Device.Plugin!.LoadState(Convert.FromBase64String(d.State));
                known.AppliedState = d.State;
            }
            if (known.Device.Bypass == d.Bypass) return known.Device;
            // Bypass is the lane's choice: a new wrapper around the same instance.
            var rewrapped = new LiveChainDevice { Id = d.Id, Plugin = known.Device.Plugin, Bypass = d.Bypass, Clock = known.Device.Clock };
            rewrapped.Allocate(LiveMixer.Chunk);
            known.Device = rewrapped;
            return rewrapped;
        }
        if (known is not null) { _instances.Remove(key); var old = known; ui.BeginInvoke(() => Release(old)); }
        var module = Vst3Module.Load(PluginScanner.Binary(d.Path));
        var cls = module.GetClasses().FirstOrDefault(c => c.IsAudioModule && c.ClassId.ToString() == d.ClassId);
        if (cls is null) { module.Dispose(); throw new InvalidOperationException($"No plug-in {d.ClassId} in {Path.GetFileName(d.Path)}."); }
        var instance = module.CreatePlugin(cls, rate, LiveMixer.Chunk, PluginOptions());
        BusPatch.Apply(instance);
        if (d.State.Length > 0) instance.LoadState(Convert.FromBase64String(d.State));
        var device = new LiveChainDevice { Id = d.Id, Plugin = instance, Bypass = d.Bypass };
        device.Allocate(LiveMixer.Chunk);
        // A plug-in's first process calls often set things up (allocate, build tables): they happen
        // here, off the audio thread, so its first block in the callback is an ordinary one.
        // Silence only: a signal would leave a tail (a reverb's) that is heard when the device is added.
        for (int i = 0; i < 16; i++) instance.Process(device.In, device.Out, LiveMixer.Chunk);
        if (instance.IsInstrument) instance.ResetEventSchedule();
        _instances[key] = new Instance { Module = module, Device = device, Plugin = plugin, AppliedState = d.State };
        return device;
    }

    /// <summary>A float WAV at the engine's rate, as two channels (kept while unchanged on disk).</summary>
    private float[][] Audio(string path)
    {
        var modified = File.GetLastWriteTimeUtc(path);
        if (_audio.TryGetValue(path, out var known) && known.Modified == modified) return known.Data;
        var (_, data) = ChainRenderer.Read(path);
        float[][] stereo = data.Length >= 2 ? [data[0], data[1]] : [data[0], data[0]];
        _audio[path] = (modified, stereo);
        return stereo;
    }

    public object? Play(LivePlayArgs args) { Mixer.Play(args.From); return null; }
    public object? Stop() { _mixer?.Stop(); return null; }
    public object? SetMix(LiveMix mix) { Mixer.SetMix(mix); return null; }

    public object? Notes(LiveNotesArgs args)
    {
        Mixer.PreviewNotes(args.Lane, args.Pitches, args.Velocity, args.Seconds);
        return null;
    }

    public object? Preview(LivePreviewArgs args)
    {
        var data = Audio(args.Path);
        Mixer.Preview(data, args.Start, args.End > 0 ? args.End : data[0].Length, args.Gain, args.Over);
        return null;
    }

    /// <summary>Plays the arrangement into a file instead of the device (the live versus export check, and tests).</summary>
    public object? Bounce(LiveBounceArgs args)
    {
        var mixer = Mixer;
        if (_output is not null) throw new InvalidOperationException("Bounce runs on an offline engine (open with driver \"offline\").");
        mixer.Play(args.From);
        int total = (int)(args.Seconds * mixer.Rate), block = Math.Clamp(args.BlockFrames, 16, 8192);
        var buffer = new float[block * 2];
        // Everything comes out late by the slowest chain's latency: run past it first, so the file
        // starts at the transport's time, as the position the app shows does.
        for (int late = mixer.Prepared?.MaxLatency ?? 0; late > 0; late -= block)
            mixer.Read(buffer.AsSpan(0, Math.Min(block, late) * 2));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(args.Output))!);
        var watch = Stopwatch.StartNew();
        double worst = 0;
        var blocks = new List<double>(total / block + 1);
        long lastReport = Stopwatch.GetTimestamp();
        using (var writer = new WaveFileWriter(args.Output, WaveFormat.CreateIeeeFloatWaveFormat(mixer.Rate, 2)))
            for (int done = 0; done < total; done += block)
            {
                if (Volatile.Read(ref _cancel)) { Volatile.Write(ref _cancel, false); mixer.Stop(); throw new OperationCanceledException("Stopped."); }
                if (Progress is { } report && Stopwatch.GetElapsedTime(lastReport).TotalMilliseconds >= 100)
                {
                    lastReport = Stopwatch.GetTimestamp();
                    report((double)done / total);
                }
                int n = Math.Min(block, total - done);
                long started = Stopwatch.GetTimestamp();
                mixer.Read(buffer.AsSpan(0, n * 2));
                double took = Stopwatch.GetElapsedTime(started).TotalMicroseconds;
                worst = Math.Max(worst, took);
                blocks.Add(took);
                writer.WriteSamples(buffer, 0, n * 2);
            }
        mixer.Stop();
        double seconds = watch.Elapsed.TotalSeconds;
        blocks.Sort();
        return new { args.Output, cpuPercent = Math.Round(seconds / args.Seconds * 100, 1), worstBlockMicroseconds = Math.Round(worst),
                     p99BlockMicroseconds = Math.Round(blocks[(int)(blocks.Count * 0.99)]), p999BlockMicroseconds = Math.Round(blocks[(int)(blocks.Count * 0.999)]),
                     budgetMicroseconds = Math.Round(block * 1e6 / mixer.Rate) };
    }

    public LiveState State()
    {
        var mixer = _mixer;
        double seconds = Math.Max(1e-3, _sinceState.Elapsed.TotalSeconds);
        _sinceState.Restart();
        var deviceCpu = new Dictionary<string, double>();
        var meters = new Dictionary<string, double>();
        if (mixer?.Prepared is { } p)
        {
            // Read and reset: the next status shows the peak since this one.
            foreach (var lane in p.Lanes) { meters[lane.Id] = Math.Round(lane.Meter, 4); lane.Meter = 0; }
            foreach (var group in p.Groups) { meters[group.Id] = Math.Round(group.Meter, 4); group.Meter = 0; }
            meters["song"] = Math.Round(p.SongMeter, 4);
            p.SongMeter = 0;
            if (p.StemMeters is { } stems)
                for (int s = 0; s < Math.Min(stems.Length, p.Stems.Length); s++) { meters[$"stem:{p.Stems[s].Name}"] = Math.Round(stems[s], 4); stems[s] = 0; }
        }
        if (mixer?.Prepared is { } p2)
        {
            foreach (var lane in p2.Lanes)
                foreach (var d in lane.Devices.Append(lane.Instrument).OfType<LiveChainDevice>())
                    deviceCpu[$"{lane.Id}/{d.Id}"] = Math.Round(Interlocked.Exchange(ref d.Ticks, 0) / (double)Stopwatch.Frequency / seconds * 100, 2);
            foreach (var group in p2.Groups)
                foreach (var d in group.Devices)
                    deviceCpu[$"{group.Id}/{d.Id}"] = Math.Round(Interlocked.Exchange(ref d.Ticks, 0) / (double)Stopwatch.Frequency / seconds * 100, 2);
        }
        var (cpu, peak) = mixer?.TakeCpu() ?? (0, 0);
        return new(mixer is not null, mixer?.Playing == true, mixer?.Position(_outputLatency) ?? 0, Math.Round(cpu, 1), Math.Round(peak, 1),
                   mixer?.Rate ?? 0, _outputLatency, mixer?.Prepared?.MaxLatency ?? 0, _outputName, _error, mixer?.Previewing == true, deviceCpu, meters,
                   mixer?.Late ?? 0, mixer?.Overrun ?? 0, Math.Round(mixer?.MaxGapMs ?? 0, 1), GC.CollectionCount(0), GC.CollectionCount(2));
    }

    public void Dispose() => Close();
}
