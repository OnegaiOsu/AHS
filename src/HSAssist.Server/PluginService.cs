using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using HSAssist.Plugins;

namespace HSAssist.Server;

/// <summary>
/// The app's plug-ins: the scan cache, a scan running in the background, the host process the
/// plug-ins run in (started on first use, restarted after a crash), and the editor windows open in
/// it. When an editor closes, its plug-in's state becomes the device's state in the project.
/// </summary>
public sealed class PluginService : IDisposable
{
    private readonly object _lock = new();
    private PluginHostClient? _host;
    private Task? _scan;
    private readonly CancellationTokenSource _closing = new();
    private ScanProgress? _progress;
    private string? _scanError;
    /// <summary>Open editors by key: which project, lane and device each one edits.</summary>
    private readonly ConcurrentDictionary<string, (string OutDir, string Lane, string Device)> _editors = new();


    public string CachePath { get; } = PluginScanner.DefaultCachePath;
    public string? HostExe { get; init; } = PluginHostClient.FindHost(AppContext.BaseDirectory);
    /// <summary>The desktop app's main window (--owner, or set by the app), so plug-in windows float over it.</summary>
    public long Owner { get; set; }
    private const string NoHost = "The plug-in host is not built next to the server (pluginhost\\HSAssist.PluginHost.exe). Build src\\HSAssist.Server again.";

    public PluginHostClient Host
    {
        get
        {
            lock (_lock)
            {
                if (_host is not null) return _host;
                _host = new PluginHostClient(HostExe ?? throw new InvalidOperationException(NoHost), PluginCrashes.Folder);
                _host.HostEvent += OnHostEvent;
                _host.HostStopped += _editors.Clear;
                _host.HostCrashed += crash => Crashed?.Invoke(crash);
                return _host;
            }
        }
    }

    /// <summary>The host went down with its plug-ins: what is known of it (some moments later, on a thread of its own).</summary>
    public event Action<HostCrash>? Crashed;

    public static string EditorKey(string outDir, string lane, string device) => $"{outDir}|{lane}|{device}";

    public void EditorOpened(string key, string outDir, string lane, string device) => _editors[key] = (outDir, lane, device);

    public bool IsOpen(string key) => _editors.ContainsKey(key);

    /// <summary>Called just before the host renders a sound for a file (an export's note or effects), on the thread that asked for it.</summary>
    public event Action? Rendering;

    /// <summary>A sound rendered in the host, on plug-ins loaded for it alone.</summary>
    internal RenderResult Render(string op, object args, TimeSpan timeout)
    {
        Rendering?.Invoke();
        RenderResult Now() => Host.CallAsync<RenderResult>(op, args, timeout).GetAwaiter().GetResult();
        return _ahead is not { } ahead ? Now()
            : args is RenderNoteArgs note ? ahead.Render(note, Now)
            : args is RenderArgs { Devices: var devices } ? ahead.Alone(devices, Now) : Now();
    }

    /// <summary>Lets the host try something with a plug-in loaded for it alone; an export's other hosts have no copy of it meanwhile.</summary>
    internal void Try(RenderDevice plugin, string op, object args, TimeSpan timeout)
    {
        object? Now() => Host.CallAsync(op, args, timeout).GetAwaiter().GetResult();
        _ = _ahead is { } ahead ? ahead.Alone([plugin], Now) : Now();
    }

    /// <summary>How many notes an export renders at once.</summary>
    public RenderLimits Limits { get; } = new();
    private RenderAhead? _ahead;

    /// <summary>The memory of the app's own host (0: it does not run).</summary>
    internal long HostMemory { get { lock (_lock) return _host?.MemoryBytes ?? 0; } }

    /// <summary>
    /// For the time of an export: the notes <paramref name="look"/> comes across that are not rendered yet are rendered several
    /// at once, and <see cref="Render"/> hands them out (<see cref="RenderAhead"/>).
    /// </summary>
    /// <param name="folder">For their files meanwhile, of its own.</param>
    internal RenderAhead? Ahead(Action look, string folder, CancellationToken cancel)
    {
        if (Limits.Most < 2 || HostExe is null) return null;
        var notes = RenderAhead.Wanted(look);
        if (notes.Count > 0) Rendering?.Invoke();       // room first: the memory that is free then says how many can run
        return _ahead = new RenderAhead(this, notes, folder, cancel);       // it hands out nothing more once it is disposed
    }

    /// <summary>The devices of this project with an open window.</summary>
    public HashSet<(string Lane, string Device)> Windows(string outDir) =>
        [.. _editors.Values.Where(e => e.OutDir == outDir).Select(e => (e.Lane, e.Device))];

    /// <summary>A plug-in window of this project is open.</summary>
    public bool HasWindows(string outDir) => !_editors.IsEmpty && _editors.Values.Any(e => e.OutDir == outDir);

    /// <summary>A knob turned in an open plug-in window: the project it belongs to, and what it did (from the host's reading thread, in order).</summary>
    public event Action<string, KnobMove>? KnobMoved;
    /// <summary>Several set at once there (a preset, an equaliser's band added): none of them was turned.</summary>
    public event Action<string, KnobsSet>? KnobsSet;

    private void OnHostEvent(string name, JsonObject message)
    {
        if (name == Ops.KnobMoved)
        {
            if (message.Deserialize<KnobMove>(Protocol.Json) is { } move && _editors.Values.FirstOrDefault(e => e.Lane == move.Lane && e.Device == move.Device) is { OutDir: { } project })
                KnobMoved?.Invoke(project, move);
            return;
        }
        if (name == Ops.KnobsSet)
        {
            if (message.Deserialize<KnobsSet>(Protocol.Json) is { } set && _editors.Values.FirstOrDefault(e => e.Lane == set.Lane && e.Device == set.Device) is { OutDir: { } of })
                KnobsSet?.Invoke(of, set);
            return;
        }
        if (name != Ops.EditorClosed) return;
        string key = (string?)message["key"] ?? "";
        string state = (string?)message["state"] ?? "";
        if (_editors.TryRemove(key, out var editor) && state.Length > 0)
            ChainEndpoints.SetState(editor.OutDir, editor.Lane, editor.Device, state);
    }

    /// <summary>Copies the state of every editor open on this project into its device (before an export).</summary>
    public async Task SyncOpenEditors(string outDir)
    {
        foreach (var (key, editor) in _editors.Where(e => e.Value.OutDir == outDir).ToList())
        {
            try
            {
                var state = await Host.CallAsync<StateBlob>(Ops.EditorState, new EditorKey(key), TimeSpan.FromSeconds(10));
                ChainEndpoints.SetState(editor.OutDir, editor.Lane, editor.Device, state.State);
            }
            catch (PluginHostException) { _editors.TryRemove(key, out _); }
        }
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
            folders = AppSettings.Load().Vst3SearchFolders(),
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
            var folders = AppSettings.Load().Vst3SearchFolders();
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

    public void Dispose()
    {
        _closing.Cancel();
        _ahead?.Dispose();
        // It stays, closed: whoever still asks for one (an export goes on for a moment as the app closes) does not start another.
        lock (_lock) if (HostExe is not null) Host.Dispose();
    }
}
