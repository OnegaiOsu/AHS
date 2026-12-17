using HSAssist.Core.Drums;
using System.Security.Cryptography;
using System.Text;
using HSAssist.Core.Audio;
using HSAssist.Core.Automation;
using HSAssist.Core.Refinement;
using HSAssist.Plugins;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace HSAssist.Server.Playback;

/// <summary>What the arrangement plays, as the UI's mixer has it: mode, loop, click, gains (already squared) and mutes.</summary>
public sealed record MixState(
    string Mode, double[]? Loop, bool Metronome,
    double Master, double Song, double Pattern,
    Dictionary<string, double> Stems, Dictionary<string, double> Lanes, List<string> MutedLanes,
    TrialRef? Trial, Dictionary<string, double>? Pans = null);

/// <summary>What the engine is doing, for the transport and status bar (the /api/engine JSON).</summary>
public sealed record EngineStatus(bool Playing, double Position, string? Now, string? NowTag, EngineOutput Output,
                                  double PluginLatencyMs, double Cpu, double CpuPeak, Dictionary<string, double> DeviceCpu, string? Error)
{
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
    private readonly object _gate = new();
    private readonly Timer _watch;
    private ProjectSession? _project;
    /// <summary>What the last arrangement played as the song (the checks).</summary>
    public string? LoadedSong { get; private set; }
    private MixState? _mix;
    private string _fingerprint = "";
    private int _rate;
    private int _generation;
    private bool _playing;
    private double _lastPosition;
    private string? _now, _nowTag;
    private string? _error;
    private DateTime _errorAt;
    /// <summary>A message for the status bar, shown for a while (a recovered crash is not an error forever).</summary>
    private string? Error
    {
        get => _error is not null && DateTime.UtcNow - _errorAt < TimeSpan.FromSeconds(15) ? _error : null;
        set { _error = value; _errorAt = DateTime.UtcNow; }
    }
    private LiveState? _last;
    /// <summary>When the last sound stopped: the device is let go after a while (other programs can use it).</summary>
    private DateTime _idleSince = DateTime.MaxValue;
    public static readonly TimeSpan ReleaseAfter = TimeSpan.FromSeconds(20);
    private bool _released;

    public NativeEngine(PluginService plugins)
    {
        _plugins = plugins;
        _plugins.Host.HostStopped += () => { if (_playing) Error = "The plug-in host stopped (a plug-in crashed?); playback restarts where it was."; };
        _plugins.Host.HostEvent += (name, message) =>
        {
            if (name == Ops.Progress && (double?)message["fraction"] is { } fraction) RenderProgress?.Invoke(fraction);
        };
        _watch = new Timer(_ => Watch(), null, 250, 250);
    }

    private PluginHostClient Host => _plugins.Host;
    private static readonly TimeSpan Quick = TimeSpan.FromSeconds(10), Slow = TimeSpan.FromSeconds(120);

    private T Call<T>(string op, object? args, TimeSpan? timeout = null) =>
        Host.CallAsync<T>(op, args, timeout ?? Quick).GetAwaiter().GetResult();

    private void Call(string op, object? args, TimeSpan? timeout = null) =>
        Host.CallAsync(op, args, timeout ?? Quick).GetAwaiter().GetResult();

    /// <summary>Opens the host's output (again after a host restart or a Settings change).</summary>
    private void Open()
    {
        _released = false;
        _idleSince = DateTime.MaxValue;
        var s = AppSettings.Load();
        var opened = Call<LiveOpenResult>(Ops.LiveOpen, new LiveOutput(s.AudioDriver, s.AudioDevice, s.AudioLatencyMs, s.AudioBufferFrames, s.AudioSampleRate), TimeSpan.FromSeconds(30));
        if (opened.SampleRate != _rate || _generation != Host.Generation) { _fingerprint = ""; _sent = null; }
        _rate = opened.SampleRate;
        _generation = Host.Generation;
    }

    public EngineStatus State()
    {
        LiveState? state = null;
        try { if (Host.Running) state = Call<LiveState>(Ops.LiveState, null); }
        catch (Exception e) when (e is PluginHostException or PluginHostCrashedException) { /* reported below */ }
        if (state is not null)
        {
            _last = state;
            if (_now == "song" && !state.Playing) { _now = null; _playing = false; }
            if (_now is "sample" or "clips" && !state.Previewing) { _now = null; _nowTag = null; }
            if (state.Playing) _lastPosition = state.Position;
        }
        var s = _last;
        return new EngineStatus(
            Playing: state?.Playing == true,
            Position: state?.Position ?? _lastPosition,
            Now: _now,
            NowTag: _nowTag,
            Output: new EngineOutput(s?.Output ?? "", s?.SampleRate ?? 0, s is { SampleRate: > 0 } ? s.OutputLatencyFrames * 1000.0 / s.SampleRate : 0),
            PluginLatencyMs: s is { SampleRate: > 0 } ? s.PluginLatencyFrames * 1000.0 / s.SampleRate : 0,
            Cpu: s?.CpuPercent ?? 0,
            CpuPeak: s?.PeakCpuPercent ?? 0,
            DeviceCpu: s?.DeviceCpu ?? [],
            Error: Error ?? s?.Error)
        {
            Meters = state?.Meters ?? [], Late = state?.Late ?? 0, Overrun = state?.Overrun ?? 0, MaxGapMs = state?.MaxGapMs ?? 0,
            Gc0 = state?.Gc0 ?? 0, Gc2 = state?.Gc2 ?? 0,
        };
    }

    public void Play(ProjectSession p, double from, MixState mix)
    {
        int stops = Volatile.Read(ref _stops);
        lock (_gate)
        {
            Error = null;
            var before = _mix;
            bool sameProject = ReferenceEquals(_project, p);
            _project = p;
            _mix = mix;
            Open();
            // The arrangement is already in the host unless the project, its files, or what the mix
            // plays (mode, stems, trial sample) changed: a seek, a loop or a replay starts at once.
            if (!sameProject || _fingerprint != Fingerprint(p) || before is null || before.Mode != mix.Mode
                || before.Trial != mix.Trial || !SameKeys(before.Stems, mix.Stems))
                Load(p, mix);
            Call(Ops.LiveMix, LiveMixOf(p, mix));
            if (Volatile.Read(ref _stops) != stops) return;      // stopped while this was loading
            Call(Ops.LivePlay, new LivePlayArgs(from));
            _playing = true;
            _now = "song";
            _nowTag = null;
            _lastPosition = from;
        }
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
            _project = p;
            _mix ??= new MixState("layered", null, false, 0.72, 1, 0.9, [], [], [], null);
            if (Host.Running && Host.Generation == _generation && _fingerprint == Fingerprint(p)) return;
            Open();
            Load(p, _mix);
            Call(Ops.LiveMix, LiveMixOf(p, _mix));
            _idleSince = DateTime.UtcNow;
        }
    }

    /// <summary>Levels, mutes, loop and click while playing; a changed trial sample sends new hits.</summary>
    public void SetMix(ProjectSession? p, MixState mix)
    {
        lock (_gate)
        {
            if (!Host.Running || p is null) { _mix = mix; return; }
            bool rebuild = _mix?.Trial != mix.Trial || _mix?.Mode != mix.Mode || !SameKeys(_mix?.Stems, mix.Stems);
            _mix = mix;
            // The song is left out of the arrangement while a stem plays it: a change of mode or stems
            // rebuilds it also while stopped, or a bounce (or the next Play) would keep the old one.
            if (rebuild && (_playing || _project is not null)) Load(p, mix);
            Call(Ops.LiveMix, LiveMixOf(p, mix));
        }
    }

    private static bool SameKeys(Dictionary<string, double>? a, Dictionary<string, double> b) =>
        a is not null && a.Count == b.Count && a.Keys.All(b.ContainsKey);

    private int _stops;

    /// <summary>
    /// Stop at once: not behind a load or an edit holding the engine (the host answers Stop on its
    /// pipe thread). A Play still loading when Stop comes does not start.
    /// </summary>
    public void Stop()
    {
        Interlocked.Increment(ref _stops);
        _playing = false;
        _now = null;
        _idleSince = DateTime.UtcNow;
        if (Host.Running) Call(Ops.LiveStop, null);
    }

    /// <summary>The engine call waiting now, if any, and since when (a freeze report).</summary>
    public IReadOnlyList<(string Op, double Seconds)> Waiting => _plugins.Host.Waiting;

    /// <summary>Plays the loaded arrangement into a file (the engine must be the offline one: checks and tests).</summary>
    public void Bounce(double from, double seconds, string output)
    {
        lock (_gate) Call(Ops.LiveBounce, new LiveBounceArgs(from, seconds, output), TimeSpan.FromSeconds(600));
    }

    /// <summary>One sample once (a preview), through its sample box when given.</summary>
    public void Preview(string path, double startMs, double endMs, double gainDb, string tag)
    {
        lock (_gate)
        {
            Open();
            _playing = false;
            string file = Decoded(path, 1);
            int start = (int)(startMs / 1000 * _rate), end = endMs > 0 ? (int)(endMs / 1000 * _rate) : 0;
            Call(Ops.LivePreview, new LivePreviewArgs(file, start, end, (float)Math.Pow(10, gainDb / 20)));
            _idleSince = DateTime.UtcNow;
            _now = "sample";
            _nowTag = tag;
        }
    }

    /// <summary>
    /// Notes on a MIDI track's instrument now (a chord as it is drawn): over playback, or alone when
    /// stopped (the arrangement is loaded first if it changed).
    /// </summary>
    public void PreviewNotes(ProjectSession p, string lane, int[] pitches, double velocity, double seconds)
    {
        if (_playing && Host.Running)
        {
            // Over playback: nothing to prepare, so no wait behind an arrangement being sent.
            Call(Ops.LiveNotes, new LiveNotesArgs(lane, pitches, (float)velocity, seconds));
            return;
        }
        lock (_gate)
        {
            if (!_playing) { Prepare(p); Open(); }
            Call(Ops.LiveNotes, new LiveNotesArgs(lane, pitches, (float)velocity, seconds));
            _idleSince = DateTime.UtcNow;
        }
    }

    /// <summary>A sample over what is playing (a recorded tap heard at once); playback goes on.</summary>
    public void PreviewOver(string path, double startMs, double endMs, double gainDb)
    {
        // No engine lock: a tap must not wait for an arrangement being sent (the host answers it at once on its pipe thread).
        if (!Host.Running) return;
        int rate = _rate;
        string file = Decoded(path, 1);
        int start = (int)(startMs / 1000 * rate), end = endMs > 0 ? (int)(endMs / 1000 * rate) : 0;
        Call(Ops.LivePreview, new LivePreviewArgs(file, start, end, (float)Math.Pow(10, gainDb / 20), Over: true));
    }

    /// <summary>Now rather than at the next watch: an edit while playing is sent at once.</summary>
    public void Sync() => Watch();

    /// <summary>
    /// While playing: a change to the project's files (hits, chains, automation, sample boxes, samples)
    /// sends a new arrangement, and a stopped host is restarted where it was.
    /// </summary>
    private void Watch()
    {
        if (!Monitor.TryEnter(_gate)) return;
        try
        {
            if (!_playing)
            {
                // Idle for a while: let the device go; the next Play opens it again (the plug-ins stay loaded).
                if (!_released && _now is null && DateTime.UtcNow - _idleSince > ReleaseAfter && Host.Running && AppSettings.Load().AudioDriver != "offline")
                {
                    Call(Ops.LiveRelease, null);
                    _released = true;
                }
                return;
            }
            if (_project is not { } p || _mix is not { } mix) return;
            if (!Host.Running || Host.Generation != _generation)
            {
                double from = _lastPosition;
                Open();
                Load(p, mix);
                Call(Ops.LiveMix, LiveMixOf(p, mix));
                Call(Ops.LivePlay, new LivePlayArgs(from));
                return;
            }
            if (Fingerprint(p) != _fingerprint) Load(p, mix);
        }
        catch (Exception e) when (e is PluginHostException or PluginHostCrashedException or InvalidOperationException or IOException)
        {
            Error = e.Message;
        }
        finally { Monitor.Exit(_gate); }
    }

    /// <summary>What the arrangement is made of: the project's saved files and its hits.</summary>
    private string Fingerprint(ProjectSession p)
    {
        var text = new StringBuilder();
        // view.json (track heights) changes nothing heard.
        foreach (var f in Directory.EnumerateFiles(p.OutDir, "*.json").Where(f => !f.EndsWith("view.json", StringComparison.OrdinalIgnoreCase)).Order())
            text.Append(f).Append(File.GetLastWriteTimeUtc(f).Ticks).Append('|');
        var hits = p.Hits;
        text.Append(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(hits)).Append(':').Append(hits.Count);
        text.Append("|live").Append(_liveVersion);
        return text.ToString();
    }

    private LiveMix LiveMixOf(ProjectSession p, MixState mix)
    {
        // A frozen MIDI track plays its audio as a stem, at its fader and the lanes' bus (Main's box).
        var stems = new Dictionary<string, double>(mix.Stems, StringComparer.OrdinalIgnoreCase);
        var frozenGroups = TrackGroups.Load(p);
        foreach (var track in MidiTracks.Load(p).Tracks.Where(t => t.Frozen && t.Id != _rendering))
            stems[$"frozen:{track.Id}"] = track.Muted || mix.MutedLanes.Contains(track.Lane, StringComparer.OrdinalIgnoreCase) ? 0
                : mix.Lanes.GetValueOrDefault(track.Lane, 1) * (TrackGroups.Of(frozenGroups, track.Lane) is { } own ? mix.Lanes.GetValueOrDefault(own.Key, 1) : 1) * mix.Pattern;
        return new(mix.Master, mix.Song, mix.Pattern, stems, mix.Lanes, mix.MutedLanes, mix.Loop, mix.Metronome, mix.Pans);
    }

    /// <summary>The MIDI track being frozen: its instrument plays, not its frozen audio.</summary>
    private string? _rendering;

    /// <summary>
    /// Freezes a MIDI track: the track alone (its instrument, devices with their automation, pan, Main's
    /// devices and automation; not its fader) rendered over the song into its frozen file on the host's
    /// own offline engine. Progress comes as <see cref="RenderProgress"/>; <see cref="CancelRender"/> stops it.
    /// </summary>
    public void Freeze(ProjectSession p, string trackId)
    {
        var track = MidiTracks.Load(p).Tracks.FirstOrDefault(t => t.Id == trackId) ?? throw new InvalidOperationException("No such MIDI track.");
        string wav = MidiTracks.FrozenPath(p, trackId), temp = wav + ".part";
        Directory.CreateDirectory(Path.GetDirectoryName(wav)!);
        var others = p.Instruments.Concat(MidiTracks.Load(p).Tracks.Where(t => t.Id != trackId).Select(t => t.Lane)).ToList();
        var alone = new MixState("pattern", null, false, 1, 0, 1, [], new() { [track.Lane] = 1 }, others, null);
        LiveArrangement arrangement;
        lock (_gate)
        {
            int was = _rate;
            _rate = 48000;
            _rendering = trackId;
            try { arrangement = Arrangement(p, alone, 48000); }
            finally { _rate = was; _rendering = null; }
        }
        var mix = new LiveMix(1, 0, 1, [], new() { [track.Lane] = 1 }, others, null, false);
        Host.CallAsync(Ops.LiveRender, new LiveRenderArgs(arrangement with { Stems = [] }, mix, 0, p.Mix.DurationSeconds + 2, temp), TimeSpan.FromSeconds(1800))
            .GetAwaiter().GetResult();
        File.Move(temp, wav, overwrite: true);
    }

    /// <summary>Builds the host's arrangement from the project and sends it (the host keeps instances that did not change).</summary>
    /// <summary>Arrangements sent to the host, and how long the last one took (built here and loaded there), ms.</summary>
    public int Loads { get; private set; }
    public double LastLoadMs { get; private set; }

    private void Load(ProjectSession p, MixState mix)
    {
        var loadClock = System.Diagnostics.Stopwatch.StartNew();
        try { LoadArrangement(p, mix); }
        finally { Loads++; LastLoadMs = loadClock.Elapsed.TotalMilliseconds; }
    }

    private void LoadArrangement(ProjectSession p, MixState mix)
    {
        _fingerprint = Fingerprint(p);
        var arrangement = Arrangement(p, mix, _rate);
        SendArrangement(arrangement);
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
        long groups = ArrangementDelta.GroupsStamp(arrangement);
        int generation = Host.Generation;
        var patch = ArrangementDelta.MakePatch(arrangement, stamps, groups, _sent, generation);
        LiveLoadResult result;
        if (patch is not null)
        {
            try
            {
                result = Call<LiveLoadResult>(Ops.LiveLoad, patch, Slow);
                PatchSends++;
                LastKeptLanes = patch.KeepLanes?.Count ?? 0;
                _sent = new(stamps, groups, result.Revision, generation);
                return;
            }
            catch (PluginHostException e) when (e.Message.Contains(ArrangementDelta.NeedFull, StringComparison.Ordinal)) { /* the host holds something else: the whole one */ }
        }
        _sent = null;
        result = Call<LiveLoadResult>(Ops.LiveLoad, arrangement, Slow);
        FullSends++;
        LastKeptLanes = 0;
        _sent = new(stamps, groups, result.Revision, generation);
    }

    /// <summary>
    /// Everything heard, rendered as playback plays it (the lanes' chains and automation, MIDI tracks,
    /// Main, pans, levels, mutes and solos) on the host's own offline engine, from the start to the
    /// end of the song into a WAV at <paramref name="rate"/>; playback on the real output goes on.
    /// </summary>
    public void RenderSong(ProjectSession p, MixState mix, string wav, int rate = 48000)
    {
        double seconds = p.Mix.DurationSeconds + 2;           // tails ring out
        var renderMix = LiveMixOf(p, mix with { Loop = null, Metronome = false });
        lock (_gate)
        {
            // Stopped, with playback's engine in the host: render on it at its own rate (its plug-ins are
            // not loaded a second time); the next Play opens the output again. Playing: a separate engine.
            if (!_playing && Host.Running && _rate > 0 && Host.Generation == _generation)
            {
                var arrangement = Arrangement(p, mix, _rate);
                Host.CallAsync(Ops.LiveRender, new LiveRenderArgs(arrangement, renderMix, 0, seconds, wav, OnLive: true), TimeSpan.FromSeconds(1800))
                    .GetAwaiter().GetResult();
                _released = true;
                _idleSince = DateTime.UtcNow;
                _fingerprint = "";          // the render's arrangement is in the host now: the next Play sends playback's
                return;
            }
        }
        LiveArrangement separate;
        lock (_gate)
        {
            int was = _rate;
            _rate = rate;
            try { separate = Arrangement(p, mix, rate); }
            finally { _rate = was; }
        }
        Host.CallAsync(Ops.LiveRender, new LiveRenderArgs(separate, renderMix, 0, seconds, wav), TimeSpan.FromSeconds(1800))
            .GetAwaiter().GetResult();
    }

    /// <summary>How far a render or bounce in the host is (0..1), from its progress events.</summary>
    public event Action<double>? RenderProgress;

    /// <summary>Stops the render or bounce running in the host (it fails with "Stopped.").</summary>
    public void CancelRender()
    {
        try { if (Host.Running) Call(Ops.CancelRender, null); }
        catch (Exception e) when (e is PluginHostException or PluginHostCrashedException) { /* nothing running */ }
    }

    private LiveArrangement Arrangement(ProjectSession p, MixState mix, int rate)
    {
        _memo = new(StringComparer.OrdinalIgnoreCase);
        try { return BuildArrangement(p, mix, rate); }
        finally { _memo = null; }
    }

    private AutomationFile? _liveAutomation;
    private string? _liveFor;
    private int _liveVersion;

    /// <summary>
    /// An automation edit still being dragged: playback follows this in-memory curve (null: the file again) without the
    /// editor writing automation.json on every pointer move. The caller saves the file once, on release.
    /// </summary>
    public void SetLiveAutomation(AutomationFile? file, ProjectSession? project = null)
    {
        _liveAutomation = file;
        _liveFor = file is null ? null : project?.OutDir;
        Interlocked.Increment(ref _liveVersion);
    }

    /// <summary>While an arrangement is built: each sample file is looked up (its decoded copy, whether it exists) once, not once per hit.</summary>
    private Dictionary<string, string?>? _memo;

    /// <summary>chains.json parsed again only when the file changed (it is megabytes of plug-in states); read-only here.</summary>
    private (string Stamp, ChainFile File)? _chainsCache;

    private ChainFile CachedChains(ProjectSession p) => CachedChains(ChainEndpoints.PathOf(p), ref _chainsCache);

    /// <summary>A project without a chains.json (a new one) has no chains: empty, and nothing cached until the file exists.</summary>
    internal static ChainFile CachedChains(string path, ref (string Stamp, ChainFile File)? cache)
    {
        var info = new FileInfo(path);
        if (!info.Exists) { cache = null; return ChainFile.Load(path); }
        string stamp = $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        if (cache is { } c && c.Stamp == stamp) return c.File;
        var file = ChainFile.Load(path);
        cache = (stamp, file);
        return file;
    }

    private LiveArrangement BuildArrangement(ProjectSession p, MixState mix, int rate)
    {
        var chains = CachedChains(p);
        var automation = (_liveFor == p.OutDir ? _liveAutomation : null) ?? AutomationFile.Load(Path.Combine(p.OutDir, AutomationFile.DefaultName));
        var clips = ClipEndpoints.Load(p);
        var laneIds = p.Instruments.ToList();
        // Main, as in a DAW: one device chain on every lane and group summed (the host runs it after them);
        // its automation rides on every lane's and its devices' parameters are set as hits start.
        // Groups: a group with devices is a bus (its lanes are summed, its devices run on the sum, Main'"'"'s devices follow them);
        // a group without any only carries its level. A track being frozen is rendered alone, outside its group.
        var groupsNow = _rendering is null ? TrackGroups.Load(p) : [];
        string? GroupKeyOf(string lane) => TrackGroups.Of(groupsNow, lane)?.Key;
        bool Bussed(string? key) => key is not null && chains.Of(key).Devices.Any(d => LaneChain.Installed(d));
        var mainChain = chains.Of(MainTrack.Id);
        var mainDevices = mainChain.Devices.Where(d => LaneChain.Installed(d)).Select(d => new LiveDevice(d.Id, d.Path, d.ClassId, d.State, d.Bypass)).ToList();
        var mainActive = mainChain.Active.Select(d => d.Id).ToHashSet();
        bool mainChained = mainChain.Active.Count > 0;
        var lanes = laneIds.Select(id =>
        {
            var chain = chains.Of(id);
            var devices = chain.Devices.Where(d => LaneChain.Installed(d))
                .Select(d => new LiveDevice(d.Id, d.Path, d.ClassId, d.State, d.Bypass)).ToList();
            var instrument = chain.Instrument is { } i && LaneChain.Installed(i) ? new LiveDevice(i.Id, i.Path, i.ClassId, i.State, i.Bypass) : null;
            return new LiveLane(id, devices, instrument, chain.Note, chain.LengthSeconds, GroupKeyOf(id));
        }).ToList();

        string? song = mix.Mode == "pattern" ? null
            : p.PlaybackAudio(mix.Mode == "replaced" ? "nodrums" : "song") is { } s ? Decoded(s.Path, s.Gain) : null;
        LoadedSong = $"{mix.Mode}: {song ?? "none"}";
        var stems = mix.Stems.Keys.Select(name => p.PlaybackAudio(name) is { } a ? new LiveTrack(name, Decoded(a.Path, a.Gain)) : null)
            .OfType<LiveTrack>().ToList();

        var hits = new List<LiveHit>();
        if (mix.Mode != "original")
        {
            var laneFiles = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
            IReadOnlyList<string> FilesOf(string id) => laneFiles.TryGetValue(id, out var f) ? f : laneFiles[id] = p.LaneSamples(id).Files;
            List<HSAssist.Core.Drums.DrumHit> all;
            try { all = [.. p.Hits]; }
            catch (InvalidOperationException) { all = [.. p.Hits]; }      // changed while copying: once more
            foreach (var hit in all)
            {
                if (hit.Silent) continue;
                string lane = hit.Instrument ?? LaneTypes.SampleLaneOf(hit.Lane);
                int index = laneIds.FindIndex(id => id.Equals(lane, StringComparison.OrdinalIgnoreCase));
                if (index < 0) continue;
                var chain = chains.Of(lane);
                var values = MainTrack.Combine(automation.At(lane, hit.OutputTime), automation.At(MainTrack.Id, hit.OutputTime));
                // osu! applies a hit's volume to the finished file: on a lane with plug-ins it goes after
                // the chain (a limiter or compressor must not undo it); velocity stays before, as playing.
                float volume = (float)(0.995 * Math.Pow(values.Volume / 100, 1.5) + 0.005);
                bool chained = chain.Active.Count > 0 || chain.Instrument is { Bypass: false } || mainChained;
                float gain = (float)(0.25 + 0.75 * hit.Velocity) * (chained ? 1 : volume);
                float post = chained ? volume : 1;
                float left = (float)Math.Min(1, 1 - values.Pan), right = (float)Math.Min(1, 1 + values.Pan);
                double step = Math.Pow(2, values.Pitch / 12);
                var activeIds = chain.Active.Select(d => d.Id).ToHashSet();       // plug-ins and built-ins (the host sets both per hit)
                var parameters = automation.DeviceValuesAt(lane, hit.OutputTime).Where(kv => activeIds.Contains(kv.Key.Split(':')[0]))
                    .Concat(automation.DeviceValuesAt(MainTrack.Id, hit.OutputTime).Where(kv => mainActive.Contains(kv.Key.Split(':')[0])))
                    .ToDictionary(kv => kv.Key, kv => kv.Value);
                if (chain.Instrument is { Bypass: false } && LaneChain.Installed(chain.Instrument))
                {
                    hits.Add(new(hit.OutputTime, index, null, 0, 0, gain * left, gain * right, step, (float)chain.Velocity, parameters, PostGain: post));
                    continue;
                }
                bool trial = mix.Trial?.Lane == lane;
                var files = trial ? [mix.Trial!.Path] : MixRenderer.SamplesFor(hit, lane, FilesOf);
                var box = trial ? null : clips.GetValueOrDefault(lane);
                foreach (string file in files)
                {
                    if (!ExistsMemo(file)) continue;
                    string decoded;
                    try { decoded = Decoded(file, 1); }
                    catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException) { continue; }
                    int start = box is null ? 0 : (int)(Math.Max(0, box.StartMs) / 1000 * rate);
                    int end = box is null || box.EndMs <= 0 ? 0 : (int)(box.EndMs / 1000 * rate);
                    float g = gain * (box is null ? 1 : (float)Math.Pow(10, box.GainDb / 20));
                    hits.Add(new(hit.OutputTime, index, decoded, start, end, g * left, g * right, step, (float)hit.Velocity, parameters, PostGain: post));
                }
            }
        }
        // MIDI tracks: lanes whose instrument plays each note at its own pitch, length and velocity.
        foreach (var track in MidiTracks.Load(p).Tracks)
        {
            // Frozen: its audio plays as a stem (its instrument is not loaded).
            if (track.Frozen && track.Id != _rendering)
            {
                string frozen = MidiTracks.FrozenPath(p, track.Id);
                if (File.Exists(frozen)) stems.Add(new LiveTrack($"frozen:{track.Id}", Decoded(frozen, 1)));
                continue;
            }
            var chain = chains.Of(track.Lane);
            if (chain.Instrument is not { } instrument || !LaneChain.Installed(instrument)) continue;
            var devices = chain.Devices.Where(d => LaneChain.Installed(d))
                .Select(d => new LiveDevice(d.Id, d.Path, d.ClassId, d.State, d.Bypass)).ToList();
            lanes.Add(new LiveLane(track.Lane, devices, new LiveDevice(instrument.Id, instrument.Path, instrument.ClassId, instrument.State, instrument.Bypass), Group: GroupKeyOf(track.Lane)));
            if (track.Muted) continue;
            int index = lanes.Count - 1;
            var trackActive = chain.Active.Select(d => d.Id).Append(instrument.Id).ToHashSet();
            foreach (var n in MidiTracks.Played(track))
            {
                // The track's automation as a lane's: volume after the instrument, pan (box plus curves),
                // pitch in whole semitones, and its devices' and instrument's parameter curves; Main's on top.
                var values = MainTrack.Combine(automation.At(track.Lane, n.Time), automation.At(MainTrack.Id, n.Time));
                float volume = (float)(0.995 * Math.Pow(values.Volume / 100, 1.5) + 0.005);
                int pitch = Math.Clamp(n.Pitch + (int)Math.Round(values.Pitch), 0, 127);
                var parameters = automation.DeviceValuesAt(track.Lane, n.Time).Where(kv => trackActive.Contains(kv.Key.Split(':')[0]))
                    .Concat(automation.DeviceValuesAt(MainTrack.Id, n.Time).Where(kv => mainActive.Contains(kv.Key.Split(':')[0])))
                    .ToDictionary(kv => kv.Key, kv => kv.Value);
                hits.Add(new(n.Time, index, null, 0, 0, (float)Math.Min(1, 1 - values.Pan), (float)Math.Min(1, 1 + values.Pan), 1, (float)n.Velocity,
                             parameters.Count > 0 ? parameters : null, pitch, n.Length, PostGain: volume));
            }
        }
        var buses = groupsNow.Where(g => lanes.Any(l => l.Group == g.Key)).Select(g =>
            new LiveGroup(g.Key, Bussed(g.Key) ? [.. chains.Of(g.Key).Devices.Where(d => LaneChain.Installed(d)).Select(d => new LiveDevice(d.Id, d.Path, d.ClassId, d.State, d.Bypass))] : [])).ToList();
        return new LiveArrangement(song, stems, lanes, hits, [.. p.Grid.BeatTimes], p.Grid.BeatsPerBar, p.Mix.DurationSeconds, buses, new LiveGroup(MainTrack.Id, mainDevices));
    }

    private bool ExistsMemo(string file)
    {
        if (_memo is null) return File.Exists(file);
        string key = "exists|" + file;
        if (_memo.TryGetValue(key, out var v)) return v is not null;
        bool exists = File.Exists(file);
        _memo[key] = exists ? "1" : null;
        return exists;
    }

    /// <summary>A file as float stereo WAV at the output's rate (and a gain), decoded once into the work folder.</summary>
    private string Decoded(string path, double gain)
    {
        string memoKey = $"{path}|{gain:R}";
        if (_memo is not null && _memo.TryGetValue(memoKey, out var known) && known is not null) return known;
        string decoded = DecodedUncached(path, gain);
        if (_memo is not null) _memo[memoKey] = decoded;
        return decoded;
    }

    private string DecodedUncached(string path, double gain)
    {
        var info = new FileInfo(path);
        string key = $"{Path.GetFullPath(path).ToLowerInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{_rate}|{gain:R}";
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant();
        string folder = Path.Combine(AppSettings.Folder, "live-cache");
        string file = Path.Combine(folder, $"{hash}.wav");
        if (File.Exists(file)) return file;
        var audio = AudioFile.Read(path);
        if (audio.SampleRate != _rate) audio = Resampler.Resample(audio, _rate);
        var stereo = audio.ToStereo();
        if (Math.Abs(gain - 1) > 1e-9)
            foreach (var c in stereo.Channels) for (int i = 0; i < c.Length; i++) c[i] *= (float)gain;
        string temp = file + ".tmp";
        AudioFile.WriteWav(temp, stereo);
        File.Move(temp, file, overwrite: true);
        return file;
    }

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
        _watch.Dispose();
        try { if (Host.Running) Call(Ops.LiveClose, null); }
        catch (Exception e) when (e is PluginHostException or PluginHostCrashedException) { /* going anyway */ }
    }
}
