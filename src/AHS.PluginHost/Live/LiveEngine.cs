using System.Diagnostics;
using System.Runtime;
using AHS.Plugins;
using NAudio.CoreAudioApi;
using NAudio.Vst3;
using NAudio.Wave;

namespace AHS.PluginHost.Live;

/// <summary>
/// Live playback in the plug-in host: owns the audio output (WASAPI or ASIO) and one live instance
/// of every lane device, prepares arrangements for <see cref="LiveMixer"/> on the UI thread, and keeps
/// instances across edits (a device whose plug-in is unchanged keeps playing, tails and all, and its
/// open window stays connected). Runs on the host's UI thread, as every plug-in call outside the
/// audio callback does.
/// </summary>
/// <param name="thread">That thread; null for an engine that lives within one request (a render): its plug-ins are its own, and what they ask for later is of no use to it.</param>
internal sealed class LiveEngine(HostThread? thread) : IDisposable
{
    private sealed class Instance
    {
        /// <summary>The plug-in (null: a built-in).</summary>
        public LoadedPlugin? Loaded;
        public required LiveChainDevice Device;
        public required string Plugin;       // path|classId
        /// <summary>The settings it has, as the app has them too.</summary>
        public required string AppliedState;
        /// <summary>When it had those without being given them (<see cref="Adopt"/>; 0: it was).</summary>
        public long Adopted;
        /// <summary>Parameters the last arrangement's automation set on this instance.</summary>
        public HashSet<uint> Automated = [];
        /// <summary>Where its settings have those: they go back there when their curve is deleted while its window is open.</summary>
        public Dictionary<uint, double> Saved = [];
        /// <summary>The state a plug-in made without a saved one started with (null: it was made with one), to go back to.</summary>
        public string? Initial;
    }

    // The status, previews and the transport read these on the pipe thread; the UI thread sets them.
    private volatile IWavePlayer? _output;
    private volatile LiveMixer? _mixer;
    private LiveOutput? _outputChoice;
    private volatile string _outputName = "";
    private volatile OutputDelay _delay = OutputDelay.None;
    /// <summary>Measures the open output's delay (null: its driver says it, or it is known by now).</summary>
    private OutputClock? _clock;
    /// <summary>The last one that was measured, and on what: the same output has it from the start when it opens again.</summary>
    private (LiveOutput Choice, string Name, int Rate, int Frames)? _measured;
    private volatile string? _error;
    // Output recovery: a driver reset request, a device that stopped by itself, or callbacks that stopped for
    // over a second reopen the output (bounded), falling back to the driver's preferred buffer, and say so.
    private readonly List<long> _troubles = [];
    private bool _recovering;
    private int? _bufferOverride;
    private LiveOutput? _overrideFor;
    private sealed record Notice(string Text, DateTime At);
    private volatile Notice? _notice;
    private long _openedAt;
    private System.Windows.Forms.Timer? _watchdog;
    private int _askedBuffer;
    private readonly Dictionary<string, Instance> _instances = [];
    /// <summary>
    /// Decoded files, shared by every engine in the host (playback's and the MP3 render's throwaway one,
    /// which reads the same song and stems): requests run one at a time on the host's UI thread.
    /// </summary>
    /// <summary>The decoded files are read by the UI thread (loads) and the pipe thread (previews).</summary>
    private static readonly object AudioLock = new();
    private static readonly Dictionary<string, (DateTime Modified, float[][] Data)> _audio = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>When each decoded file was last asked for (a running number): the ones asked for longest ago leave first.</summary>
    private static readonly Dictionary<string, long> _audioUsed = new(StringComparer.OrdinalIgnoreCase);
    private static long _audioClock;
    /// <summary>
    /// How much decoded audio is kept beyond what the arrangement plays: about 1,500 one-second samples, so a sample
    /// heard again while browsing starts at once, and a day of browsing packs does not fill the memory.
    /// </summary>
    internal static long KeptAudioBytes { get; set; } = 512L << 20;
    private readonly Stopwatch _sinceState = Stopwatch.StartNew();

    /// <summary>Main's id: its devices run once, on every lane and group summed.</summary>
    internal const string MainLane = "main";

    /// <summary>The live instance of a lane, group or Main device (id/device), for its editor window and parameter list.</summary>
    public LoadedPlugin? InstanceOf(string lane, string device) =>
        _instances.TryGetValue(Key(lane, device), out var i) ? i.Loaded : null;

    /// <summary>The curves the arrangement playing now has for a device.</summary>
    public IReadOnlyList<LiveCurveState> CurvesOf(string lane, string device) =>
        _mixer?.Prepared is { Curves: { Length: > 0 } all } ? [.. all.Where(c => c.Device == device && c.Owner == lane && !_letGo.Contains(c))] : [];

    /// <summary>The curves playing now that the arrangement being loaded does not have: they say nothing more (another array each time: a plug-in may ask on any thread).</summary>
    private volatile LiveCurveState[] _letGo = [];

    /// <summary>The song time heard now, or null while stopped.</summary>
    public double? Heard => _mixer is { IsPlaying: true } mixer ? mixer.Position(_delay.Now) : null;

    /// <summary>
    /// Called on the UI thread just before a live plug-in instance is disposed, so a window showing it closes
    /// first (its view detached while the plug-in still exists). <c>keepState</c>: the device lives on (the
    /// engine closed), so the window's state is the device's; false: the device is gone or holds another plug-in.
    /// </summary>
    public Action<Vst3Plugin, bool>? Releasing { get; set; }

    /// <summary>Lets an instance go: now, or as soon as nothing of a plug-in is under way (its window may have a menu open).</summary>
    private void Release(Instance i, bool keepState)
    {
        if (i.Loaded is not { } loaded) return;
        if (thread is null) Go(); else thread.WhenFree(Go);

        void Go()
        {
            try { Releasing?.Invoke(loaded.Plugin, keepState); }
            catch (Exception e) when (e is not OutOfMemoryException) { HostLog.Line($"closing the window of a released plug-in failed: {e.Message}"); }
            loaded.Dispose();
        }
    }

    // Instances no longer in the arrangement, kept until the audio thread cannot be using them: the callback that was
    // running as another arrangement came has to end.
    private readonly List<(long Epoch, LiveMixer Mixer, Instance Instance, bool KeepState)> _retiring = [];
    private System.Windows.Forms.Timer? _retireTimer;

    /// <summary>Instances the arrangement just swapped out: freed once no audio callback that could see them is running.</summary>
    private void RetireAfterSwap(LiveMixer mixer, IEnumerable<(Instance Instance, bool KeepState)> gone)
    {
        long epoch = mixer.Epoch;
        foreach (var (i, keep) in gone) _retiring.Add((epoch, mixer, i, keep));
        DrainRetired();
        if (_retiring.Count > 0 && _retireTimer is null)
        {
            _retireTimer = new System.Windows.Forms.Timer { Interval = 15 };
            _retireTimer.Tick += (_, _) => Once(ref _draining, () => { _draining = false; DrainRetired(); });
            _retireTimer.Start();
        }
    }

    /// <summary>
    /// Whether the audio thread can still reach what a swap at <paramref name="epoch"/> took out: only a callback
    /// that was already running then can, and it is over once a callback has ended since, or none is running now.
    /// </summary>
    internal static bool AudioPast(LiveMixer mixer, long epoch, LiveMixer? current) =>
        !ReferenceEquals(mixer, current) || mixer.Epoch > epoch || !mixer.InCallback;

    private void DrainRetired()
    {
        for (int k = _retiring.Count - 1; k >= 0; k--)
        {
            var r = _retiring[k];
            if (!AudioPast(r.Mixer, r.Epoch, _mixer)) continue;
            _retiring.RemoveAt(k);
            Release(r.Instance, r.KeepState);
        }
        if (_retiring.Count == 0 && _retireTimer is not null) { _retireTimer.Dispose(); _retireTimer = null; }
    }

    /// <summary>A timer's work, among the requests and not in the middle of one: a plug-in that lets messages in lets the timers in too.</summary>
    /// <param name="asked">It waits already.</param>
    private void Once(ref bool asked, Action work)
    {
        if (asked || thread is null) return;
        asked = true;
        thread.Post(work, Touches.Changes);
    }

    private bool _draining, _checking;

    /// <summary>
    /// A live instance has other settings, changed on it (in its window, or a value the app set): they are its own from here on, and an
    /// arrangement made before the app had them does not put it back. Returns when (<see cref="DeviceSettings.At"/>).
    /// </summary>
    /// <param name="plugin">The instance: by now another one may be in its place.</param>
    public long Adopt(string lane, string device, Vst3Plugin plugin, string state)
    {
        if (!_instances.TryGetValue(Key(lane, device), out var one) || !ReferenceEquals(one.Loaded?.Plugin, plugin)) return 0;
        one.AppliedState = state;
        foreach (uint id in one.Automated)
        {
            if (ValueOf(plugin, id) is not { } value) continue;
            // Without a window it does not show what its curve gave it, only what the app set on it since.
            if (!plugin.Watched && one.Saved.TryGetValue(id, out double before) && before == value
                && CurvesOf(lane, device).FirstOrDefault(c => c.Id == id)?.Now is { } now && !double.IsNaN(now)) value = now;
            one.Saved[id] = value;
        }
        // The computer's own clock: it goes on when this process does not.
        return one.Adopted = Stopwatch.GetTimestamp();
    }

    private static double? ValueOf(Vst3Plugin plugin, uint id) => plugin.Parameters.TryGetById(id, out var p) && p is not null ? p.NormalizedValue : null;

    /// <summary>
    /// A knob of a plug-in with an open window goes back to a value, as its curve is gone. False: a hand turned it since, and it stays there.
    /// </summary>
    public Func<Vst3Plugin, uint, double, bool>? Returns { get; set; }

    /// <summary>The settings a live instance has, as the app has them (null: there is none).</summary>
    public string? StateOf(string lane, string device) => _instances.TryGetValue(Key(lane, device), out var one) ? one.AppliedState : null;

    /// <summary>What an arrangement brings a plug-in in use: nothing new, the settings it has written another way, or others.</summary>
    internal enum Brought { Nothing, SameSettings, Others }

    /// <param name="has">Its settings, and <paramref name="adopted"/> since when it has them by itself (0: it was given them).</param>
    /// <param name="given">The arrangement's, made when the app had what was told until <paramref name="known"/>.</param>
    internal static Brought What(string has, long adopted, string given, long known) =>
        // Those changed on it later than that stay: the next arrangement has them.
        has == given || adopted > known ? Brought.Nothing : PluginState.Same(has, given) ? Brought.SameSettings : Brought.Others;

    /// <summary>A live plug-in was given saved settings (an undo, another arrangement).</summary>
    public Action<Vst3Plugin, string>? Given { get; set; }

    /// <summary>The playhead was put somewhere while nothing plays (from the pipe thread).</summary>
    public object? RestAt(double seconds) { _mixer?.RestAt(seconds); return null; }

    /// <summary>
    /// What was changed on a live plug-in (by hand, or by its curves at the playhead) gets into its processor, so its window
    /// shows it and a state saved next has it. The audio thread does that with its next block (<paramref name="wait"/>: until it
    /// has); while the output is let go, some time after the song stopped, nobody runs the plug-in, and it is done here. UI thread.
    /// </summary>
    public void Settle(Vst3Plugin plugin, bool wait = false)
    {
        if (_mixer is not { } mixer) return;
        if (_output is null)
        {
            if (_instances.Values.FirstOrDefault(i => ReferenceEquals(i.Device.Plugin, plugin)) is { } instance) mixer.Settle(instance.Device);
            return;
        }
        if (!wait) return;
        var waited = Stopwatch.StartNew();
        while (plugin.HasQueuedValues && waited.ElapsedMilliseconds < 100) Thread.Sleep(1);
        // The callback that took them ends, and as many more as a plug-in may need to have them in its state.
        long epoch = mixer.Epoch;
        while (mixer.Epoch < epoch + HostOptions.TakeBlocks && waited.ElapsedMilliseconds < 200) Thread.Sleep(1);
    }

    /// <summary>The same without waiting: what this returns is asked until it says so.</summary>
    public Func<bool> Settling(Vst3Plugin plugin)
    {
        var waited = Stopwatch.StartNew();
        (LiveMixer Mixer, long Epoch)? taken = null;
        return () =>
        {
            if (_mixer is not { } mixer || waited.ElapsedMilliseconds > 1000) return true;
            if (_output is null) { Settle(plugin); return true; }
            if (plugin.HasQueuedValues) return false;
            if (taken is { } from && from.Mixer == mixer) return mixer.Epoch >= from.Epoch + HostOptions.TakeBlocks;
            taken = (mixer, mixer.Epoch);
            return false;
        };
    }

    private static string Key(string lane, string device) => $"{lane}/{device}";

    public LiveOpenResult Open(LiveOutput choice)
    {
        if (_mixer is not null && choice == _outputChoice && (choice.Driver == "offline" || _output?.PlaybackState == PlaybackState.Playing))
            return new(_mixer.Rate, _delay.Frames, _outputName);
        // The audio callback allocates nothing in its steady state; the collector stays out of its way.
        GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
        _error = null;
        if (choice.Driver == "offline")
        {
            Close();
            int at = choice.SampleRate > 0 ? choice.SampleRate : 48000;
            _mixer = new LiveMixer(at) { Offline = true };
            _delay = OutputDelay.None;
            _outputName = "offline";
            _outputChoice = choice;
            return new(at, 0, _outputName);
        }
        ReleaseOutput();
        int rate, wasapiMs = 0;
        IWavePlayer player;
        if (choice.Driver == "asio")
        {
            var names = AsioOut.GetDriverNames();
            if (names.Length == 0) throw new InvalidOperationException("No ASIO driver is installed.");
            string name = names.FirstOrDefault(n => n == choice.Device) ?? names[0];
            ClosePanel();
            var asio = AsioDevice.Open(name);
            // No rate chosen: the driver's own stays as its panel has it.
            int own = (int)asio.CurrentSampleRate;
            rate = choice.SampleRate > 0 && asio.IsSampleRateSupported(choice.SampleRate) ? choice.SampleRate
                 : own > 0 && asio.IsSampleRateSupported(own) ? own
                 : asio.IsSampleRateSupported(48000) ? 48000 : 44100;
            _preferredAtOpen = asio.Capabilities.BufferPreferredSize;
            if (_overrideFor != choice) { _bufferOverride = null; _overrideFor = choice; }
            _askedBuffer = choice.BufferFrames;
            player = new AsioPlayer(asio, BufferFor(asio, _bufferOverride ?? choice.BufferFrames));
            _outputName = $"ASIO: {name}";
        }
        else
        {
            using var devices = new MMDeviceEnumerator();
            var device = string.IsNullOrEmpty(choice.Device) ? devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
                : devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).FirstOrDefault(d => d.FriendlyName == choice.Device)
                  ?? devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            bool exclusive = choice.Driver == "wasapi-exclusive";
            using (var client = device.CreateAudioClient()) rate = exclusive ? ExclusiveRate(client, choice.SampleRate) : client.MixFormat.SampleRate;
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
        // Without this the watchdog could take the time the output was let go for a device that died, and reopen it at once.
        _mixer.Reopened();
        var asked = new OutputSource(_mixer);
        player.Init(asked);
        // WASAPI: until it is measured, what it was opened with.
        _clock = player is WasapiPlayer wasapi ? new OutputClock(rate, () => (wasapi.GetPosition() / (double)wasapi.OutputWaveFormat.AverageBytesPerSecond, Stopwatch.GetTimestamp()), () => asked.Last) : null;
        SetDelay(player is AsioPlayer a ? AsioDelay(a, rate) : _measured is { } m && m.Choice == choice && m.Name == _outputName && m.Rate == rate ? m.Frames : OutputDelay.Opened((player as WasapiPlayer)?.LatencyMilliseconds ?? 0, wasapiMs, rate));
        _output = player;
        _output.PlaybackStopped += (_, e) => { if (ReferenceEquals(player, _output) && e.Exception is not null) _error = e.Exception.Message; };
        if (player is AsioPlayer asioPlayer)
        {
            asioPlayer.ResetRequested += () => Trouble(player, "the ASIO driver asked for a reset", byDriver: true);
            asioPlayer.StoppedByDriver += () => Trouble(player, "the ASIO driver stopped");
            asioPlayer.Device.LatenciesChanged += (_, _) => thread?.Post(() => { if (ReferenceEquals(player, _output)) SetDelay(AsioDelay(asioPlayer, rate)); }, Touches.Nothing);
        }
        _openedAt = Stopwatch.GetTimestamp();
        _output.Play();
        _outputChoice = choice;
        _watchdog ??= StartWatchdog();
        return new(rate, _delay.Frames, _outputName);
    }

    /// <summary>Another delay. While the song plays the playhead gets there without going back.</summary>
    private void SetDelay(int frames) => _delay = _delay.To(frames, _mixer!.Rate, _mixer.IsPlaying, Stopwatch.GetTimestamp());

    private static int AsioDelay(AsioPlayer player, int rate) => OutputDelay.Asio(player.LatencyFrames, player.Device.FramesPerBuffer, rate);

    /// <summary>One more look at the clock of the open output, until its delay is known.</summary>
    private void Measure()
    {
        if (_clock is not { } clock || _output is null || _mixer is null) return;
        try { clock.Look(); }
        catch (Exception e) when (e is not OutOfMemoryException) { HostLog.Line($"the output's clock could not be read: {e.Message}"); _clock = null; return; }
        // A playhead that rests stays where it is: it is taken once the song plays.
        if (!clock.Done || !_mixer.IsPlaying) return;
        _clock = null;
        if (clock.Delay is not { } frames) return;
        SetDelay(frames);
        if (_outputChoice is { } choice) _measured = (choice, _outputName, _mixer.Rate, frames);
    }

    /// <summary>A rate the device takes alone: the chosen one (0: none is), else 48 kHz when it does; some take only 44.1 or 96.</summary>
    private static int ExclusiveRate(AudioClient client, int chosen)
    {
        int own = client.MixFormat.SampleRate;
        foreach (int rate in RatesToTry(chosen, own))
            foreach (var format in (WaveFormat[])[WaveFormat.CreateIeeeFloatWaveFormat(rate, 2), new WaveFormatExtensible(rate, 32, 2), new WaveFormatExtensible(rate, 24, 2),
                                                  new WaveFormatExtensible(rate, 16, 2), new WaveFormat(rate, 24, 2), new WaveFormat(rate, 16, 2)])
                try { if (client.IsFormatSupported(AudioClientShareMode.Exclusive, format)) return rate; }
                catch (System.Runtime.InteropServices.COMException) { /* not this one */ }
        return own;
    }

    internal static IEnumerable<int> RatesToTry(int chosen, int own) => new[] { chosen, 48000, own, 44100, 96000, 88200, 192000, 176400 }.Where(r => r > 0).Distinct();

    private System.Windows.Forms.Timer StartWatchdog()
    {
        var timer = new System.Windows.Forms.Timer { Interval = 250 };
        timer.Tick += (_, _) => { Measure(); if (Silent() is not null) Once(ref _checking, () => { _checking = false; if (Silent() is { } silent) Recover("the audio callbacks stopped for " + silent.ToString("0.0") + " s"); }); };
        timer.Start();
        return timer;
    }

    /// <summary>For how long the output has asked for nothing, if that is too long (s).</summary>
    private double? Silent()
    {
        if (_output is null || _mixer is null || _recovering || _outputChoice is null) return null;
        // It waits for a plug-in, and would not stop before that is through: HangWatch sees to that one.
        if (_mixer.InCallback && Trail.Record.InPlayback.Plugin >= 0) return null;
        long last = _mixer.LastReadTimestamp, now = Stopwatch.GetTimestamp();
        double silent = Stopwatch.GetElapsedTime(last != 0 ? last : _openedAt, now).TotalSeconds;
        return silent > (last != 0 ? 1.0 : 2.5) ? silent : null;
    }

    /// <summary>A driver event from its own thread: handled on the host's UI thread, and only for the output that is open now.</summary>
    private void Trouble(IWavePlayer player, string why, bool byDriver = false) => thread?.Post(() => { if (ReferenceEquals(player, _output)) Recover(why, byDriver); }, Touches.Changes);

    /// <summary>The driver's preferred buffer when the output was opened: another one now means its panel was used.</summary>
    private int _preferredAtOpen;

    /// <summary>Told the output as it is now chosen, when the driver's panel changed it (the app saves it as the setting).</summary>
    public static Action<LiveOutput>? OutputChanged { get; set; }

    /// <summary>
    /// The choice, with what was changed in the ASIO driver's own panel since the output opened: that is what the user
    /// asked for last. Without this, the reset the driver asks for after such a change put the old values straight back.
    /// </summary>
    private LiveOutput FromPanel(LiveOutput choice)
    {
        if (choice.Driver != "asio" || _mixer is null) return choice;
        try
        {
            using var asio = AsioDevice.Open(AsioOut.GetDriverNames().FirstOrDefault(n => n == choice.Device) ?? AsioOut.GetDriverNames()[0]);
            return OutputRecovery.Follow(choice, _mixer.Rate, _preferredAtOpen, (int)asio.CurrentSampleRate, asio.Capabilities.BufferPreferredSize);
        }
        catch (Exception e) when (e is not OutOfMemoryException) { return choice; }
    }

    /// <summary>
    /// Reopens the output after trouble: the same driver and buffer first, the driver's preferred buffer when the asked one
    /// keeps resetting, and gives up (with a message) after a few tries rather than looping. The transport keeps its place.
    /// </summary>
    private void Recover(string why, bool byDriver = false)
    {
        if (_recovering || _output is null || _outputChoice is not { } choice || _mixer is null) return;
        _recovering = true;
        try
        {
            long now = Stopwatch.GetTimestamp();
            _troubles.RemoveAll(t => Stopwatch.GetElapsedTime(t, now).TotalSeconds > 10);
            _troubles.Add(now);
            var old = _output;
            _output = null;
            _outputChoice = null;
            try { old.Stop(); } catch (Exception) { /* already stopped */ }
            try { old.Dispose(); } catch (Exception) { /* a driver that is gone */ }
            if (byDriver && FromPanel(choice) is var changed && changed != choice)
            {
                choice = changed;
                _bufferOverride = null;
                _askedBuffer = choice.BufferFrames;
                OutputChanged?.Invoke(choice);
            }
            var plan = OutputRecovery.Decide(_troubles.Count, choice.Driver == "asio", _askedBuffer, choice.Driver == "asio" && _bufferOverride is null ? PreferredBuffer(choice) : 0, _bufferOverride is not null);
            if (plan.Action == OutputRecovery.Step.GiveUp)
            {
                Say($"Audio output stopped: {why}. Press Play to try again.");
                _mixer.Stop();
                return;
            }
            string? fallback = null;
            if (plan.Action == OutputRecovery.Step.UsePreferredBuffer) { _bufferOverride = plan.Buffer; fallback = $"ASIO driver asked for a reset at {_askedBuffer}; using {plan.Buffer}"; }
            try
            {
                Open(choice);
                Say(fallback ?? (_troubles.Count == 1 ? $"Audio output reopened ({why})." : $"Audio output reopened again ({why})."));
            }
            catch (Exception e)
            {
                Say($"Audio output could not be reopened: {e.Message}");
                _mixer?.Stop();
            }
        }
        finally { _recovering = false; }
    }

    private int PreferredBuffer(LiveOutput choice)
    {
        try
        {
            using var asio = AsioDevice.Open(AsioOut.GetDriverNames().FirstOrDefault(n => n == choice.Device) ?? AsioOut.GetDriverNames()[0]);
            return asio.Capabilities.BufferPreferredSize;
        }
        catch (Exception) { return 0; }
    }

    private void Say(string message) => _notice = new Notice(message, DateTime.UtcNow);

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
    public global::AHS.Plugins.AsioInfo AsioInfo(string driver)
    {
        // The open device answers with what it knew when it was opened. While nothing plays it is let go and the driver asked afresh
        // (its panel may have changed since); the next Play opens it again.
        if (!Playing) ReleaseOutput();
        ClosePanel();
        AsioDevice? own = (_output as AsioPlayer)?.Device;
        bool borrowed = own is null || own.DriverName != driver;
        var asio = borrowed ? AsioDevice.Open(driver) : own!;
        try
        {
            var c = asio.Capabilities;
            int[] rates = [.. new[] { 44100, 48000, 88200, 96000, 176400, 192000 }.Where(asio.IsSampleRateSupported)];
            return new global::AHS.Plugins.AsioInfo(driver, rates, (int)asio.CurrentSampleRate, c.BufferMinSize, c.BufferMaxSize, c.BufferPreferredSize, c.BufferGranularity);
        }
        finally { if (borrowed) asio.Dispose(); }
    }

    /// <summary>The driver's own control panel (its buffer size, clock and routing live there).</summary>
    public object AsioPanel(string driver)
    {
        AsioDevice? own = (_output as AsioPlayer)?.Device;
        if (own is not null && own.DriverName == driver) { own.ShowControlPanel(); return new { shown = true }; }
        ClosePanel();
        // Kept open: many drivers' panels are windows of their own that go when the driver is closed.
        _panel = AsioDevice.Open(driver);
        _panel.ShowControlPanel();
        return new { shown = true };
    }

    /// <summary>A driver opened only for its panel, until another ASIO call needs the driver.</summary>
    private AsioDevice? _panel;

    private void ClosePanel()
    {
        var panel = _panel;
        _panel = null;
        try { panel?.Dispose(); } catch (Exception e) when (e is not OutOfMemoryException) { HostLog.Line($"closing the ASIO panel's driver failed: {e.Message}"); }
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
        // Silent now: the collector works as usual again, and what the last edits left is handed back while nobody listens.
        GCSettings.LatencyMode = GCLatencyMode.Interactive;
        GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
        return null;
    }

    /// <summary>Told how far a bounce is (0..1), every few thousand frames.</summary>
    public static Action<double>? Progress { get; set; }

    /// <summary>Asked while an arrangement loads (between two lanes) and at every block of a bounce: true stops it.</summary>
    public Func<bool>? Stopped { get; set; }

    private void ThrowIfStopped()
    {
        if (Stopped?.Invoke() == true) throw new OperationCanceledException("Stopped.");
    }

    /// <summary>The rate it runs at (0: it was not opened yet).</summary>
    public int Rate => _mixer?.Rate ?? 0;
    public bool Playing => _mixer?.IsPlaying == true;

    public void Close()
    {
        _watchdog?.Dispose(); _watchdog = null;
        ClosePanel();
        ReleaseOutput();
        var mixer = _mixer;
        _mixer = null;
        _outputChoice = null;
        // The output is stopped; a callback that was already running finishes before any plug-in goes.
        if (mixer is not null)
        {
            var waited = Stopwatch.StartNew();
            while (mixer.InCallback && waited.ElapsedMilliseconds < 2000) Thread.Sleep(1);
        }
        _retireTimer?.Dispose(); _retireTimer = null;
        List<(Instance Instance, bool KeepState)> gone = [.. _retiring.Select(r => (r.Instance, r.KeepState)), .. _instances.Values.Select(i => (i, true))];
        _retiring.Clear();
        _instances.Clear();
        _last = null;
        _hits = null;
        foreach (var (i, keep) in gone) Release(i, keep);
    }

    private LiveMixer Mixer => _mixer ?? throw new InvalidOperationException("The live output is not open.");

    /// <summary>For the probe: the mixer the audio callback runs.</summary>
    internal LiveMixer MixerForProbe => Mixer;

    /// <summary>How live instances present themselves to the plug-in; the probe sets it to compare variants.</summary>
    internal static Func<bool, Vst3PluginOptions>? OptionsOverride { get; set; }

    /// <summary>A device on a real output runs in real time; the offline engine (a bounce or an export render) says so.</summary>
    private Vst3PluginOptions PluginOptions() =>
        OptionsOverride?.Invoke(_outputChoice?.Driver == "offline") ?? (_outputChoice?.Driver == "offline" ? HostOptions.Offline : HostOptions.Live);

    /// <summary>
    /// Prepares an arrangement and hands it to the audio thread. Devices whose plug-in is unchanged
    /// keep their live instance (a changed state is loaded into it); new ones are created at the
    /// engine's rate; ones no longer used are let go once the audio thread is past them.
    /// </summary>
    private LiveArrangement? _last;
    private int _revision;

    /// <param name="strict">A plug-in that fails is an error (a render), not left out (playback).</param>
    public object? Load(LiveArrangement a, bool strict = false)
    {
        var unchanged = (a.KeepLanes ?? []).ToHashSet(StringComparer.Ordinal);
        a = ArrangementDelta.Resolve(_last, _revision, a);
        return LoadResolved(a, unchanged, strict: strict);
    }

    /// <summary>The devices of the arrangement loaded last that failed, by key: they are not tried again until the app sends another one with them.</summary>
    private Dictionary<string, LeftOut> _leftOut = [];

    /// <summary>
    /// An arrangement that is being loaded. What it makes and changes is noted here, and the engine keeps what it has until the audio
    /// thread is given the new one. When that fails or is stopped, all of it is undone (<see cref="Undo"/>).
    /// </summary>
    private sealed class Loading(LiveArrangement a, int rate, bool strict, Dictionary<string, LeftOut> leftOut)
    {
        public int Rate => rate;
        /// <summary>A plug-in that fails ends the load.</summary>
        public bool Strict => strict;
        public Dictionary<string, LeftOut> LeftOut => leftOut;
        /// <summary>What it has of the settings told to the app.</summary>
        public long Known => a.Settings;
        public Dictionary<string, HashSet<uint>> Automated { get; } = LiveEngine.Automated(a);
        /// <summary>Its instances by key, those that go on and those made for it, and how it has each of them.</summary>
        public Dictionary<string, Instance> Has { get; } = [];
        public Dictionary<string, LiveChainDevice> Devices { get; } = [];
        /// <summary>The same for <see cref="Instance.Saved"/>.</summary>
        public Dictionary<string, Dictionary<uint, double>> Saved { get; } = [];
        public List<Instance> Made { get; } = [];
        /// <summary>Other settings for instances that go on: given once everything else is there, as they are heard at once.</summary>
        public List<(string Lane, LiveDevice Device, Action Give)> Gives { get; } = [];
        /// <summary>The plug-ins it put to a saved state.</summary>
        public HashSet<Vst3Plugin> Reloaded { get; } = [];
        /// <summary>What puts back what was changed on instances in use, the last first.</summary>
        public Stack<Action> Back { get; } = [];
    }

    /// <summary>Makes a device's live instance, or finds the one that goes on. None when its plug-in is not there, or failed (<see cref="_leftOut"/>).</summary>
    private void Device(Loading load, string lane, LiveDevice d)
    {
        if (Installed(d) && !load.LeftOut.ContainsKey(Key(lane, d.Id))) OrWithout(load, lane, d, () => Live(load, lane, d));
    }

    /// <summary>Does this for a device. Playback goes without one whose plug-in fails.</summary>
    private static void OrWithout(Loading load, string lane, LiveDevice d, Action work)
    {
        try { work(); }
        catch (Exception e) when (!load.Strict && e is not OutOfMemoryException)
        {
            string key = Key(lane, d.Id);
            load.Has.Remove(key);
            load.Devices.Remove(key);
            load.LeftOut[key] = new(lane, d.Id, e is PluginFailedException failed ? failed.What : $"could not be loaded: {e.Message}");
            HostLog.Line($"left out: {e.Message}");
        }
    }

    /// <summary>The load came to nothing: what plays has its settings again, and what was made for the load goes.</summary>
    private void Undo(Loading load)
    {
        while (load.Back.TryPop(out var back))
            try { back(); }
            catch (Exception e) when (e is not OutOfMemoryException) { HostLog.Line($"not put back after a load that failed: {e.Message}"); }
        foreach (var made in load.Made)
            try { Release(made, keepState: false); }
            catch (Exception e) when (e is not OutOfMemoryException) { HostLog.Line($"letting go of a plug-in after a load that failed: {e.Message}"); }
    }

    /// <summary>The curves playing now say their values again on a device that lost them.</summary>
    private void CurvesAgain(LiveChainDevice device)
    {
        foreach (var c in _mixer?.Prepared?.Curves ?? [])
            if (device.Plugin is { } plugin && ReferenceEquals(c.Plugin, plugin) || device.Native is { } native && ReferenceEquals(c.Native, native)) { c.Again(); c.Shown = double.NaN; }
    }

    /// <summary>
    /// A plug-in's latency changed while it is loaded (oversampling or a linear-phase mode switched in its window):
    /// the arrangement is lined up again, once however many ask at once, or that lane played early or late until the next edit.
    /// </summary>
    private void LatencyChanged() => thread?.Post(() =>
    {
        if (_mixer is null || _last is not { } last || Latencies() == _alignedFor) return;
        try { LoadResolved(last, last.Lanes.GroupBy(l => l.Id).Where(g => g.Count() == 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal), sameRevision: true); }
        catch (Exception e) when (e is not OutOfMemoryException) { HostLog.Line($"lining up after a latency change failed: {e.Message}"); }
    }, Touches.Changes);

    /// <summary>Every live device's latency, as one text: what the last load lined up.</summary>
    private string _alignedFor = "";
    private string Latencies() => string.Join('|', _instances.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value.Device.Latency}"));

    /// <summary>The hits of the arrangement loaded last, by lane.</summary>
    private LaneHits? _hits;

    /// <param name="unchanged">The lanes that are as the last arrangement had them (their devices, notes and hits).</param>
    private object? LoadResolved(LiveArrangement a, IReadOnlySet<string> unchanged, bool sameRevision = false, bool strict = false)
    {
        var mixer = Mixer;
        // Only the app's next arrangement tries those that failed again.
        var load = new Loading(a, mixer.Rate, strict, sameRevision ? new(_leftOut) : []);
        var laneHits = new LaneHits(a, mixer.Rate, unchanged, _hits);
        LivePrepared prepared;
        try
        {
            prepared = Prepare(load, a, laneHits, mixer.Prepared);
            mixer.Load(prepared);
        }
        catch
        {
            Undo(load);
            throw;
        }
        // It is in: from here on the engine has what the arrangement has.
        _letGo = [];
        var kept = load.Has.Values.ToHashSet();
        var gone = _instances.Values.Concat(load.Made).Where(i => !kept.Contains(i)).Distinct().ToList();
        _instances.Clear();
        foreach (var (key, instance) in load.Has)
        {
            instance.Device = load.Devices[key];
            instance.Automated = load.Automated.GetValueOrDefault(key) ?? [];
            instance.Saved = load.Saved.GetValueOrDefault(key) ?? [];
            _instances[key] = instance;
        }
        _leftOut = load.LeftOut;
        _last = a;
        _hits = laneHits;
        _alignedFor = Latencies();
        int revision = sameRevision ? _revision : ++_revision;
        // Long files this arrangement does not play (a song or stems from before a mode or stem change)
        // leave the cache: the arrangement before keeps its own until the audio thread lets it go.
        var playing = new HashSet<string>(a.Stems.Select(s => s.Path).Append(a.Song ?? "").Concat(a.Lanes.Select(l => l.Audio ?? "")).Concat(a.Hits.Select(h => h.Sample ?? "")).Concat((a.Fill?.Sounds ?? []).Select(s => s.Sample)), StringComparer.OrdinalIgnoreCase);
        lock (AudioLock)
        {
            foreach (var stale in _audio.Where(kv => !playing.Contains(kv.Key) && kv.Value.Data[0].Length > mixer.Rate * 5).Select(kv => kv.Key).ToList())
                Forget(stale);
            _playingFiles = playing;
            Trim(playing);
        }
        // Instances no longer in any lane go once the audio thread has moved to the new arrangement.
        RetireAfterSwap(mixer, gone.Select(i => (i, false)));
        return new { maxLatency = prepared.MaxLatency, hits = prepared.Hits.Length, lanes = prepared.Lanes.Length, instances = _instances.Count, revision, leftOut = _leftOut.Values.ToList() };
    }

    /// <summary>
    /// The arrangement for the audio thread: its plug-ins first, then its sounds, and only then other settings for the plug-ins that go on.
    /// Whatever fails or stops it before that was not heard.
    /// </summary>
    /// <param name="before">The one that plays now.</param>
    private LivePrepared Prepare(Loading load, LiveArrangement a, LaneHits laneHits, LivePrepared? before)
    {
        // Within one load a file is checked on disk once (an arrangement names the same few samples for thousands of hits).
        // Local to this load: previews on the pipe thread never see it.
        var seen = new Dictionary<string, float[][]>(StringComparer.OrdinalIgnoreCase);
        float[][] Audio(string path)
        {
            if (seen.TryGetValue(path, out var known)) return known;
            var data = AudioChecked(path);
            seen[path] = data;
            return data;
        }
        int rate = load.Rate;
        void Make(string owner, IEnumerable<LiveDevice> devices) { foreach (var d in devices) Device(load, owner, d); }
        foreach (var group in a.Groups ?? []) Make(group.Id, group.Devices);
        Make(MainLane, a.Main?.Devices ?? []);
        foreach (var lane in a.Lanes)
        {
            ThrowIfStopped();
            Make(lane.Id, lane.Devices);
            if (lane.Instrument is { } instrument) Device(load, lane.Id, instrument);
        }
        var frozen = a.Lanes.Select(l => l.Audio is { } path && File.Exists(path) ? Audio(path) : null).ToList();
        var hits = laneHits.All(path => seen.ContainsKey(path) || File.Exists(path) ? Audio(path) : null);
        var song = a.Song is { } played && File.Exists(played) ? Audio(played) : null;
        var stems = a.Stems.Where(s => File.Exists(s.Path)).Select(s => (s.Name, Audio(s.Path))).ToArray();
        LiveFillSource[] fills = [.. (a.Fill?.Sounds ?? []).Select(s => new LiveFillSource(File.Exists(s.Sample) ? Audio(s.Sample) : [[], []], s.Start, s.FadeIn))];
        ThrowIfStopped();
        LetGo(load, before);
        foreach (var (lane, device, give) in load.Gives) OrWithout(load, lane, device, give);
        PutBack(load);
        foreach (var (key, ids) in load.Automated)
        {
            if (!load.Has.TryGetValue(key, out var instance) || instance.Loaded is not { } loaded) continue;
            using var reading = Trail.Record.In(HostStep.Values, loaded.Number);
            var saved = load.Saved[key] = [];
            foreach (uint id in ids)
                if (instance.Saved.TryGetValue(id, out double known) && !load.Reloaded.Contains(loaded.Plugin)) saved[id] = known;
                else if (ValueOf(loaded.Plugin, id) is { } value) saved[id] = value;
        }

        var lanes = new List<LiveLaneState>();
        LiveChainDevice[] Chain(string owner, IEnumerable<LiveDevice> devices) => [.. devices.Select(d => load.Devices.GetValueOrDefault(Key(owner, d.Id))).OfType<LiveChainDevice>()];
        var groups = (a.Groups ?? []).Select(grp => new LiveGroupState
        {
            Id = grp.Id,
            Devices = Chain(grp.Id, grp.Devices),
            L = new float[LiveMixer.Chunk], R = new float[LiveMixer.Chunk],
        }).ToList();
        var main = new LiveGroupState
        {
            Id = MainLane,
            Devices = Chain(MainLane, a.Main?.Devices ?? []),
        };
        foreach (var (lane, sound) in a.Lanes.Zip(frozen))
        {
            var devices = Chain(lane.Id, lane.Devices);
            var instrument = lane.Instrument is { } i ? load.Devices.GetValueOrDefault(Key(lane.Id, i.Id)) : null;
            lanes.Add(new LiveLaneState
            {
                Id = lane.Id, Devices = devices, Instrument = instrument, Note = lane.Note,
                NoteFrames = Math.Max(1, (int)(lane.NoteSeconds * rate)),
                L = new float[LiveMixer.Chunk], R = new float[LiveMixer.Chunk],
                Group = lane.Group is { } gid ? groups.FindIndex(x => x.Id == gid) : -1,
                Source = sound, Level = lane.Level,
            });
        }
        // Delay compensation: every path is lined up with the slowest. A lane in a bus group meets its
        // group's other lanes first (they are summed), then the bus's own devices add their latency.
        int PathOf(LiveLaneState l) => l.Group >= 0 && groups[l.Group].Bus ? -1 : l.Latency;
        var memberMax = groups.Select((grp, gi) => lanes.Where(l => l.Group == gi).Select(l => l.Latency).DefaultIfEmpty(0).Max()).ToList();
        // Main's devices come after the summed paths: everything before them is lined up with the slowest path,
        // and the song, stems and click wait for the paths and Main's latency together.
        int pathMax = Math.Max(lanes.Where(l => PathOf(l) >= 0).Select(PathOf).DefaultIfEmpty(0).Max(),
                               groups.Select((grp, gi) => grp.Bus ? memberMax[gi] + grp.Latency : 0).DefaultIfEmpty(0).Max());
        int maxLatency = pathMax + main.Latency;
        // An edit while playing: each lane and group goes on with the level, pan and delay line it had (a fresh,
        // empty delay line cut what was in it, and the level and pan jumped back to their start values).
        foreach (var lane in lanes)
        {
            lane.Delay = (PathOf(lane) < 0 ? memberMax[lane.Group] : pathMax) - lane.Latency;
            lane.Carry = Carried(before?.Lanes.FirstOrDefault(x => x.Id == lane.Id) is { } old ? (old.Carry, old.Delay) : null, lane.Delay);
        }
        for (int gi = 0; gi < groups.Count; gi++)
        {
            groups[gi].Delay = groups[gi].Bus ? pathMax - (memberMax[gi] + groups[gi].Latency) : 0;
            groups[gi].Carry = Carried(before?.Groups.FirstOrDefault(x => x.Id == groups[gi].Id) is { } old ? (old.Carry, old.Delay) : null, groups[gi].Delay);
        }
        // Each automated parameter with the latency before its device (its sound arrives that much later) and the hits it is heard on.
        var curves = new List<LiveCurveState>();
        var heard = new Dictionary<(float[][], int, int), int>();
        LiveCurveState.Sound SoundOf(LiveHitState h) => new(h.Frame, h.Frame + LengthOf(h, h.Lane >= 0 && h.Lane < lanes.Count ? lanes[h.Lane] : null, heard));
        void AddCurves(string owner, List<LiveCurve>? own, IReadOnlyList<LiveChainDevice> chain, int behind, Func<LiveHitState, bool> hears)
        {
            var sounds = new Lazy<LiveCurveState.Sound[]>(() => [.. hits.Where(hears).Select(SoundOf)]);
            foreach (var c in own ?? [])
            {
                int at = chain.ToList().FindIndex(d => d.Id == c.Device);
                if (at < 0) continue;
                curves.Add(new(owner, c, rate, () => sounds.Value, chain[at].Plugin is null ? 0 : (long)(LiveMixer.ParameterLead * rate))
                {
                    Plugin = chain[at].Plugin, Native = chain[at].Native, Behind = behind + chain.Take(at).Sum(d => d.Latency), Bypassed = chain[at].Bypass,
                });
            }
        }
        for (int l = 0; l < lanes.Count; l++)
        {
            int index = l;
            AddCurves(lanes[l].Id, a.Lanes[l].Curves, [.. lanes[l].Instrument is { } plays ? [plays] : Array.Empty<LiveChainDevice>(), .. lanes[l].Devices], 0, h => h.Lane == index);
        }
        for (int gi = 0; gi < groups.Count; gi++)
        {
            int index = gi;
            AddCurves(groups[gi].Id, a.Groups![gi].Curves, groups[gi].Devices, memberMax[gi], h => h.Lane >= 0 && h.Lane < lanes.Count && lanes[h.Lane].Group == index);
        }
        AddCurves(MainLane, a.Main?.Curves, main.Devices, pathMax, _ => true);
        foreach (var old in before?.Curves ?? [])
        {
            if (curves.Find(c => c.Id == old.Id && c.Device == old.Device && c.Owner == old.Owner) is not { } same) continue;
            // A knob in a hand stays the hand's (its window lets go of it).
            if (old.Held) same.Held = true;
            // A plug-in put back to a saved state lost its curves' values: they go out again.
            if (same.Plugin is null || !load.Reloaded.Contains(same.Plugin)) same.GoOnFrom(old);
        }
        int perBar = Math.Max(1, a.BeatsPerBar);
        return new LivePrepared
        {
            Rate = rate,
            Song = song,
            Stems = stems,
            Lanes = [.. lanes], Groups = [.. groups], Main = main, Hits = hits, Curves = [.. curves],
            Level = a.Level,
            Fill = a.Fill is { } fill ? new()
            {
                Sounds = fills, Which = fill.Which,
                Skin = fill.Skin, Level = fill.Level, UnderSynths = fill.UnderSynths,
                Normal = [.. lanes.Select((_, i) => fill.Normals.Contains(i))], Synth = [.. lanes.Select((_, i) => fill.Synths.Contains(i))],
                Frames = [.. fill.Times.Select(t => (long)Math.Round(t * rate))], Lanes = fill.Lanes, Levels = fill.Levels,
            } : null,
            Clicks = a.Beats.Select((t, i) => ((long)Math.Round(t * rate), i % perBar == 0)).ToArray(),
            SongSeconds = a.SongSeconds, MaxLatency = maxLatency, Tempo = LiveTempo.From(a.Beats, perBar),
        };
    }

    /// <summary>
    /// How long a hit is held, frames: a note until it is let go, a sample until all that comes is 30 dB under its peak (a long
    /// quiet end would keep every jump waiting).
    /// </summary>
    /// <param name="heard">The samples looked at before.</param>
    internal static long LengthOf(LiveHitState h, LiveLaneState? lane, Dictionary<(float[][], int, int), int> heard)
    {
        if (h.Data is not { } data) return lane is null or { Instrument: null, Source: null } ? 0 : h.NoteFrames > 0 ? h.NoteFrames : lane.Instrument is null ? 0 : lane.NoteFrames;
        if (!heard.TryGetValue((data, h.Start, h.End), out int length))
        {
            int start = Math.Max(0, h.Start), end = Math.Min(h.End, data[0].Length);
            float peak = 0;
            for (int i = start; i < end; i++) peak = Math.Max(peak, Math.Max(Math.Abs(data[0][i]), Math.Abs(data[1][i])));
            while (end > start && Math.Max(Math.Abs(data[0][end - 1]), Math.Abs(data[1][end - 1])) <= peak * 0.0316f) end--;
            heard[(data, h.Start, h.End)] = length = Math.Max(0, end - start);
        }
        return (long)(length / h.Step);
    }

    /// <summary>
    /// A parameter automated before and not any more would keep its last automated value (the instance lives on between loads):
    /// the device's saved state is loaded again to put it back. While its window is open only that knob goes back: others
    /// turned there are not in the saved state yet.
    /// </summary>
    private void PutBack(Loading load)
    {
        foreach (var (key, instance) in load.Has)
        {
            if (instance.Loaded is not { } plugin || load.Reloaded.Contains(plugin.Plugin)) continue;
            var gone = instance.Automated.Except(load.Automated.GetValueOrDefault(key) ?? []).ToList();
            if (gone.Count == 0) continue;
            if (plugin.Plugin.Watched)
            {
                using var setting = Trail.Record.In(HostStep.Values, plugin.Number);
                foreach (uint id in gone)
                {
                    if (!instance.Saved.TryGetValue(id, out double value) || !plugin.Plugin.Parameters.TryGetById(id, out var knob) || knob is null) continue;
                    if (Returns?.Invoke(plugin.Plugin, id, value) == false) continue;
                    knob.NormalizedValue = value;
                }
                continue;
            }
            string back = instance.AppliedState.Length > 0 ? instance.AppliedState : instance.Initial ?? "";
            if (back.Length == 0) continue;
            load.Back.Push(() => CurvesAgain(instance.Device));
            try
            {
                plugin.LoadState(back);
                load.Reloaded.Add(plugin.Plugin);
            }
            catch (PluginFailedException e) when (!load.Strict) { HostLog.Line($"a knob stays where its automation left it: {e.Message}"); }
        }
    }

    /// <summary>
    /// Curves this load takes from a device that goes on say nothing more, before the device gets its settings: the arrangement that has
    /// them plays until this one is in, however long other plug-ins take, and their values would come after the ones put back.
    /// </summary>
    private void LetGo(Loading load, LivePrepared? before)
    {
        var gone = (before?.Curves ?? []).Where(c => Key(c.Owner, c.Device) is var key && load.Has.TryGetValue(key, out var instance) && ReferenceEquals(instance, _instances.GetValueOrDefault(key))
            && load.Automated.GetValueOrDefault(key)?.Contains(c.Id) != true).ToArray();
        if (gone.Length == 0) return;
        // The first to be pushed, so the last to be undone: the devices have their settings again by then.
        var was = gone.Select(c => (Curve: c, c.Held, Quiet: double.IsNaN(c.Now))).ToList();
        load.Back.Push(() =>
        {
            _letGo = [];
            foreach (var (curve, held, quiet) in was)
            {
                curve.Held = held;
                // One that a hand had turned off stays so.
                if (!held && !quiet) curve.Again();
                curve.Shown = double.NaN;
            }
        });
        _letGo = gone;
        foreach (var curve in gone) curve.Held = true;
        // The callback that runs now may have taken their values already: it brings them to the devices first.
        if (_mixer is not { } mixer) return;
        long epoch = mixer.Epoch;
        var waited = Stopwatch.StartNew();
        while (!AudioPast(mixer, epoch, _mixer) && waited.ElapsedMilliseconds < 100) Thread.Sleep(1);
    }

    /// <summary>The parameters the arrangement automates, by instance.</summary>
    private static Dictionary<string, HashSet<uint>> Automated(LiveArrangement a) =>
        a.Lanes.Select(l => (l.Id, l.Curves)).Concat((a.Groups ?? []).Select(g => (g.Id, g.Curves))).Append((MainLane, a.Main?.Curves))
            .SelectMany(o => (o.Item2 ?? []).Select(c => (Key: Key(o.Item1, c.Device), c.Parameter)))
            .GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.Select(x => x.Parameter).ToHashSet());

    private static bool Installed(LiveDevice d) => d.Path.StartsWith("native:", StringComparison.Ordinal) || PluginList.Installed.Has(d.Path);

    /// <summary>
    /// The carry for a lane or group of a new arrangement: the old one's itself when its delay is the same (shared:
    /// the delay line goes on), else one of the new length that takes over the old one's sound and glides.
    /// </summary>
    internal static LaneCarry Carried((LaneCarry Carry, int Delay)? old, int delay)
    {
        int length = Math.Max(1, delay) * 2;
        if (old is { } o && o.Delay == delay && o.Carry.DelayLine.Length == length) return o.Carry;
        return old is { } before ? before.Carry.Resized(before.Delay, delay) : new LaneCarry { DelayLine = new float[length] };
    }

    private void Live(Loading load, string lane, LiveDevice d)
    {
        string key = Key(lane, d.Id), plugin = $"{d.Path}|{d.ClassId}";
        var automated = load.Automated.GetValueOrDefault(key);
        var known = load.Has.GetValueOrDefault(key) ?? _instances.GetValueOrDefault(key);
        if (known?.Plugin != plugin) known = null;
        // How the arrangement playing now has it, or this one if it is in it twice.
        var had = load.Devices.GetValueOrDefault(key) ?? known?.Device;
        void Has(Instance instance, LiveChainDevice device) => (load.Has[key], load.Devices[key]) = (instance, device);
        if (known is { Device.Native: { } kept })
        {
            bool on = had!.Bypass && !d.Bypass;
            bool same = known.AppliedState == d.State && (known.Automated.Count == 0 || automated is not null && known.Automated.IsSubsetOf(automated));
            // An effect that was off has only the sound from before that in it, and one with other settings is made with them then.
            if (!on || same && kept is not EffectProcessor)
            {
                // A built-in with the same settings goes on as it is: a limiter keeps its look-ahead and gain (made anew,
                // it popped on every edit). So does an effect with others: a reverb rings on in them.
                Has(known, had.Bypass == d.Bypass ? had : new LiveChainDevice { Id = d.Id, Native = kept, Bypass = d.Bypass });
                // Other settings, or a parameter that is not automated any more (it goes back to its setting).
                if (!same) load.Gives.Add((lane, d, () =>
                {
                    string was = known.AppliedState;
                    load.Back.Push(() =>
                    {
                        known.AppliedState = was;
                        kept.Take(was, known.Automated);
                        CurvesAgain(known.Device);
                    });
                    if (kept.Take(d.State, automated)) known.AppliedState = d.State; else BuildIn();
                }));
                return;
            }
        }
        if (BuildIn()) return;
        // A built-in with new settings that it cannot take: made anew from them.
        bool BuildIn()
        {
            if (NativeProcessor.Create(d.Path, d.State, load.Rate) is not { } native) return false;
            var built = new LiveChainDevice { Id = d.Id, Native = native, Bypass = d.Bypass };
            Has(new Instance { Device = built, Plugin = plugin, AppliedState = d.State }, built);
            return true;
        }
        if (known?.Loaded is { } held && (d.State.Length > 0 || known.AppliedState.Length == 0 || known.Initial is not null))
        {
            // Bypass is the lane's choice: a new wrapper around the same instance.
            // The clock is shared, not copied: the audio thread keeps moving it until the new arrangement is in.
            Has(known, had!.Bypass == d.Bypass ? had
                : new LiveChainDevice { Id = d.Id, Plugin = held.Plugin, Number = held.Number, Bypass = d.Bypass, ClockCell = had.ClockCell, Rest = had.Rest });
            load.Gives.Add((lane, d, () => Give(load, known, held, d.State)));
            return;
        }
        var loaded = new LoadedPlugin(d.Path, d.ClassId, load.Rate, LiveMixer.Chunk, PluginOptions(), lane, d.Id);
        var instance = loaded.Plugin;
        try
        {
            FreshValues.Note(instance, d.Path, d.ClassId);
            if (d.State.Length > 0) loaded.LoadState(d.State);
            // Here, off the audio thread, so its first block in the callback is an ordinary one.
            loaded.WarmUp(LiveMixer.Chunk);
        }
        catch
        {
            loaded.Dispose();
            throw;
        }
        var device = new LiveChainDevice
        {
            Id = d.Id, Plugin = instance, Number = loaded.Number, Bypass = d.Bypass,
            Rest = new() { After = DeviceRest.AfterFor(instance.TailSamples, (int)Math.Max(0, instance.LatencySamples), load.Rate) },
        };
        instance.LatencyChanged += (_, _) => LatencyChanged();
        string? initial = null;
        if (d.State.Length == 0)
            try { initial = loaded.SaveState(); }
            catch (Exception e) when (e is not OutOfMemoryException) { /* a plug-in without a state: nothing to go back to */ }
        var made = new Instance { Loaded = loaded, Device = device, Plugin = plugin, AppliedState = d.State, Initial = initial };
        load.Made.Add(made);
        Has(made, device);
    }

    /// <summary>The arrangement's settings for a plug-in that goes on.</summary>
    private void Give(Loading load, Instance known, LoadedPlugin held, string state)
    {
        var brought = What(known.AppliedState, known.Adopted, state, load.Known);
        if (brought == Brought.Nothing) return;
        var (was, adopted) = (known.AppliedState, known.Adopted);
        load.Back.Push(() => (known.AppliedState, known.Adopted) = (was, adopted));
        if (brought == Brought.Others)
        {
            load.Back.Push(() =>
            {
                if ((was.Length > 0 ? was : known.Initial) is not { Length: > 0 } before) return;
                held.LoadState(before);
                Given?.Invoke(held.Plugin, was);
                CurvesAgain(known.Device);
            });
            // Back to no saved state (an undo): the one it started with. One that never had that is made anew.
            held.LoadState(state.Length > 0 ? state : known.Initial!);
            load.Reloaded.Add(held.Plugin);
            Given?.Invoke(held.Plugin, state);
        }
        (known.AppliedState, known.Adopted) = (state, 0);
    }

    /// <summary>A float WAV at the engine's rate, as two channels (kept while unchanged on disk).</summary>
    private static float[][] AudioChecked(string path)
    {
        var modified = File.GetLastWriteTimeUtc(path);
        if (Cached(path, modified) is { } known) return known;
        var (_, data) = ChainRenderer.Read(path);
        float[][] stereo = data.Length >= 2 ? [data[0], data[1]] : [data[0], data[0]];
        lock (AudioLock)
        {
            _audio[path] = (modified, stereo);
            _audioUsed[path] = ++_audioClock;
        }
        return stereo;
    }

    private static float[][]? Cached(string path, DateTime modified)
    {
        lock (AudioLock)
        {
            if (!_audio.TryGetValue(path, out var known) || known.Modified != modified) return null;
            _audioUsed[path] = ++_audioClock;
            return known.Data;
        }
    }

    /// <summary>The files the arrangement loaded last plays (it keeps those itself, whatever the cache lets go).</summary>
    private static HashSet<string> _playingFiles = [];

    private static void Forget(string path) { _audio.Remove(path); _audioUsed.Remove(path); }

    /// <summary>Lets go of what was asked for longest ago until the files not in <paramref name="playing"/> fit in <see cref="KeptAudioBytes"/> (under the lock).</summary>
    private static void Trim(HashSet<string> playing)
    {
        static long Bytes(float[][] data) => data.Distinct().Sum(c => (long)c.Length * sizeof(float));
        var idle = _audio.Where(kv => !playing.Contains(kv.Key)).Select(kv => (kv.Key, Size: Bytes(kv.Value.Data))).ToList();
        long total = idle.Sum(x => x.Size);
        foreach (var (path, size) in idle.OrderBy(x => _audioUsed.GetValueOrDefault(x.Key)))
        {
            if (total <= KeptAudioBytes) return;
            Forget(path);
            total -= size;
        }
    }

    public object? Play(LivePlayArgs args) { Mixer.Play(args.From); return null; }
    public object? Stop() { Interlocked.Increment(ref _stopCount); _mixer?.Stop(); return null; }

    private int _stopCount, _previewCount;
    public object? SetMix(LiveMix mix) { Mixer.SetMix(mix); return null; }

    public object? Notes(LiveNotesArgs args)
    {
        Mixer.PreviewNotes(args.Lane, args.Pitches, args.Velocity, args.Seconds);
        return null;
    }

    /// <summary>
    /// Sounds a sample (from the pipe thread). A decoded file plays at once; one not decoded yet is read off the
    /// pipe thread (a long file took seconds, and Stop, Cancel and the status waited behind it), then plays unless
    /// a Stop or a newer preview came meanwhile (a tap over playback still plays).
    /// </summary>
    public object? Preview(LivePreviewArgs args)
    {
        var mixer = Mixer;
        int ticket = Interlocked.Increment(ref _previewCount), stops = Volatile.Read(ref _stopCount);
        void Play(float[][] data)
        {
            if (!ReferenceEquals(mixer, _mixer)) return;
            if (!args.Over && (Volatile.Read(ref _stopCount) != stops || Volatile.Read(ref _previewCount) != ticket)) return;
            mixer.Preview(data, args.Start, args.End > 0 ? args.End : data[0].Length, args.Gain, args.Over);
        }
        DateTime modified;
        try { modified = File.GetLastWriteTimeUtc(args.Path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { modified = default; }
        if (Cached(args.Path, modified) is { } known) { Play(known); return null; }
        _ = Task.Run(() =>
        {
            try
            {
                Play(AudioChecked(args.Path));
                lock (AudioLock) Trim(_playingFiles);
            }
            catch (Exception e) when (e is not OutOfMemoryException) { HostLog.Line($"preview of {args.Path} failed: {e.Message}"); }
        });
        return null;
    }

    /// <summary>Plays the arrangement into a file instead of the device (the live versus export check, and tests).</summary>
    public object? Bounce(LiveBounceArgs args)
    {
        var mixer = Mixer;
        if (_output is not null) throw new InvalidOperationException("Bounce runs on an offline engine (open with driver \"offline\").");
        ThrowIfStopped();
        mixer.Rendering = true;
        try { return Bounce(mixer, args); }
        finally { mixer.Rendering = false; }
    }

    private object? Bounce(LiveMixer mixer, LiveBounceArgs args)
    {
        mixer.Play(args.From);
        int total = (int)(args.Seconds * mixer.Rate), block = Math.Clamp(args.BlockFrames, 16, 8192);
        var buffer = new float[block * 2];
        // Everything comes out late by the slowest chain's latency and the master limiter's look-ahead: run past them first, so the file
        // starts at the transport's time, as the position the app shows does.
        for (int late = (mixer.Prepared?.MaxLatency ?? 0) + mixer.Lookahead; late > 0; late -= block)
        {
            StopHere();
            mixer.Read(buffer.AsSpan(0, Math.Min(block, late) * 2));
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(args.Output))!);
        var watch = Stopwatch.StartNew();
        double worst = 0;
        var blocks = new List<double>(total / block + 1);
        long lastReport = Stopwatch.GetTimestamp();
        using (var writer = new WaveFileWriter(args.Output, WaveFormat.CreateIeeeFloatWaveFormat(mixer.Rate, 2)))
            for (int done = 0; done < total; done += block)
            {
                StopHere();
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

        void StopHere()
        {
            if (Stopped?.Invoke() != true) return;
            mixer.Stop();
            throw new OperationCanceledException("Stopped.");
        }
    }

    public LiveState State()
    {
        var mixer = _mixer;
        double seconds = Math.Max(1e-3, _sinceState.Elapsed.TotalSeconds);
        _sinceState.Restart();
        var deviceCpu = new Dictionary<string, double>();
        var meters = new Dictionary<string, double>();
        var arranged = mixer?.Prepared;          // one arrangement for the whole answer
        if (arranged is { } p)
        {
            // Read and reset: the next status shows the peak since this one.
            static double Take(ref float meter) => Math.Round(Interlocked.Exchange(ref meter, 0f), 4);
            foreach (var lane in p.Lanes) meters[lane.Id] = Take(ref lane.Meter);
            foreach (var group in p.Groups) meters[group.Id] = Take(ref group.Meter);
            if (p.Main is { } main) meters[MainLane] = Take(ref main.Meter);
            meters["song"] = Take(ref p.SongMeter);
            var stems = p.StemMeters;
            for (int s = 0; s < p.Stems.Length; s++) meters[$"stem:{p.Stems[s].Name}"] = Take(ref stems[s]);
            foreach (var lane in p.Lanes)
                foreach (var d in lane.Devices.Append(lane.Instrument).OfType<LiveChainDevice>())
                    deviceCpu[$"{lane.Id}/{d.Id}"] = Math.Round(Interlocked.Exchange(ref d.Ticks, 0) / (double)Stopwatch.Frequency / seconds * 100, 2);
            foreach (var group in p.Groups.Concat(p.Main is { } m2 ? [m2] : []))
                foreach (var d in group.Devices)
                    deviceCpu[$"{group.Id}/{d.Id}"] = Math.Round(Interlocked.Exchange(ref d.Ticks, 0) / (double)Stopwatch.Frequency / seconds * 100, 2);
            // A limiter's gain reduction since the last status, dB ("gr:owner/device" among the meters).
            foreach (var (owner, devices) in p.Lanes.Select(l => (l.Id, l.Devices)).Concat(p.Groups.Select(x => (x.Id, x.Devices))).Concat(p.Main is { } m3 ? [(m3.Id, m3.Devices)] : []))
                foreach (var d in devices)
                    if (d.Native is { } native && native.TakeReductionDb() is > 0 and var reduction) meters[$"gr:{owner}/{d.Id}"] = Math.Round(reduction, 1);
        }
        var (cpu, peak) = mixer?.TakeCpu() ?? (0, 0);
        return new(mixer is not null, mixer?.IsPlaying == true, mixer?.Position(_delay.Now) ?? 0, Math.Round(cpu, 1), Math.Round(peak, 1),
                   mixer?.Rate ?? 0, _delay.Frames, arranged?.MaxLatency ?? 0, _outputName, _error ?? (_notice is { } notice && DateTime.UtcNow - notice.At < TimeSpan.FromSeconds(20) ? notice.Text : null), mixer?.Previewing == true, deviceCpu, meters,
                   mixer?.Late ?? 0, mixer?.Overrun ?? 0, Math.Round(mixer?.MaxGapMs ?? 0, 1), GC.CollectionCount(0), GC.CollectionCount(2));
    }

    public void Dispose() => Close();
}

/// <summary>
/// How long what was mixed last takes until it is heard, frames. The playhead is asked for at any time between two callbacks, so this is
/// the middle: half a buffer less than right after one.
/// </summary>
internal sealed record OutputDelay(int Frames, int From, long Since, int Rate)
{
    public static readonly OutputDelay None = new(0, 0, 0, 0);

    /// <summary>Longer than this no output says it is in earnest (s).</summary>
    private const double Longest = 1;

    /// <summary>What to go by now. A longer one is reached at half the song's speed, so that the playhead slows down and does not go back.</summary>
    public int Now => At(Stopwatch.GetTimestamp());

    internal int At(long time) => From >= Frames ? Frames : (int)Math.Min(Frames, From + Math.Max(0, (time - Since) / (double)Stopwatch.Frequency) * Rate / 2);

    public OutputDelay To(int frames, int rate, bool playing, long time) => new(frames, playing && rate == Rate ? At(time) : frames, time, rate);

    /// <summary>
    /// ASIO: the driver says how long after a callback the first frame of its buffer is heard; the last one is a buffer later. A driver that
    /// says nothing, or nonsense, has one buffer before it.
    /// </summary>
    public static int Asio(int reported, int buffer, int rate) => (reported > 0 && reported <= Longest * rate ? reported : buffer) + buffer / 2;

    /// <summary>WASAPI as it opens: what was asked for, or what the player says when that is more. In shared mode that is only a part of it.</summary>
    public static int Opened(int playerMs, int askedMs, int rate) => (int)((playerMs <= Longest * 1000 ? Math.Max(playerMs, askedMs) : askedMs) / 1000.0 * rate);

    /// <summary>A measured one, or null when it can't be true.</summary>
    public static int? Measured(double afterCallback, int buffer, int rate) =>
        afterCallback > 0 && afterCallback <= Longest * rate ? (int)Math.Max(0, afterCallback - buffer / 2.0) : null;
}

/// <summary>The mixer as an output asks it, and what the output got so far.</summary>
internal sealed class OutputSource(ISampleProvider mixer) : ISampleProvider
{
    /// <summary>Frames given in all, those of the last callback, and when that was over.</summary>
    public readonly record struct Given(long Frames, int Buffer, long At);

    private long _frames, _at;
    private int _buffer, _turn;          // odd while they change

    public WaveFormat WaveFormat => mixer.WaveFormat;

    public int Read(Span<float> buffer)
    {
        int read = mixer.Read(buffer);
        Interlocked.Increment(ref _turn);
        Volatile.Write(ref _frames, _frames + read / 2);
        Volatile.Write(ref _buffer, read / 2);
        Volatile.Write(ref _at, Stopwatch.GetTimestamp());
        Interlocked.Increment(ref _turn);
        return read;
    }

    /// <summary>The last callback (null: one ends right now).</summary>
    public Given? Last
    {
        get
        {
            int turn = Volatile.Read(ref _turn);
            var given = new Given(Volatile.Read(ref _frames), Volatile.Read(ref _buffer), Volatile.Read(ref _at));
            return (turn & 1) == 0 && Interlocked.CompareExchange(ref _turn, 0, 0) == turn ? given : null;
        }
    }
}

/// <summary>
/// Measures an output's delay: what was given to it, less what Windows' clock of the device says is at the speakers by now. That has every
/// buffer in between in it, once, whatever the numbers of the driver and of the player include. It counts once a few looks in a row agree: with a clock that stands still, jumps or
/// runs at another speed they don't.
/// </summary>
internal sealed class OutputClock(int rate, Func<(double Seconds, long At)> heard, Func<OutputSource.Given?> given)
{
    private const int Looks = 5, Tries = 20;
    /// <summary>How far apart they may be, and how long they have to go on for a wrong speed to show (s).</summary>
    private const double Apart = 0.005, Over = 0.75;
    private readonly List<(double Delay, long At)> _after = [];
    private int _tries;

    public bool Done => Delay is not null || _tries >= Tries;

    /// <summary>What it found (null: nothing that can be true).</summary>
    public int? Delay { get; private set; }

    public void Look()
    {
        if (Done) return;
        _tries++;
        if (given() is not { Buffer: > 0 } before) return;
        var (seconds, at) = heard();
        // Nothing is heard yet, or a callback came in between.
        if (seconds <= 0 || given() != before) return;
        _after.Add((before.Frames - seconds * rate + (at - before.At) / (double)Stopwatch.Frequency * rate, at));
        if (_after.Count < Looks) return;
        var last = _after.TakeLast(Looks).ToList();
        if ((at - last[0].At) / (double)Stopwatch.Frequency < Over || !(last.Max(l => l.Delay) - last.Min(l => l.Delay) <= Apart * rate)) return;
        Delay = OutputDelay.Measured(last.Select(l => l.Delay).Order().ElementAt(Looks / 2), before.Buffer, rate);
    }
}

/// <summary>What to do when the output has trouble: reopen as it was, take the driver's preferred buffer, or stop trying.</summary>
internal static class OutputRecovery
{
    public enum Step { Reopen, UsePreferredBuffer, GiveUp }
    public readonly record struct Plan(Step Action, int Buffer);

    /// <summary>
    /// The chosen output with what the driver's own panel changed: its rate when it is no longer the one the output runs at,
    /// its preferred buffer when it is no longer the one it had. What was left to the driver (0) stays so.
    /// </summary>
    public static LiveOutput Follow(LiveOutput choice, int rate, int preferredAtOpen, int rateNow, int preferredNow) => choice with
    {
        SampleRate = choice.SampleRate > 0 && rateNow > 0 && rateNow != rate ? rateNow : choice.SampleRate,
        BufferFrames = choice.BufferFrames > 0 && preferredNow > 0 && preferredAtOpen > 0 && preferredNow != preferredAtOpen ? preferredNow : choice.BufferFrames,
    };

    /// <summary>Troubles in the last 10 s (this one included): the first reopens the same output, the second falls back to the
    /// driver's preferred buffer when it differs from the asked one, more than three give up.</summary>
    public static Plan Decide(int troublesInWindow, bool asio, int asked, int preferred, bool alreadyFellBack)
    {
        if (troublesInWindow > 3) return new(Step.GiveUp, 0);
        if (asio && troublesInWindow >= 2 && !alreadyFellBack && preferred > 0 && preferred != asked) return new(Step.UsePreferredBuffer, preferred);
        return new(Step.Reopen, 0);
    }
}
