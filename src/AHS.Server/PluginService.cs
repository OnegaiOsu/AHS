using System.Collections.Concurrent;
using System.Text.Json;
using AHS.Osu;
using AHS.Plugins;
using AHS.Server.Playback;

namespace AHS.Server;

/// <summary>
/// The app's plug-ins: the scan cache, a scan running in the background, the host process the
/// plug-ins run in (started on first use, restarted after a crash), and the editor windows open in
/// it. What is changed in them becomes the devices' state in the project (<see cref="SettingsKeeper"/>).
/// </summary>
public sealed class PluginService : IDisposable
{
    private readonly object _lock = new();
    private PluginHostClient? _host;
    private Task? _scan;
    private readonly CancellationTokenSource _closing = new();
    private ScanProgress? _progress;
    private string? _scanError;
    /// <summary>A plug-in's window: which project, lane and device it edits, the plug-in, and where it is.</summary>
    /// <param name="Going">It was asked to close.</param>
    public sealed record Window(string OutDir, string Lane, string Device, string ClassId, EditorPlace Place, DateTime Opened, bool Going = false);

    /// <summary>The open ones, by key.</summary>
    private readonly ConcurrentDictionary<string, Window> _editors = new();
    /// <summary>The ones where something was done that is not told yet.</summary>
    private readonly ConcurrentDictionary<string, bool> _touched = new();
    /// <summary>The ones where something was done that was not told before the host went down (true) or the window closed (false).</summary>
    private readonly ConcurrentDictionary<string, bool> _untold = new();
    /// <summary>When a device's settings came from the host the last time.</summary>
    private readonly ConcurrentDictionary<string, DateTime> _came = new();
    /// <summary>Those that were open as the host went down, and when that was.</summary>
    private readonly Dictionary<string, (Window Window, DateTime At)> _lost = [];
    /// <summary>Plug-ins asked for their settings only when it cannot be helped.</summary>
    private readonly ConcurrentDictionary<string, bool> _askedAtEnd = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Saves what is changed in the windows.</summary>
    public SettingsKeeper Settings { get; } = new();

    public string CachePath { get; } = PluginList.Installed.File;
    /// <summary>Where plug-ins are looked for: the folders in Settings.</summary>
    internal Func<IReadOnlyList<string>> Folders { get; init; } = () => AppSettings.Load().Vst3SearchFolders();
    public string? HostExe { get; init; } = PluginHostClient.FindHost(AppContext.BaseDirectory);
    /// <summary>The desktop app's main window (--owner, or set by the app), so plug-in windows float over it.</summary>
    public long Owner { get; set; }
    private const string NoHost = "A file of AHS is missing. Install AHS again.";

    public PluginHostClient Host
    {
        get
        {
            lock (_lock)
            {
                if (_host is not null) return _host;
                _host = new PluginHostClient(HostExe ?? throw new InvalidOperationException(NoHost), PluginCrashes.Folder);
                _host.HostEvent += OnHostEvent;
                _host.HostStopped += Stopped;
                _host.HostCrashed += crash => Crashed?.Invoke(crash);
                return _host;
            }
        }
    }

    /// <summary>The host went down with its plug-ins: what is known of it (some moments later, on a thread of its own).</summary>
    public event Action<HostCrash>? Crashed;

    public static string EditorKey(string outDir, string lane, string device) => $"{outDir}|{lane}|{device}";

    /// <summary>What a key is made of (no folder has a | in its name).</summary>
    internal static (string OutDir, string Lane, string Device) PartsOf(string key)
    {
        int first = key.IndexOf('|'), last = key.LastIndexOf('|');
        return first < last ? (key[..first], key[(first + 1)..last], key[(last + 1)..]) : throw new ArgumentException($"No device is called {key}.");
    }

    public void EditorOpened(string key, string classId, EditorPlace place)
    {
        var (folder, lane, device) = PartsOf(key);
        _editors[key] = new(folder, lane, device, classId, place, DateTime.UtcNow);
    }

    private void Stopped()
    {
        lock (_lost) foreach (var (key, window) in _editors) _lost[key] = (window, DateTime.UtcNow);
        _editors.Clear();
        foreach (string key in _touched.Keys) _untold[key] = true;
        _touched.Clear();
        TakesLong(this, null);
    }

    /// <summary>These come back only after the next crash is told.</summary>
    public void StillLost(IEnumerable<Window> windows)
    {
        lock (_lost) foreach (var w in windows) _lost.TryAdd(w.Place.Key, (w, DateTime.UtcNow));
    }

    /// <summary>The windows that were open as the host went down, a moment ago; once.</summary>
    public List<Window> TakeLost()
    {
        lock (_lost)
        {
            var lost = _lost.Values.Where(l => DateTime.UtcNow - l.At < TimeSpan.FromMinutes(1)).Select(l => l.Window).OrderBy(w => w.Opened).ToList();
            _lost.Clear();
            return lost;
        }
    }

    /// <summary>A plug-in (its file) went down as it handed over its settings: it is asked for them only as its window closes and before an export, until the app is started again.</summary>
    public void AskAtEnd(string path) => _askedAtEnd[path] = true;
    internal bool AskedAtEnd(string path) => _askedAtEnd.ContainsKey(path);

    public bool IsOpen(string key) => _editors.ContainsKey(key);

    /// <summary>Called just before the host renders a sound for a file (an export's note or effects), on the thread that asked for it.</summary>
    public event Action? Rendering;

    [ThreadStatic] private static CancellationToken _cancel;

    /// <summary>
    /// Until this is disposed, a cancel ends what this thread waits for in the host, however deep in an export it is asked for. Playback
    /// renders too, on threads of its own: an export that is cancelled is nothing to it.
    /// </summary>
    internal static IDisposable StopsWith(CancellationToken cancel) => new Stops(cancel);

    private sealed class Stops : IDisposable
    {
        private readonly CancellationToken _before = _cancel;
        public Stops(CancellationToken cancel) => _cancel = cancel;
        public void Dispose() => _cancel = _before;
    }

    /// <summary>A render in the app's own host that a cancel stops wherever it is, also in a plug-in that hangs (<see cref="StoppableRender"/>).</summary>
    /// <param name="render">Asks the host for it, under the name given.</param>
    internal T Stoppable<T>(Func<string, Task<T>> render, CancellationToken cancel) => StoppableRender.Run(render, Stop, Host.EndRender, Limits.StopLimit, cancel);

    /// <summary>Tells the host to stop a render. False: it could not be told now (it is still starting).</summary>
    private bool Stop(string render)
    {
        if (!Host.Running) return false;
        using var enough = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { Host.CallAsync(Ops.CancelRender, new CancelRenderArgs(render), TimeSpan.FromSeconds(10), enough.Token).GetAwaiter().GetResult(); return true; }
        catch (Exception e) when (e is PluginHostException or PluginHostCrashedException or OperationCanceledException) { return false; }
    }

    /// <summary>A sound rendered in the host, on plug-ins loaded for it alone.</summary>
    internal RenderResult Render(string op, object args, TimeSpan timeout)
    {
        Rendering?.Invoke();
        var cancel = _cancel;
        RenderResult Now() => Stoppable(name => Host.CallAsync<RenderResult>(op, args switch { RenderNoteArgs n => n with { Name = name }, RenderArgs r => r with { Name = name }, _ => args }, timeout, cancel), cancel);
        return _ahead is not { } ahead ? Now()
            : args is RenderNoteArgs note ? ahead.Render(note, Now)
            : args is RenderArgs { Devices: var devices } ? ahead.Alone(devices, Now) : Now();
    }

    /// <summary>Lets the host try something with a plug-in loaded for it alone; an export's other hosts have no copy of it meanwhile.</summary>
    internal void Try(RenderDevice plugin, LiveRenderArgs args, TimeSpan timeout)
    {
        var cancel = _cancel;
        object? Now() => Stoppable(name => Host.CallAsync(Ops.LiveRender, args with { Name = name }, timeout, cancel), cancel);
        _ = _ahead is { } ahead ? ahead.Alone([plugin], Now) : Now();
    }

    /// <summary>How many notes an export renders at once.</summary>
    public RenderLimits Limits { get; } = new();
    private RenderAhead? _ahead;

    /// <summary>The memory of the app's own host (0: it does not run).</summary>
    internal long HostMemory { get { lock (_lock) return _host?.MemoryBytes ?? 0; } }

    /// <summary>What the app and all its hosts have of memory now, in bytes.</summary>
    public long MemoryInUse
    {
        get
        {
            using var app = System.Diagnostics.Process.GetCurrentProcess();
            return app.PrivateMemorySize64 + HostMemory + (_ahead?.Memory ?? 0);
        }
    }

    /// <summary>
    /// For the time of an export: its notes that are not rendered yet (<see cref="RenderAhead.Wanted"/>) are rendered several
    /// at once, and <see cref="Render"/> hands them out (<see cref="RenderAhead"/>).
    /// </summary>
    /// <param name="folder">For their files meanwhile, of its own.</param>
    /// <param name="progress">Told of each note (from other threads).</param>
    /// <param name="begins">Told what there is to render, before the first note.</param>
    internal RenderAhead Ahead(IReadOnlyCollection<RenderNoteArgs> notes, string folder, CancellationToken cancel, ExportProgress? progress = null, Action<IReadOnlyList<ExportProgress.Work>>? begins = null)
    {
        if (notes.Count > 0) Rendering?.Invoke();       // room first: the memory that is free then says how many can run
        return _ahead = new RenderAhead(this, notes, folder, cancel, progress, begins);       // it hands out nothing more once it is disposed
    }

    /// <summary>The devices of this project with an open window.</summary>
    public HashSet<(string Lane, string Device)> Windows(string outDir) =>
        [.. _editors.Values.Where(e => e.OutDir == outDir).Select(e => (e.Lane, e.Device))];

    /// <summary>A plug-in window of this project is open.</summary>
    public bool HasWindows(string outDir) => !_editors.IsEmpty && _editors.Values.Any(e => e.OutDir == outDir);

    /// <summary>Something was done in a plug-in window of this project a moment ago, and what it changed is not known yet.</summary>
    public bool JustTouched(string outDir) => !_touched.IsEmpty && _touched.Keys.Any(k => PartsOf(k).OutDir == outDir);

    /// <summary>A knob turned in an open plug-in window: the project it belongs to, and what it did (from the host's reading thread, in order).</summary>
    public event Action<string, KnobMove>? KnobMoved;
    /// <summary>Several set at once there (a preset, an equaliser's band added): none of them was turned.</summary>
    public event Action<string, KnobsSet>? KnobsSet;

    /// <summary>A plug-in takes long over being loaded, or over something in its window (null: none does now). Of several, the one that has taken longest.</summary>
    public event Action<PluginSlow?>? Slow;

    /// <summary>The plug-ins that take long now, each in another host, and what stops them.</summary>
    private readonly Dictionary<object, (PluginSlow Slow, Func<PluginSlow, Action?, bool> Stop)> _slow = [];

    /// <summary>A plug-in in one of the hosts takes long (null: none of its does any more).</summary>
    /// <param name="stop">Ends that host when the plug-in is still at it (then the action is called just before); else false.</param>
    internal void TakesLong(object host, PluginSlow? slow, Func<PluginSlow, Action?, bool>? stop = null)
    {
        // Told under the lock: the last word is the newest.
        lock (_slow)
        {
            if (slow is null ? !_slow.Remove(host) : stop is null) return;
            if (slow is not null) _slow[host] = (slow, stop!);
            Slow?.Invoke(_slow.Count == 0 ? null : _slow.Values.MaxBy(x => x.Slow.Seconds).Slow);
        }
    }

    /// <summary>The user does not wait any longer for a plug-in that takes long: its host is ended. False: it is through with it by now, and nothing was done.</summary>
    /// <param name="before">Called just before, when it is still at it.</param>
    public bool StopSlow(PluginSlow slow, Action? before = null)
    {
        Func<PluginSlow, Action?, bool>? stop;
        lock (_slow) stop = _slow.Values.Where(x => (x.Slow.Name, x.Slow.Lane, x.Slow.Device) == (slow.Name, slow.Lane, slow.Device)).OrderByDescending(x => x.Slow.Seconds).FirstOrDefault().Stop;
        return stop?.Invoke(slow, before) ?? false;
    }

    /// <summary>What a host says about a plug-in that takes long (null: it is through).</summary>
    internal static PluginSlow? SlowIn(JsonText message) => message.As<PluginSlow>() is { Seconds: > 0 } slow ? slow : null;

    private void OnHostEvent(string name, JsonText message)
    {
        if (name == Ops.Slow)
        {
            TakesLong(this, SlowIn(message), Host.Stop);
            return;
        }
        if (name == Ops.KnobMoved)
        {
            if (message.As<KnobMove>() is { } move && _editors.Values.FirstOrDefault(e => e.Lane == move.Lane && e.Device == move.Device) is { OutDir: { } project })
                KnobMoved?.Invoke(project, move);
            return;
        }
        if (name == Ops.KnobsSet)
        {
            if (message.As<KnobsSet>() is { } set && _editors.Values.FirstOrDefault(e => e.Lane == set.Lane && e.Device == set.Device) is { OutDir: { } of })
                KnobsSet?.Invoke(of, set);
            return;
        }
        if (name == Ops.SettingsChanged)
        {
            if (message.As<DeviceSettings>() is not { } told) return;
            if (told.State is not null) { _came[told.Key] = DateTime.UtcNow; _untold.TryRemove(told.Key, out _); }
            Settings.Take(told);
        }
        else if (name == Ops.EditorTouched)
        {
            if (message.As<EditorTouched>() is not { } touched) return;
            if (touched.On) _touched[touched.Key] = true; else _touched.TryRemove(touched.Key, out _);
        }
        else if (name == Ops.EditorMoved)
        {
            if (message.As<EditorPlace>() is { } place && _editors.TryGetValue(place.Key, out var moved)) _editors.TryUpdate(place.Key, moved with { Place = place }, moved);
        }
        else if (name == Ops.EditorClosed && message.As<EditorKey>() is { } closed)
        {
            _editors.TryRemove(closed.Key, out _);
            if (_touched.TryRemove(closed.Key, out _)) _untold.TryAdd(closed.Key, false);
        }
    }

    /// <summary>
    /// What was changed in the open plug-in windows is in their projects when this returns (before an export). Throws when the
    /// plug-ins do not answer or the project cannot be written.
    /// </summary>
    /// <param name="cancel">Ends the wait: another plug-in may be loading, and take long.</param>
    public void KeepSettings(CancellationToken cancel = default)
    {
        if (!_editors.IsEmpty) Host.CallAsync(Ops.KeepSettings, new KeepSettingsArgs(), TimeSpan.FromSeconds(10), cancel).GetAwaiter().GetResult();
        if (!Settings.Flush(TimeSpan.FromSeconds(10))) throw new IOException("Plug-in settings not saved: the disk is full, or another program uses the project.");
    }

    /// <summary>The same for as long as there is time. False: it was not enough, or the plug-ins do not answer.</summary>
    /// <param name="surely">Also from the plug-ins that went down as they handed their settings over.</param>
    public bool TryKeepSettings(TimeSpan wait, bool surely = true) => Tell(_editors.IsEmpty ? [] : [(Ops.KeepSettings, new KeepSettingsArgs(surely))], wait);

    /// <summary>The same as the app closes: from here on it counts what does not come any more (<see cref="Lost"/>).</summary>
    public bool KeepLast(TimeSpan wait)
    {
        // Of the windows that closed before, their plug-ins gave no settings, and that was said.
        foreach (var (key, down) in _untold) if (!down) _untold.TryRemove(key, out _);
        return TryKeepSettings(wait);
    }

    /// <summary>The user was told that the host went down with these windows: the end of closing does not name them for it.</summary>
    public void SaidLost(IEnumerable<Window> windows) { foreach (var w in windows) _untold.TryRemove(w.Place.Key, out _); }

    /// <summary>At the end of closing: the devices whose last settings are not in their projects.</summary>
    /// <param name="notWritten">The projects whose file of the devices could not be written: their folders.</param>
    public List<(string OutDir, string Lane, string Device)> Lost(IReadOnlyCollection<string> notWritten)
    {
        // Some of what those projects have may be in their files all the same.
        var differ = notWritten.ToDictionary(f => f, Differs, StringComparer.OrdinalIgnoreCase);
        bool InNoFile(string key, DateTime came)
        {
            if (Settings.SavedAt(key) is not { } saved || saved < came || ChainEndpoints.NoFolder(key)) return true;
            var (folder, lane, device) = PartsOf(key);
            return differ.TryGetValue(folder, out var differs) && differs(lane, device, saved);
        }
        return [.. _touched.Keys.Concat(_untold.Keys).Concat(_came.Where(c => InNoFile(c.Key, c.Value)).Select(c => c.Key)).Distinct().Select(PartsOf).Order()];
    }

    /// <summary>Whether a device (its lane, its id, and when its settings were saved last) still in a project has other settings there than in the project's file.</summary>
    private static Func<string, string, DateTime, bool> Differs(string outDir)
    {
        string path = Path.Combine(outDir, ChainFile.DefaultName);
        try
        {
            var (has, file) = (ChainSaves.Read(path), ChainFile.Load(path));
            return (lane, device, _) => ChainEndpoints.Find(has.Of(lane), device) is { } now && now.State != ChainEndpoints.Find(file.Of(lane), device)?.State;
        }
        // Then the file's time has to do.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return (_, _, saved) => saved > File.GetLastWriteTimeUtc(path); }
    }

    /// <summary>Closes the windows of every project but this one, for as long as there is time: what was changed in them is in those projects then.</summary>
    public bool CloseOthers(string outDir, TimeSpan wait) => Tell([.. _editors.Where(e => e.Value.OutDir != outDir).Select(e => (Ops.CloseEditor, (object)new EditorKey(e.Key)))], wait);

    /// <summary>
    /// Closes the windows of devices the project no longer has: they were deleted, or hold another plug-in now. The host does that for the
    /// plug-ins playback has, but a window on a frozen track has one of its own. Returns at once: a plug-in may have a menu open.
    /// </summary>
    internal void CloseGone(ProjectSession p)
    {
        foreach (var (key, w) in _editors)
        {
            if (w.OutDir != p.OutDir || w.Going || ChainEndpoints.There(p, w.Lane, w.Device)?.ClassId == w.ClassId) continue;
            if (!Host.Running || !_editors.TryUpdate(key, w with { Going = true }, w)) continue;
            _ = Task.Run(async () =>
            {
                try { await Host.CallAsync(Ops.CloseEditor, new EditorKey(key), TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
                catch (Exception e) when (e is PluginHostException or PluginHostCrashedException or ObjectDisposedException) { /* the host or the app ends */ }
            });
        }
    }

    private Task _giving = Task.CompletedTask;

    /// <summary>After an undo: the windows of this project with a plug-in of their own (their track is frozen) show the settings it has now. Returns at once.</summary>
    public void GiveSettings(ProjectSession p)
    {
        foreach (var (key, w) in _editors)
        {
            if (w.OutDir != p.OutDir || w.Going || !Host.Running) continue;
            // One after the other, and each with what the project has by then: the last undo counts.
            lock (_lost) _giving = _giving.ContinueWith(async _ =>
            {
                if (ChainEndpoints.There(p, w.Lane, w.Device) is not { } d || d.ClassId != w.ClassId) return;
                try { await Host.CallAsync(Ops.GiveSettings, new GivenSettings(key, d.State), TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
                catch (Exception e) when (e is PluginHostException or PluginHostCrashedException or ObjectDisposedException) { /* the host or the app ends, or the plug-in does not take them: the project has them */ }
            }, TaskScheduler.Default).Unwrap();
        }
    }

    private bool Tell(IReadOnlyList<(string Op, object Args)> calls, TimeSpan wait)
    {
        long until = Environment.TickCount64 + (long)wait.TotalMilliseconds;
        bool all = true;
        if (calls.Count > 0)
            try
            {
                using var enough = new CancellationTokenSource(wait);
                // None is started for this: it would know nothing of the windows.
                if (all = Host.Running) foreach (var (op, args) in calls) Host.CallAsync(op, args, TimeSpan.FromSeconds(10), enough.Token).GetAwaiter().GetResult();
            }
            catch (Exception e) when (e is PluginHostException or PluginHostCrashedException or OperationCanceledException or ObjectDisposedException) { all = false; }
        return Settings.Flush(TimeSpan.FromMilliseconds(Math.Max(0, until - Environment.TickCount64))) && all;
    }

    public bool Scanning => _scan is { IsCompleted: false };

    /// <summary>Every scanned plug-in class with its module's path, by vendor and name.</summary>
    public List<(string Path, PluginClass Class)> Catalog() =>
        PluginScanner.Load(CachePath).Modules.SelectMany(m => m.Classes.Select(c => (m.Path, c)))
            .OrderBy(p => p.c.Vendor, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.c.Name, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The scan: whether it runs, how far it is, and its error if it failed.</summary>
    public (bool Running, ScanProgress? Progress, string? Error) ScanState => (Scanning, _progress, _scanError);

    public object View()
    {
        var cache = PluginScanner.Load(CachePath);
        var plugins = cache.Modules.SelectMany(m => m.Classes.Select(c => new
        {
            path = m.Path, c.ClassId, c.Name, c.Vendor, c.Version, c.Category, c.SubCategories, c.IsInstrument, c.IsEffect,
        })).OrderBy(p => p.Vendor, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        return new
        {
            folders = Folders(),
            cacheFile = CachePath,
            hostFound = HostExe is not null,
            modules = cache.Modules.Count,
            failed = cache.Modules.Where(m => m.Error is not null).Select(m => new { m.Path, m.Error }).ToList(),
            plugins,
            scan = new { running = Scanning, progress = _progress, error = _scanError },
        };
    }

    /// <summary>Starts a scan unless one is running (only new and changed modules unless <paramref name="full"/>).</summary>
    public void StartScan(bool full)
    {
        lock (_lock)
        {
            if (Scanning) return;
            var folders = Folders();
            if (HostExe is not { } exe) throw new InvalidOperationException(NoHost);
            _scanError = null;
            _progress = new(0, 0, null, 0, 0);
            _scan = Task.Run(async () =>
            {
                // A host of its own: a plug-in that crashes or hangs while it is looked at takes neither the playback nor the open windows with it.
                using var host = new PluginHostClient(exe);
                try { await PluginScanner.ScanAsync(host, folders, CachePath, full, new Progress<ScanProgress>(p => _progress = p), _closing.Token); }
                catch (Exception e) { _scanError = e.Message; }
            });
        }
    }

    // ---- Plug-ins the list does not have ----------------------------------------------------------

    /// <summary>The ones a scan has looked for already.</summary>
    private readonly HashSet<(string Path, string ClassId)> _lookedFor = [];

    /// <summary>The plug-ins of a project that are not in the list, each once.</summary>
    public static List<ChainDevice> NotInstalled(ProjectSession p) =>
        [.. ChainEndpoints.Read(p).Lanes.Values.SelectMany(c => c.Devices.Append(c.Instrument)).OfType<ChainDevice>().Where(d => !LaneChain.Installed(d)).DistinctBy(d => (d.Path.ToLowerInvariant(), d.ClassId))];

    /// <summary>
    /// The list may be missing, damaged or older than a plug-in this project uses: then the user's plug-in folders are scanned again, once for
    /// each such plug-in. Only those folders: the file a project names is never looked into. Returns the scan under way, after which this is
    /// asked again; null: there is nothing to look for (any more).
    /// </summary>
    public Task? LookFor(ProjectSession p)
    {
        if (HostExe is null || NotInstalled(p) is not { Count: > 0 } gone) return null;
        lock (_lock)
        {
            if (Scanning) return _scan;
            if (gone.Count(d => _lookedFor.Add((d.Path.ToLowerInvariant(), d.ClassId))) == 0) return null;
            StartScan(full: false);
            return _scan;
        }
    }

    /// <summary>Before something is rendered for a file: the scan that looks for plug-ins of the project ends first, or it would be made without them.</summary>
    public void AwaitList(ProjectSession p, CancellationToken cancel = default)
    {
        while (LookFor(p) is { } scan) scan.Wait(cancel);
    }

    /// <summary>What a plug-in may take to load when it is asked for its inputs, and playback's host to say it of one it has.</summary>
    internal TimeSpan InputsLimit { get; init; } = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LiveLimit = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Before sounds are rendered through the project's effects: how many inputs those have that were never asked (<see cref="PluginInputs"/>).
    /// One that playback has says it there. The others are loaded one after the other, in a host of their own, so playback goes on whatever
    /// they do. One that does not say it stays unknown, and is asked the next time.
    /// </summary>
    public void LearnInputs(ProjectSession p, CancellationToken cancel = default)
    {
        if (HostExe is not { } exe) return;
        var unknown = ChainEndpoints.Read(p).Lanes.SelectMany(l => l.Value.Active.Select(d => (Lane: l.Key, Device: d)))
            .Where(x => !LaneChain.IsNative(x.Device) && PluginInputs.Of(x.Device.Path, x.Device.ClassId) is null)
            .GroupBy(x => (x.Device.File.ToLowerInvariant(), x.Device.ClassId)).Select(g => g.ToList()).ToList();
        if (unknown.Count == 0) return;
        LearnInputsAsync(unknown, exe, cancel).GetAwaiter().GetResult();
    }

    private async Task LearnInputsAsync(List<List<(string Lane, ChainDevice Device)>> unknown, string exe, CancellationToken cancel)
    {
        PluginHostClient? host = null;
        bool answers = true;           // playback's host does at once, and is not in the middle of something
        try
        {
            foreach (var uses in unknown)
            {
                var device = uses[0].Device;
                var asked = System.Diagnostics.Stopwatch.StartNew();
                int? inputs = answers ? await LiveInputs(uses, cancel).ConfigureAwait(false) : null;
                answers &= asked.Elapsed < LiveLimit;
                if (inputs is null)
                {
                    host ??= new PluginHostClient(exe);
                    inputs = await LoadedInputs(host, device, cancel).ConfigureAwait(false);
                }
                if (inputs is { } count) PluginInputs.Note(device.Path, device.ClassId, count);
            }
        }
        finally { host?.Dispose(); }
    }

    /// <summary>Asked of playback's own instance. No file is named, so none is loaded for it when there is no instance.</summary>
    private async Task<int?> LiveInputs(List<(string Lane, ChainDevice Device)> uses, CancellationToken cancel)
    {
        foreach (var (lane, device) in uses)
        {
            if (!Host.Running) return null;
            if (await Answer(limit => Host.CallAsync<DeviceParametersResult>(Ops.DeviceParameters, new DeviceParametersArgs("", device.ClassId, "", "", Lane: lane, Device: device.Id), Timeout.InfiniteTimeSpan, limit),
                             LiveLimit, cancel).ConfigureAwait(false) is { Live: true } live) return live.Inputs;
        }
        return null;
    }

    private async Task<int?> LoadedInputs(PluginHostClient host, ChainDevice device, CancellationToken cancel)
    {
        var loaded = await Answer(limit => host.CallAsync<LoadResult>(Ops.Load, new LoadArgs(device.File, device.ClassId, 44100, 512), Timeout.InfiniteTimeSpan, limit), InputsLimit, cancel).ConfigureAwait(false);
        bool gone = loaded is not null && await Answer(async limit =>
        {
            await host.CallAsync(Ops.Unload, new InstanceArgs(loaded.Instance), Timeout.InfiniteTimeSpan, limit).ConfigureAwait(false);
            return loaded;
        }, TimeSpan.FromSeconds(10), cancel).ConfigureAwait(false) is not null;
        // The next one gets another host.
        if (!gone) host.Terminate();
        return loaded?.Inputs;
    }

    /// <summary>What was asked, or null: it failed or took too long. A cancel goes through.</summary>
    private static async Task<T?> Answer<T>(Func<CancellationToken, Task<T>> ask, TimeSpan within, CancellationToken cancel) where T : class
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(within);
        try { return await ask(limit.Token).ConfigureAwait(false); }
        catch (Exception e) when (!cancel.IsCancellationRequested && e is OperationCanceledException or PluginHostException or PluginHostCrashedException or ObjectDisposedException) { return null; }
    }

    public void Dispose()
    {
        _closing.Cancel();
        _ahead?.Dispose();
        // It stays, closed: whoever still asks for one (an export goes on for a moment as the app closes) does not start another.
        lock (_lock) if (HostExe is not null) Host.Dispose();
    }
}
