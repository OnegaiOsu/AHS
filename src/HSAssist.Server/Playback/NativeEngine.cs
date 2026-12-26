using System.Text;
using HSAssist.Core.Automation;
using HSAssist.Core.IO;
using HSAssist.Osu;
using HSAssist.Plugins;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace HSAssist.Server.Playback;

/// <summary>What the arrangement plays, as the UI's mixer has it: mode, loop, click, gains (already squared) and mutes.</summary>
public sealed record MixState(
    string Mode, double[]? Loop, bool Metronome,
    double Master, double Song, double Pattern,
    Dictionary<string, double> Stems, Dictionary<string, double> Lanes, List<string> MutedLanes,
    TrialRef? Trial, Dictionary<string, double>? Pans = null)
{
    /// <summary>Some track is soloed: it is heard alone, without the default hitnormal under it.</summary>
    public bool Soloed { get; init; }
    /// <summary>How fast the song plays: 1, or slower at its own pitch. A render never is.</summary>
    public double Speed { get; init; } = 1;
    private static long _stamps;
    /// <summary>A number that goes up: of two mixes on their way to the engine, the later one is what the screen shows.</summary>
    public long Stamp { get; init; } = Interlocked.Increment(ref _stamps);
}

/// <summary>What the engine is doing, for the transport and status bar (the /api/engine JSON).</summary>
public sealed record EngineStatus(bool Playing, double Position, string? Now, string? NowTag, EngineOutput Output,
                                  double PluginLatencyMs, double Cpu, double CpuPeak, Dictionary<string, double> DeviceCpu, string? Error)
{
    /// <summary>When the song was at Position (of the Stopwatch). Whoever hears of it later counts on from here.</summary>
    public long At { get; init; }
    /// <summary>Each lane's peak since the last status (linear; lane id, or midi:id for a MIDI track).</summary>
    public Dictionary<string, double> Meters { get; init; } = [];
    /// <summary>Dropouts since the output opened: late callbacks (and the longest gap, ms), callbacks over their time; the host's garbage collections.</summary>
    public int Late { get; init; }
    public int Overrun { get; init; }
    public double MaxGapMs { get; init; }
    public int Gc0 { get; init; }
    public int Gc2 { get; init; }
}
public sealed record EngineOutput(string Name, int Rate, double LatencyMs);
/// <summary>The outputs Settings offers.</summary>
public sealed record OutputDevices(List<string> Wasapi, string[] Asio, string DefaultWasapi);

/// <summary>A sample heard in place of a lane's own (the picker's live audition).</summary>
public sealed record TrialRef(string Lane, string Path);

/// <summary>
/// Native (live) playback. The plug-in host plays the arrangement on the output chosen in Settings
/// (WASAPI or ASIO), every lane through its live plug-in chain, so a knob turned in a plug-in's
/// window, a parameter slider, a chain change, an automation curve or a hit edit is heard while it
/// plays. This side turns the project into the host's arrangement: audio decoded once to float WAV
/// at the output's rate (cached), each hit's sample box, speed (pitch), gain (velocity, osu!'s
/// volume curve, box gain) and pan, and its automated plug-in values. While playing it watches the
/// project's files and sends a new arrangement when they change; if the host stops (a plug-in
/// crashed), it starts a new one and carries on from the same place.
/// </summary>
public sealed class NativeEngine : IDisposable
{
    private readonly PluginService _plugins;
    /// <summary>
    /// Held while the host's output or arrangement changes (loads, edits, plays), over calls that take a while. What is
    /// playing is under <see cref="_transport"/>, held only for a moment and never over a call, so Stop never waits.
    /// </summary>
    private readonly object _gate = new();
    private readonly object _transport = new();
    private readonly Timer _watch;
    private volatile bool _disposed;

    // Under _gate:
    private ProjectSession? _project;
    private MixState? _mix;
    /// <summary>What the host's arrangement was made of (empty: it holds none of ours).</summary>
    private string _fingerprint = "", _loadedMix = "";
    private int _generation;
    /// <summary>A render has the host's playback engine: nothing plays or loads on it until it is done.</summary>
    private volatile bool _busy;
    private bool _released;

    /// <summary>The output's rate (0: never opened).</summary>
    private volatile int _rate;

    // Under _transport:
    private bool _playing;
    /// <summary>The host (its generation) the song was started in. While another one runs, the song has not ended: it is still to be started there.</summary>
    private int _playsIn;
    /// <summary>Counts Stops (a Play still loading when one comes does not start) and every change of what plays (a status asked before it is old).</summary>
    private int _stops, _plays;
    private double _lastPosition;
    private string? _now, _nowTag;
    /// <summary>When the last sound stopped: the device is let go after a while (other programs can use it).</summary>
    private DateTime _idleSince = DateTime.MaxValue;
    /// <summary>The host opened the output again at another rate by itself (the driver's changed): its arrangement is gone.</summary>
    private bool _moved;
    private LiveState? _last;
    /// <summary>Where the playhead stands while nothing plays, seconds.</summary>
    private double _at;

    public static readonly TimeSpan ReleaseAfter = TimeSpan.FromSeconds(20);

    /// <summary>What the last arrangement played as the song (the checks).</summary>
    public string? LoadedSong { get; private set; }

    private sealed record Message(string Text, DateTime At);
    private volatile Message? _error;
    /// <summary>A message for the status bar, shown for a while (a recovered crash is not an error forever).</summary>
    private string? Error
    {
        get => _error is { } e && DateTime.UtcNow - e.At < TimeSpan.FromSeconds(15) ? e.Text : null;
        set => _error = value is null ? null : new(value, DateTime.UtcNow);
    }

    public NativeEngine(PluginService plugins)
    {
        _plugins = plugins;
        _plugins.Host.HostEvent += (name, message) =>
        {
            if (name == Ops.Progress && (double?)message["fraction"] is { } fraction) RenderProgress?.Invoke(fraction);
            else if (name == Ops.OutputChanged) KeepOutput((string?)message["driver"], (string?)message["device"], (int?)message["bufferFrames"] ?? 0, (int?)message["sampleRate"] ?? 0);
        };
        _watch = new Timer(_ => Watch(), null, 250, 250);
    }

    /// <summary>The song plays, or is about to again after a crash.</summary>
    public bool Playing { get { lock (_transport) return _playing; } }
    private PluginHostClient Host => _plugins.Host;
    private static readonly TimeSpan Quick = TimeSpan.FromSeconds(10), Slow = TimeSpan.FromSeconds(120);

    private T Call<T>(string op, object? args, TimeSpan? timeout = null) =>
        Host.CallAsync<T>(op, args, timeout ?? Quick).GetAwaiter().GetResult();

    private void Call(string op, object? args, TimeSpan? timeout = null) =>
        Host.CallAsync(op, args, timeout ?? Quick).GetAwaiter().GetResult();

    /// <summary>Opens the host's output (again after a host restart or a Settings change).</summary>
    private void Open()
    {
        lock (_transport) _idleSince = DateTime.MaxValue;
        var s = AppSettings.Load();
        var opened = Call<LiveOpenResult>(Ops.LiveOpen, new LiveOutput(s.AudioDriver, s.AudioDevice, s.AudioLatencyMs, s.AudioBufferFrames, s.AudioSampleRate), TimeSpan.FromSeconds(30));
        bool moved;
        lock (_transport) { moved = _moved; _moved = false; }
        if (moved || opened.SampleRate != _rate || _generation != Host.Generation) Forget();
        _released = false;
        _rate = opened.SampleRate;
        _generation = Host.Generation;
        KeepRate(_rate);
    }

    /// <summary>A rate plug-ins are rendered at: what playback last ran at, but not a headset's 16 kHz.</summary>
    internal static int SaneRate(int rate) => rate is >= 44100 and <= 192000 ? rate : 48000;

    /// <summary>The rate playback runs at, for renders made without it (the export, a freeze).</summary>
    private static void KeepRate(int rate)
    {
        try
        {
            var s = AppSettings.Load();
            if (rate == SaneRate(rate) && s.EngineRate != rate) (s with { EngineRate = rate }).Save();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* kept the next time the output opens */ }
    }

    /// <summary>
    /// What was changed in the ASIO driver's own panel becomes the setting: the old one was put back at the next Play, and at
    /// every start of the app. A rate or buffer left to the driver stays so.
    /// </summary>
    private static void KeepOutput(string? driver, string? device, int bufferFrames, int sampleRate)
    {
        try
        {
            var s = AppSettings.Load();
            if (driver != "asio" || s.AudioDriver != driver || s.AudioDevice != device) return;
            var next = s with { AudioBufferFrames = s.AudioBufferFrames > 0 && bufferFrames > 0 ? bufferFrames : s.AudioBufferFrames, AudioSampleRate = s.AudioSampleRate > 0 && sampleRate > 0 ? sampleRate : s.AudioSampleRate };
            if (next != s) next.Save();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* the output has it; asked again next time */ }
    }

    /// <summary>The host no longer holds our arrangement: the next load sends it whole.</summary>
    private void Forget() { _fingerprint = _loadedMix = ""; _sent = null; }

    private void Idle() { lock (_transport) _idleSince = DateTime.UtcNow; }

    private void ThrowIfBusy()
    {
        if (_busy) throw new InvalidOperationException("A file is being rendered; it plays again when that is done (or stopped).");
    }

    public EngineStatus State()
    {
        int plays;
        lock (_transport) plays = _plays;
        LiveState? state = null;
        try { if (Host.Running) state = Call<LiveState>(Ops.LiveState, null); }
        catch (Exception e) when (e is PluginHostException or PluginHostCrashedException) { /* reported below */ }
        long at = System.Diagnostics.Stopwatch.GetTimestamp();
        string? now, tag;
        double last;
        LiveState? s;
        lock (_transport)
        {
            if (state is not null)
            {
                _last = state;
                // Asked before a Play, Stop or preview that has happened since: it says nothing about what plays now.
                if (plays == _plays && !_busy)
                {
                    if (state.SampleRate > 0 && _rate > 0 && state.SampleRate != _rate) _moved = true;
                    else if (_playing && !state.Playing && Host.Generation == _playsIn)
                    {
                        // The song ended by itself.
                        _playing = false;
                        _now = null;
                        _idleSince = DateTime.UtcNow;
                    }
                    if (_now is "sample" or "clips" && !state.Previewing) { _now = null; _nowTag = null; }
                }
                if (state.Playing && !_busy) _lastPosition = state.Position;
            }
            now = _now; tag = _nowTag; last = _lastPosition; s = _last;
        }
        return new EngineStatus(
            Playing: state?.Playing == true && !_busy,
            Position: _busy ? last : state?.Position ?? last,
            Now: now,
            NowTag: tag,
            Output: new EngineOutput(s?.Output ?? "", s?.SampleRate ?? 0, s is { SampleRate: > 0 } ? s.OutputLatencyFrames * 1000.0 / s.SampleRate : 0),
            PluginLatencyMs: s is { SampleRate: > 0 } ? s.PluginLatencyFrames * 1000.0 / s.SampleRate : 0,
            Cpu: s?.CpuPercent ?? 0,
            CpuPeak: s?.PeakCpuPercent ?? 0,
            DeviceCpu: s?.DeviceCpu ?? [],
            Error: Error ?? s?.Error)
        {
            At = at, Meters = state?.Meters ?? [], Late = state?.Late ?? 0, Overrun = state?.Overrun ?? 0, MaxGapMs = state?.MaxGapMs ?? 0,
            Gc0 = state?.Gc0 ?? 0, Gc2 = state?.Gc2 ?? 0,
        };
    }

    /// <summary>
    /// A place in the order Play and Stop were pressed in, taken as the key goes down: the calls themselves run on other
    /// threads and may come in any order. A Play goes ahead only if no Stop and no newer Play came after its ticket.
    /// </summary>
    public readonly record struct Ticket(int Stops, int Number);
    private int _tickets;
    public Ticket Ask() { lock (_transport) return new(_stops, ++_tickets); }
    private bool Outdated(Ticket t) { lock (_transport) return _stops != t.Stops || _tickets != t.Number; }

    public void Play(ProjectSession p, double from, MixState mix) => Play(p, from, mix, Ask());

    public void Play(ProjectSession p, double from, MixState mix, Ticket ticket)
    {
        int stops = ticket.Stops;
        if (Outdated(ticket)) return;
        lock (_gate)
        {
            if (Outdated(ticket)) return;
            ThrowIfBusy();
            Error = null;
            mix = Newest(p, mix);
            Use(p);
            _mix = mix;
            _recoveries = GaveUpAfter = 0;
            _fellLoading = false;
            _light = false;
            while (true)
            {
                int without = LeftOut.Count;
                try
                {
                    Open();
                    // The levels first, so nothing new is ever heard at the old ones.
                    Call(Ops.LiveMix, LiveMixOf(p, mix));
                    // The arrangement is already in the host unless the project, its files, or what the mix
                    // plays (mode, stems, trial sample) changed: a seek, a loop or a replay starts at once.
                    if (_fingerprint != Fingerprint(p, mix)) Load(p, mix);
                    break;
                }
                // The user stopped a plug-in that did not get loaded: the rest is what they want to hear.
                catch (PluginHostCrashedException) when (LeftOut.Count > without && !Outdated(ticket)) { }
            }
            StartHost(from, stops);
        }
    }

    /// <summary>Under _gate: the project that is played from here on.</summary>
    private void Use(ProjectSession p)
    {
        if (ReferenceEquals(p, _project)) return;
        _project = p;
        LeftOut.Clear();
    }

    /// <summary>What playback goes without.</summary>
    public LeftOutPlugins LeftOut { get; } = new();

    /// <summary>
    /// A plug-in took the host down as it was loaded, or the user did not wait for it: playback goes on without it. False: the project
    /// does not have it there (any more).
    /// </summary>
    /// <param name="why">As in "Serum 2 …".</param>
    /// <param name="crashed">When the host went down by itself: it counts if playback's plug-ins were being loaded then, not an export's.</param>
    public bool LeaveOut(ProjectSession p, string lane, string device, string why, DateTime? crashed = null)
    {
        if (crashed is { } at && !(at >= _loadFrom && at <= _loadFell + TimeSpan.FromSeconds(3))) return false;
        if (!ReferenceEquals(p, _project) || ChainEndpoints.There(p, lane, device) is not { } d || LaneChain.IsNative(d)) return false;
        LeftOut.Add(lane, ArrangementBuilder.Live(d), why);
        _fellLoading = false;           // the next load is another one
        return true;
    }

    /// <summary>Loads a plug-in again that was left out. Null: playback has it now; else why it does not.</summary>
    public string? TryAgain(ProjectSession p, string lane, string device)
    {
        LeftOut.Forget(lane, device);
        if (Playing) Sync(); else Prepare(p);
        return ChainEndpoints.There(p, lane, device) is { } d ? LeftOut.Why(lane, d) : null;
    }

    /// <summary>The mix to use: a newer one (a mute pressed while this Play waited) is not undone by an older.</summary>
    private MixState Newest(ProjectSession p, MixState mix) => ReferenceEquals(p, _project) && _mix is { } held && held.Stamp > mix.Stamp ? held : mix;

    /// <summary>Starts the host's transport, unless Stop was pressed since <paramref name="stops"/> was read (also while the call is under way).</summary>
    private void StartHost(double from, int stops)
    {
        lock (_transport) if (_stops != stops) { _idleSince = DateTime.UtcNow; return; }
        Call(Ops.LivePlay, new LivePlayArgs(from));
        lock (_transport)
        {
            _plays++;
            if (_stops == stops)
            {
                _playing = true;
                _playsIn = _generation;
                _now = "song";
                _nowTag = null;
                _lastPosition = from;
                _idleSince = DateTime.MaxValue;
                return;
            }
            _idleSince = DateTime.UtcNow;
        }
        Call(Ops.LiveStop, null);      // Stop came between: the last word is Stop's
    }

    /// <summary>
    /// Live playback is the choice in Settings: makes sure the host holds the project's live instances
    /// (output open, arrangement loaded, nothing playing), so a plug-in window or parameter list opened
    /// before Play edits the instance that will be heard, not a copy.
    /// </summary>
    public void Prepare(ProjectSession p)
    {
        if (AppSettings.Load().Playback != "native") return;
        lock (_gate)
        {
            if (_busy) return;
            var mix = _mix ??= new MixState("layered", null, false, 0.72, 1, 0.9, [], [], [], null);
            // Something else is playing (another project closing): this one must not take over its transport.
            if (Playing && _project is not null && !ReferenceEquals(_project, p)) Stop();
            Use(p);
            _light = false;
            if (Host.Running && Host.Generation == _generation && _fingerprint == Fingerprint(p, mix)) return;
            Open();
            Call(Ops.LiveMix, LiveMixOf(p, mix));
            Load(p, mix);
            if (!Playing) Idle();
        }
    }

    /// <summary>Levels, mutes, loop and click while playing; a changed trial sample sends new hits.</summary>
    public void SetMix(ProjectSession? p, MixState mix)
    {
        lock (_gate)
        {
            if (p is not null && !ReferenceEquals(Newest(p, mix), mix)) return;
            _mix = mix;
            // Nothing of this project in the host (not started, restarted, rendering, another project): its next load brings the mix.
            if (p is null || _busy || !ReferenceEquals(p, _project) || !Host.Running || Host.Generation != _generation) return;
            Call(Ops.LiveMix, LiveMixOf(p, mix));
            // The song is left out of the arrangement while a stem plays it: a change of mode or stems
            // rebuilds it also while stopped, or a bounce (or the next Play) would keep the old one.
            if (MixKey(mix) != _loadedMix) Load(p, mix);
        }
    }

    /// <summary>
    /// Stop at once: not behind a load or an edit holding the engine (the host answers Stop on its
    /// pipe thread). A Play still loading when Stop comes does not start.
    /// </summary>
    public void Stop()
    {
        MarkStopped();
        if (!_busy && Host.Running) Call(Ops.LiveStop, null);
    }

    /// <summary>
    /// The playhead was put somewhere (or stopped there) while nothing plays: automated parameters, and the knobs in open
    /// plug-in windows, are as they are at this place.
    /// </summary>
    public void At(ProjectSession p, double seconds)
    {
        lock (_transport) _at = seconds;
        // Not in the host yet: the arrangement that comes brings it.
        if (_busy || Playing || !ReferenceEquals(p, _project) || !Host.Running || Host.Generation != _generation) return;
        try { Call(Ops.LiveAt, new LivePlayArgs(seconds)); }
        catch (Exception e) when (e is PluginHostException or PluginHostCrashedException) { /* as above */ }
    }

    /// <summary>The part of <see cref="Stop"/> that calls nobody: from here on, no Play asked for before starts.</summary>
    public void MarkStopped()
    {
        lock (_transport)
        {
            _stops++;
            _plays++;
            _playing = false;
            _now = null;
            _nowTag = null;
            _idleSince = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// The output as Settings has it now: opened again at once if it is open, and playback goes on where it was.
    /// Without this a new device, rate or buffer waited for the next Play.
    /// </summary>
    public void ReopenOutput()
    {
        lock (_gate)
        {
            if (_busy || !Host.Running || _released || _rate == 0 || Host.Generation != _generation) return;
            int stops;
            bool playing;
            double from;
            lock (_transport) { stops = _stops; playing = _playing; from = _lastPosition; }
            Open();
            if (playing && _project is { } p && _mix is { } mix)
            {
                Call(Ops.LiveMix, LiveMixOf(p, mix));
                if (_fingerprint != Fingerprint(p, mix)) Load(p, mix);
                StartHost(from, stops);
            }
            else Idle();
        }
    }

    /// <summary>The engine call waiting now, if any, and since when (a freeze report).</summary>
    public IReadOnlyList<(string Op, double Seconds)> Waiting => _plugins.Host.Waiting;

    /// <summary>Plays the loaded arrangement into a file (the engine must be the offline one: checks and tests).</summary>
    public void Bounce(double from, double seconds, string output)
    {
        lock (_gate) Call(Ops.LiveBounce, new LiveBounceArgs(from, seconds, output), TimeSpan.FromSeconds(600));
    }

    private static LivePreviewArgs PreviewOf(string path, double startMs, double endMs, double gainDb, int rate, bool over)
    {
        int start = (int)Math.Round(Math.Max(0, startMs) / 1000 * rate), end = endMs > 0 ? (int)Math.Round(endMs / 1000 * rate) : 0;
        return new(LiveAudioCache.Decoded(path, 1, rate), start, end, (float)Math.Pow(10, gainDb / 20), over);
    }

    /// <summary>One sample once (a preview), through its sample box when given.</summary>
    public void Preview(string path, double startMs, double endMs, double gainDb, string tag)
    {
        int stops;
        lock (_transport) stops = _stops;
        lock (_gate)
        {
            ThrowIfBusy();
            Open();
            var preview = PreviewOf(path, startMs, endMs, gainDb, _rate, over: false);
            lock (_transport) if (_stops != stops) { _idleSince = DateTime.UtcNow; return; }
            Call(Ops.LivePreview, preview);
            lock (_transport)
            {
                _plays++;
                _playing = false;
                _idleSince = DateTime.UtcNow;
                if (_stops == stops) { _now = "sample"; _nowTag = tag; }
            }
        }
    }

    /// <summary>
    /// Notes on a MIDI track's instrument now (a chord as it is drawn): over playback, or alone when
    /// stopped (the arrangement is loaded first if it changed).
    /// </summary>
    public void PreviewNotes(ProjectSession p, string lane, int[] pitches, double velocity, double seconds)
    {
        var notes = new LiveNotesArgs(lane, pitches, (float)velocity, seconds);
        if (Playing && Host.Running)
        {
            // Over playback: nothing to prepare, so no wait behind an arrangement being sent.
            Call(Ops.LiveNotes, notes);
            return;
        }
        lock (_gate)
        {
            ThrowIfBusy();
            bool playing = Playing;
            if (!playing) { Prepare(p); Open(); }
            Call(Ops.LiveNotes, notes);
            if (!playing) Idle();
        }
    }

    /// <summary>A sample over what is playing (a recorded tap heard at once); playback goes on.</summary>
    public void PreviewOver(string path, double startMs, double endMs, double gainDb)
    {
        // No engine lock: a tap must not wait for an arrangement being sent (the host answers it at once on its pipe thread).
        int rate = _rate;
        if (!Host.Running || rate <= 0 || _busy) return;
        Call(Ops.LivePreview, PreviewOf(path, startMs, endMs, gainDb, rate, over: true));
    }

    /// <summary>Now rather than at the next watch: an edit while playing is sent at once.</summary>
    public void Sync() => Watch();

    /// <summary>
    /// After the host went down: returns when the song plays again (true), or when it does not go on, because it was stopped or has
    /// given up (<see cref="GaveUpAfter"/>). Loading the plug-ins again can take a while.
    /// </summary>
    /// <param name="at">When it went down.</param>
    public bool AfterCrash(DateTime at)
    {
        if (at >= _loadFrom) _awaitsWhy = false;
        // The timer's watch may be at it, or have looked just before it went down.
        lock (_gate) { Watch(); return Playing && !_fellLoading; }
    }

    // Restarts after a crash: a plug-in that takes the host down every time stops playback after a few, not in a loop forever.
    private const int MostRecoveries = 3;
    private int _recoveries;
    private DateTime _recoveredAt;
    /// <summary>It went down again before it had the plug-ins back: once more would end the same way, unless one is left out (<see cref="LeaveOut"/>).</summary>
    private volatile bool _fellLoading;
    /// <summary>Which plug-in that was is found out in a moment, and told with <see cref="LeaveOut"/> and <see cref="AfterCrash"/>.</summary>
    private volatile bool _awaitsWhy;
    /// <summary>When the last load began, and when one ended with the host going down.</summary>
    private DateTime _loadFrom, _loadFell;
    private static readonly TimeSpan WhyTakes = TimeSpan.FromSeconds(10);
    /// <summary>It went down as the plug-ins were loaded after a crash, and playback has not given up yet.</summary>
    public bool FellAgain => _fellLoading && GaveUpAfter == 0;
    /// <summary>So many times in a row the host went down until playback stopped (0: it goes on, or was started again since).</summary>
    public int GaveUpAfter { get; private set; }
    // An arrangement that failed to load is tried again when something changed, or after a while.
    private string? _failed;
    private DateTime _failedAt;
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(3);

    /// <summary>
    /// While playing, or with a plug-in window open: a change to the project's files (hits, chains, automation, sample boxes,
    /// samples) sends a new arrangement (an edited curve moves the window's knobs also while stopped). While playing a host that
    /// went down is restarted where it was.
    /// </summary>
    private void Watch()
    {
        if (_disposed || _busy || !Monitor.TryEnter(_gate)) return;
        string? trying = null;
        try
        {
            if (_disposed || _busy) return;
            bool playing, moved;
            double from;
            int stops, playsIn;
            DateTime idle;
            string? now;
            lock (_transport) { playing = _playing; playsIn = _playsIn; from = _lastPosition; stops = _stops; idle = _idleSince; now = _now; moved = _moved; }
            if (!playing)
            {
                RenderMissingNote();
                // Idle for a while: let the device go; the next Play opens it again (the plug-ins stay loaded).
                if (!_released && now is null && DateTime.UtcNow - idle > ReleaseAfter && Host.Running && AppSettings.Load().AudioDriver != "offline")
                {
                    _released = true;
                    Call(Ops.LiveRelease, null);
                }
            }
            if (_project is not { } p || _mix is not { } mix) return;
            _plugins.CloseGone(p);
            // A window that opened may have been first to start the next host, and to load it.
            bool crashed = !Host.Running || Host.Generation != _generation || playing && Host.Generation != playsIn;
            // Stopped: only what an open window shows, on an arrangement that is there already.
            if (!playing && (crashed || moved || _fingerprint.Length == 0 || !_plugins.HasWindows(p.OutDir))) return;
            if (crashed || moved)
            {
                if (crashed && !Recovering()) return;
                Open();
                Call(Ops.LiveMix, LiveMixOf(p, mix));
                try { if (_fingerprint != Fingerprint(p, mix)) Load(p, mix); }
                catch (PluginHostCrashedException) when (crashed) { _awaitsWhy = _fellLoading = true; throw; }
                StartHost(from, stops);
                return;
            }
            trying = Fingerprint(p, mix);
            if (trying == _fingerprint) { _failed = null; return; }
            if (trying == _failed && DateTime.UtcNow - _failedAt < RetryAfter) return;
            Load(p, mix);
            _failed = null;
        }
        // On a timer: whatever goes wrong here must not end the program.
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _failed = trying;
            _failedAt = DateTime.UtcNow;
            if (!_disposed) Error = e.Message;
        }
        finally { Monitor.Exit(_gate); }
    }

    /// <summary>Whether to start the crashed host again: not when it went down several times in a row, or as it loaded the plug-ins again.</summary>
    private bool Recovering()
    {
        if (_fellLoading && _awaitsWhy && DateTime.UtcNow - _loadFell < WhyTakes) return false;
        if (DateTime.UtcNow - _recoveredAt > TimeSpan.FromSeconds(60)) _recoveries = 0;
        if (_fellLoading || _recoveries >= MostRecoveries)
        {
            lock (_transport) { _playing = false; _now = null; _plays++; _idleSince = DateTime.UtcNow; }
            GaveUpAfter = _recoveries + 1;
            return false;
        }
        _recoveries++;
        _recoveredAt = DateTime.UtcNow;
        return true;
    }

    private WeakReference<object>? _hitsSeen;
    private int _hitsVersion;

    /// <summary>What an arrangement is made of: the project's saved files, its hits and its samples, and what the mix plays.</summary>
    private string Fingerprint(ProjectSession p, MixState mix)
    {
        var text = new StringBuilder(MixKey(mix)).Append('|').Append(p.OutDir);
        void File(string path)
        {
            var info = new FileInfo(path);
            text.Append('|').Append(Path.GetFileName(path)).Append(':');
            if (info.Exists) text.Append(info.LastWriteTimeUtc.Ticks).Append('/').Append(info.Length);
            text.Append('/').Append(AtomicFile.Version(path));
        }
        // refine.json and view.json are not here: they change with every fader and track height, and what they hold that is
        // heard (the lanes and their samples) is below.
        foreach (string name in (string[])[AutomationFile.DefaultName, ChainFile.DefaultName, ClipEndpoints.FileName, TrackGroups.FileName, MidiTracks.FileName, "timing.json"])
            File(Path.Combine(p.OutDir, name));
        File(Path.Combine(OsuEndpoints.WorkFolder(p), "settings.json"));
        if (OsuEndpoints.BaseMapOf(p) is { } map) File(map);        // the sample sets it is on, for the skin's hitnormals
        text.Append("|installed").Append(PluginList.Installed.Version).Append("|tried").Append(LeftOut.Version);
        text.Append("|chains").Append(ChainFile.Saves(ChainEndpoints.PathOf(p)));
        foreach (string lane in p.Instruments) text.Append('|').Append(lane).Append('=').AppendJoin(';', p.LaneSamples(lane).Files);
        foreach (var track in MidiTracks.Read(p).Tracks) if (track.Frozen) File(MidiTracks.FrozenPath(p, track.Id));
        // The hits are a new list after every edit.
        var hits = p.Hits;
        if (_hitsSeen is null || !_hitsSeen.TryGetTarget(out var seen) || !ReferenceEquals(seen, hits)) { _hitsSeen = new(hits); _hitsVersion++; }
        text.Append("|hits").Append(_hitsVersion).Append('/').Append(hits.Count);
        text.Append("|live").Append(Volatile.Read(ref _liveVersion));
        if (_light) text.Append("|light").AppendJoin(';', _plugins.Windows(p.OutDir).Order());
        return text.ToString();
    }

    /// <summary>What of the mix is in the arrangement itself, not a level: the mode, the stems that play, a sample on trial.</summary>
    private static string MixKey(MixState mix) => $"{mix.Mode}|{string.Join(',', mix.Stems.Keys.Order(StringComparer.Ordinal))}|{mix.Trial}";

    internal static LiveMix LiveMixOf(ProjectSession p, MixState mix, bool limit = true)
    {
        var stems = mix.Stems;
        // A track frozen the old way (its audio holds Main) plays as a stem, at its fader and its group's.
        var old = MidiTracks.Read(p).Tracks.Where(t => t.Frozen && !File.Exists(MidiTracks.FrozenPath(p, t.Id))).ToList();
        if (old.Count > 0)
        {
            stems = new(mix.Stems, StringComparer.OrdinalIgnoreCase);
            var groups = TrackGroups.Load(p);
            var settings = OsuEndpoints.SettingsOf(p);
            foreach (var track in old)
                stems[$"frozen:{track.Id}"] = track.Muted || mix.MutedLanes.Contains(track.Lane, StringComparer.OrdinalIgnoreCase) ? 0
                    : OsuEndpoints.SlotFor(p, settings, track.Lane).Sound.Level() * mix.Lanes.GetValueOrDefault(track.Lane, 1) * (TrackGroups.Of(groups, track.Lane) is { } own ? mix.Lanes.GetValueOrDefault(own.Key, 1) : 1) * mix.Pattern;
        }
        return new(mix.Master, mix.Song, mix.Pattern, stems, mix.Lanes, mix.MutedLanes, mix.Loop, mix.Metronome, mix.Pans, limit, Fill: !mix.Soloed, Speed: mix.Speed);
    }

    /// <summary>
    /// Freezes a MIDI track: the track alone (its instrument and devices with their automation, its volume and pan automation)
    /// rendered over the song into its frozen file on the host's own offline engine. Its fader, its group and Main stay live:
    /// they work on the frozen audio as they did on the instrument. Progress comes as <see cref="RenderProgress"/>;
    /// <paramref name="cancel"/> stops it at any point, and the frozen file from before stays.
    /// </summary>
    public void Freeze(ProjectSession p, string trackId, CancellationToken cancel = default)
    {
        cancel.ThrowIfCancellationRequested();
        _plugins.AwaitList(p, cancel);
        _plugins.KeepSettings(cancel);            // as open plug-in windows have them now
        int rate = SaneRate(AppSettings.Load().EngineRate);
        var tracks = MidiTracks.Load(p).Tracks;
        var track = tracks.FirstOrDefault(t => t.Id == trackId) ?? throw new InvalidOperationException("No such MIDI track.");
        string wav = MidiTracks.FrozenPath(p, trackId);
        Directory.CreateDirectory(Path.GetDirectoryName(wav)!);
        var alone = new MixState("pattern", null, false, 1, 0, 1, [], new() { [track.Lane] = 1 }, [], null);
        var arrangement = new ArrangementBuilder(p, alone, rate, ChainEndpoints.Read(p), AutomationOf(p)) { Solo = trackId, Cancel = cancel }.Build();
        if (arrangement.Lanes.Count == 0) throw new InvalidOperationException($"{track.Name} has no instrument to freeze.");
        // No limiter: the audio is as loud as the instrument plays, over full scale or not.
        var mix = new LiveMix(1, 0, 1, [], new() { [track.Lane] = 1 }, [], null, false, Limit: false);
        AtomicFile.Write(wav, temp => RenderInHost(new LiveRenderArgs(arrangement, mix, 0, p.Mix.DurationSeconds + 2, temp, SampleRate: rate), cancel));
        MidiTracks.DropFrozen(p, trackId, tracks);
    }

    /// <summary>Arrangements sent to the host, and how long the last one took (built here and loaded there), ms.</summary>
    public int Loads { get; private set; }
    public double LastLoadMs { get; private set; }

    /// <summary>Builds the host's arrangement from the project and sends it (the host keeps instances that did not change).</summary>
    private void Load(ProjectSession p, MixState mix)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // Before the build: an edit during it is seen as one after it. Kept only once the host has it: a load that fails is tried again.
            string made = Fingerprint(p, mix);
            _fingerprint = _loadedMix = "";
            _loadFrom = DateTime.UtcNow;
            double at;
            lock (_transport) at = _at;
            if (!Playing) Call(Ops.LiveAt, new LivePlayArgs(at));
            var live = LiveCurves(p);
            var builder = Builder(p, mix, _rate, live is not null);
            SendArrangement(LeftOut.Without(_light ? Light(builder.Build(), _plugins.Windows(p.OutDir)) : builder.Build()));
            LoadedSong = $"{mix.Mode}: {builder.SongFile ?? "none"}";
            _fingerprint = made;
            _loadedMix = MixKey(mix);
            _missing = (p, builder.MissingNotes);
        }
        catch (PluginHostCrashedException) { _loadFell = DateTime.UtcNow; throw; }
        finally { Loads++; LastLoadMs = clock.Elapsed.TotalMilliseconds; }
    }

    // ---- Room for an export ------------------------------------------------------------------

    /// <summary>
    /// Under _gate: an export has the memory, so the host holds only the plug-ins with an open window. The next Play, note or
    /// window loads the others again, and so does the end of the export.
    /// </summary>
    private volatile bool _light;
    /// <summary>Exports under way that asked for room. Not under _gate: an export neither begins nor ends behind a load, which takes as long as it takes.</summary>
    private int _rooms;

    /// <summary>Below this the host's plug-ins stay loaded during an export: little would be won.</summary>
    internal long RoomFrom { get; set; } = 2L << 30;
    /// <summary>The loading after an export (null: none was needed).</summary>
    internal Task? Restoring { get; private set; }
    /// <summary>Why the plug-ins stayed all the same during the last one (the tests).</summary>
    internal Exception? NoRoom { get; private set; }

    /// <summary>
    /// For the time of an export: playback's plug-ins, the song and the stems leave the host just before the first sound is
    /// rendered (an export where every sound is there already changes nothing), and come back in the background when this is
    /// disposed. Playing goes on undisturbed, and Play during the export works: after that they leave again only once nothing
    /// has played for <see cref="ReleaseAfter"/>.
    /// </summary>
    /// <param name="open">Whether the project is still the open one, asked at the end: a closed one is not loaded again.</param>
    /// <param name="cancel">The export's: it waits for no room any more.</param>
    public IDisposable MakeRoom(ProjectSession p, Func<bool> open, CancellationToken cancel = default)
    {
        Interlocked.Increment(ref _rooms);
        return new Room(this, p, open, cancel);
    }

    private sealed class Room : IDisposable
    {
        private readonly NativeEngine _engine;
        private readonly ProjectSession _project;
        private readonly Func<bool> _open;
        private readonly CancellationToken _cancel;
        /// <summary>The host playback's plug-ins were in as the export began (0: they were in none).</summary>
        private readonly int _held;
        private bool? _worth;
        private int _disposed;

        public Room(NativeEngine engine, ProjectSession project, Func<bool> open, CancellationToken cancel)
        {
            (_engine, _project, _open, _cancel) = (engine, project, open, cancel);
            int generation = Volatile.Read(ref engine._generation);
            _held = engine.Host.Running && engine.Host.Generation == generation ? generation : 0;
            engine._plugins.Rendering += Clear;
        }

        private void Clear()
        {
            bool first = _worth is null;
            if (_worth ??= _engine.Host.MemoryBytes >= _engine.RoomFrom) _engine.Unload(_project, atOnce: first, _cancel);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _engine._plugins.Rendering -= Clear;
            _engine.Leave(_project, _open, _held);
        }
    }

    private void Unload(ProjectSession p, bool atOnce, CancellationToken cancel)
    {
        bool Quiet() { lock (_transport) return !_playing && _now is null && (atOnce || DateTime.UtcNow - _idleSince > ReleaseAfter); }
        if (!Quiet()) return;
        while (!Monitor.TryEnter(_gate, 100)) if (cancel.IsCancellationRequested) return;
        try
        {
            // Another project's, or a host that holds nothing of ours: not this export's to change.
            if (_light || _disposed || _busy || !Quiet() || !ReferenceEquals(p, _project) || _mix is not { } mix || !Host.Running || Host.Generation != _generation) return;
            try
            {
                _light = true;
                Load(p, mix);
                // The output goes with them, as after a while of quiet: the host tidies its memory then.
                if (!Quiet()) return;
                _released = true;
                Call(Ops.LiveRelease, null);
            }
            // The export goes on without the room; what is missing is loaded at its end.
            catch (Exception e) when (e is PluginHostException or PluginHostCrashedException or IOException or InvalidOperationException) { NoRoom = e; }
        }
        finally { Monitor.Exit(_gate); }
    }

    private void Leave(ProjectSession p, Func<bool> open, int held)
    {
        // The host they were in was ended with a plug-in the export waited for, and the user did not: they come back too.
        bool Ended() => held > 0 && held == Host.Generation && Host.EndedByUser;
        if (Interlocked.Decrement(ref _rooms) > 0 || !_light && !Ended()) return;
        Restoring = Task.Run(() =>
        {
            try
            {
                lock (_gate)
                {
                    // Another export began, Play or a window loaded them already, or another project is here.
                    if (_rooms > 0 || _disposed || !ReferenceEquals(p, _project) || !open()) return;
                    if (!Ended())
                    {
                        if (!_light) return;
                        // A host that went down by itself is started by the next Play.
                        if (!Host.Running || Host.Generation != _generation) { _light = false; return; }
                    }
                    Prepare(p);
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException) { if (!_disposed) Error = e.Message; }
        });
    }

    /// <summary>The arrangement with only the plug-ins that have an open window (their knobs follow the playhead as before), without the song and stems.</summary>
    internal static LiveArrangement Light(LiveArrangement a, IReadOnlySet<(string Lane, string Device)> windows)
    {
        bool Stays(string owner, LiveDevice d) => windows.Contains((owner, d.Id));
        List<LiveCurve>? Curves(string owner, List<LiveCurve>? all) => all?.Where(c => windows.Contains((owner, c.Device))).ToList();
        LiveGroup Group(LiveGroup g, string owner) => g with { Devices = [.. g.Devices.Where(d => Stays(owner, d))], Curves = Curves(owner, g.Curves) };
        return a with
        {
            Song = null, Stems = [],
            Lanes = [.. a.Lanes.Select(l => l with
            {
                Devices = [.. l.Devices.Where(d => Stays(l.Id, d))], Instrument = l.Instrument is { } i && Stays(l.Id, i) ? i : null,
                Curves = Curves(l.Id, l.Curves), Audio = null,
            })],
            Groups = a.Groups?.Select(g => Group(g, g.Id)).ToList(),
            Main = a.Main is { } main ? Group(main, main.Id) : null,
        };
    }

    private ArrangementBuilder Builder(ProjectSession p, MixState mix, int rate, bool dragging = false, CancellationToken cancel = default)
    {
        // Before the chains are read: what is saved from here on is in the next arrangement, not surely in this one.
        long settings = _plugins.Settings.Taken;
        return new(p, mix, rate, ChainEndpoints.Read(p), AutomationOf(p)) { Dragging = dragging, Cancel = cancel, Settings = settings };
    }

    // ---- Notes of drum lanes' instruments that playback needs as files -------------------

    private (ProjectSession Project, List<ArrangementBuilder.MissingNote> Notes)? _missing;
    private readonly HashSet<string> _notesTried = new(StringComparer.OrdinalIgnoreCase);
    private Task? _noteTask;

    /// <summary>
    /// While stopped: renders one note a drum lane's pitched hits need (the instrument's own pitch plays until then),
    /// as the export does, in the background. Each is tried once.
    /// </summary>
    private void RenderMissingNote()
    {
        if (_missing is not { } missing || _noteTask is { IsCompleted: false } || !Host.Running) return;
        var next = missing.Notes.FirstOrDefault(n => !_notesTried.Contains(n.File));
        if (next is null) { _missing = null; return; }
        _notesTried.Add(next.File);
        _noteTask = Task.Run(() =>
        {
            try
            {
                ChainEndpoints.NoteFile(missing.Project, _plugins, next.Lane, render: true, time: next.Time, automation: next.Time is null ? null : AutomationOf(missing.Project));
                Interlocked.Increment(ref _liveVersion);
            }
            catch (Exception e) when (e is not OutOfMemoryException) { if (!_disposed) Error = e.Message; }
        });
    }

    /// <summary>What the host holds of what was sent: lane stamps and its revision, so an edit goes as the lanes that changed.</summary>
    private ArrangementDelta.Sent? _sent;
    /// <summary>Arrangements sent whole and as patches, and the bytes-saving lanes kept out of the last patch (the checks).</summary>
    public int FullSends { get; private set; }
    public int PatchSends { get; private set; }
    public int LastKeptLanes { get; private set; }

    private void SendArrangement(LiveArrangement arrangement)
    {
        var stamps = ArrangementDelta.LaneStamps(arrangement);
        long groups = ArrangementDelta.GroupsStamp(arrangement), fill = ArrangementDelta.FillStamp(arrangement);
        int generation = Host.Generation;
        var patch = ArrangementDelta.MakePatch(arrangement, stamps, groups, _sent, generation, fill);
        LiveLoadResult result;
        if (patch is not null)
        {
            try
            {
                result = Call<LiveLoadResult>(Ops.LiveLoad, patch, Slow);
                PatchSends++;
                LastKeptLanes = patch.KeepLanes?.Count ?? 0;
                _sent = new(stamps, groups, result.Revision, generation, fill);
                Without(result);
                return;
            }
            catch (PluginHostException e) when (e.Message.Contains(ArrangementDelta.NeedFull, StringComparison.Ordinal)) { /* the host holds something else: the whole one */ }
        }
        _sent = null;
        result = Call<LiveLoadResult>(Ops.LiveLoad, arrangement, Slow);
        FullSends++;
        LastKeptLanes = 0;
        _sent = new(stamps, groups, result.Revision, generation, fill);
        Without(result);

        // The host did not get these loaded and plays the rest: the next arrangement does not ask for them.
        void Without(LiveLoadResult result)
        {
            var now = (result.LeftOut ?? []).Where(x => LeftOutPlugins.Find(arrangement, x.Lane, x.Device) is { } d && LeftOut.Add(x.Lane, d, x.Why)).ToList();
            if (now.Count > 0) Failed?.Invoke(now);
        }
    }

    /// <summary>Plug-ins that could not be loaded: playback goes without them (not on the UI thread).</summary>
    public event Action<IReadOnlyList<LeftOut>>? Failed;

    /// <summary>
    /// Everything heard, rendered as playback plays it (the lanes' chains and automation, MIDI tracks,
    /// Main, pans, levels, mutes and solos) on the host's own offline engine, from the start to the
    /// end of the song into a WAV at the rate playback runs at; playback on the real output goes on.
    /// Nothing limits it (the caller does, once, on the whole song). <paramref name="cancel"/> stops it at any point.
    /// </summary>
    public void RenderSong(ProjectSession p, MixState mix, string wav, CancellationToken cancel = default)
    {
        cancel.ThrowIfCancellationRequested();
        _plugins.AwaitList(p, cancel);
        _plugins.KeepSettings(cancel);            // as open plug-in windows have them now
        int rate = SaneRate(AppSettings.Load().EngineRate);
        double seconds = p.Mix.DurationSeconds + 2;           // tails ring out
        var renderMix = LiveMixOf(p, mix with { Loop = null, Metronome = false, Speed = 1 }, limit: false);
        LiveArrangement? own = null;
        lock (_gate)
        {
            ThrowIfBusy();
            // Stopped, with playback's engine in the host: render on it at its own rate (its plug-ins are
            // not loaded a second time); the next Play opens the output again. Playing: a separate engine.
            if (!Playing && Host.Running && _rate > 0 && Host.Generation == _generation)
            {
                own = Builder(p, mix, _rate, cancel: cancel).Build();
                _busy = true;
            }
        }
        if (own is null)
        {
            Render(Builder(p, mix, rate, cancel: cancel).Build(), onLive: false);
            return;
        }
        // The engine's lock is not held over the minutes this takes: the app asks for its status, and Play says why it waits.
        try { Render(own, onLive: true); }
        finally
        {
            lock (_gate)
            {
                // Done or not, the render's arrangement is in the host and the output is let go: the next Play sends and opens ours.
                Forget();
                _released = true;
                Idle();
                _busy = false;
            }
        }

        void Render(LiveArrangement arrangement, bool onLive) =>
            RenderInHost(new LiveRenderArgs(arrangement, renderMix, 0, seconds, wav, OnLive: onLive, SampleRate: rate), cancel);
    }

    /// <summary>How far a render or bounce in the host is (0..1), from its progress events.</summary>
    public event Action<double>? RenderProgress;

    private void RenderInHost(LiveRenderArgs args, CancellationToken cancel) =>
        _plugins.Stoppable(name => Host.CallAsync(Ops.LiveRender, args with { Name = name }, TimeSpan.FromSeconds(1800), cancel), cancel);

    private sealed record Curves(string Project, AutomationFile File);
    private volatile Curves? _live;
    private int _liveVersion;

    /// <summary>
    /// An automation edit still being dragged: playback follows this in-memory curve (null: the file again) without the
    /// editor writing automation.json on every pointer move. The caller saves the file once, on release.
    /// </summary>
    public void SetLiveAutomation(AutomationFile? file, ProjectSession? project = null)
    {
        _live = file is null || project is null ? null : new(project.OutDir, file);
        Interlocked.Increment(ref _liveVersion);
    }

    private AutomationFile? LiveCurves(ProjectSession p) => _live is { } live && live.Project == p.OutDir ? live.File : null;
    private AutomationFile AutomationOf(ProjectSession p) => LiveCurves(p) ?? AutomationEndpoints.Read(p);

    /// <summary>An ASIO driver's sample rates and buffer sizes (asked of the plug-in host, which owns the driver).</summary>
    public AsioInfo AsioInfo(string driver) => Call<AsioInfo>(Ops.AsioInfo, new AsioArgs(driver), TimeSpan.FromSeconds(15));

    /// <summary>Opens the ASIO driver's own control panel.</summary>
    public void ShowAsioPanel(string driver) => Call<object>(Ops.AsioPanel, new AsioArgs(driver), TimeSpan.FromSeconds(30));

    /// <summary>The outputs Settings offers: WASAPI endpoints (and the default) and ASIO drivers.</summary>
    public static OutputDevices Devices()
    {
        using var devices = new MMDeviceEnumerator();
        var wasapi = devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).Select(d => d.FriendlyName).ToList();
        string fallback = "";
        try { fallback = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).FriendlyName; }
        catch (System.Runtime.InteropServices.COMException) { /* no output at all */ }
        string[] asio;
        try { asio = AsioOut.GetDriverNames(); }
        catch (Exception e) when (e is not OutOfMemoryException) { asio = []; }
        return new OutputDevices(wasapi, asio, fallback);
    }

    public void Dispose()
    {
        _disposed = true;
        _watch.Dispose();
        // A watch under way ends first (it could open the output again after this closed it), but the app does not wait long to close.
        bool held = Monitor.TryEnter(_gate, TimeSpan.FromSeconds(2));
        try { if (Host.Running) Call(Ops.LiveClose, null); }
        catch (Exception e) when (e is PluginHostException or PluginHostCrashedException) { /* going anyway */ }
        finally { if (held) Monitor.Exit(_gate); }
    }
}
