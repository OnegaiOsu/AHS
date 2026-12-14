using System.Collections.Concurrent;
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
    private ScanProgress? _progress;
    private string? _scanError;
    /// <summary>Open editors by key: which project, lane and device each one edits.</summary>
    private readonly ConcurrentDictionary<string, (string OutDir, string Lane, string Device)> _editors = new();

    public PluginService(IConfiguration configuration)
    {
        if (long.TryParse(configuration["owner"], out long owner)) Owner = owner;
    }

    public string CachePath { get; } = PluginScanner.DefaultCachePath;
    public string? HostExe { get; } = PluginHostClient.FindHost(AppContext.BaseDirectory);
    /// <summary>The desktop app's main window (--owner, or set by the app), so plug-in windows float over it.</summary>
    public long Owner { get; set; }
    /// <summary>Set when the host stopped with editors open (their unsaved edits are gone).</summary>
    public string? LostEditors { get; private set; }

    public PluginHostClient Host
    {
        get
        {
            lock (_lock)
            {
                if (_host is not null) return _host;
                _host = new PluginHostClient(HostExe ?? throw new InvalidOperationException(
                    "The plug-in host is not built next to the server (pluginhost\\HSAssist.PluginHost.exe). Build src\\HSAssist.Server again."));
                _host.HostEvent += OnHostEvent;
                _host.HostStopped += () =>
                {
                    if (!_editors.IsEmpty) LostEditors = $"The plug-in host stopped with {_editors.Count} window(s) open; changes since they opened were lost.";
                    _editors.Clear();
                };
                return _host;
            }
        }
    }

    public static string EditorKey(string outDir, string lane, string device) => $"{outDir}|{lane}|{device}";

    public void EditorOpened(string key, string outDir, string lane, string device) => _editors[key] = (outDir, lane, device);

    public bool IsOpen(string key) => _editors.ContainsKey(key);

    private void OnHostEvent(string name, JsonObject message)
    {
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
            var host = Host;
            _scanError = null;
            _progress = new(0, 0, null, 0, 0);
            _scan = Task.Run(async () =>
            {
                try { await PluginScanner.ScanAsync(host, folders, CachePath, full, new Progress<ScanProgress>(p => _progress = p)); }
                catch (Exception e) { _scanError = e.Message; }
            });
        }
    }

    public void Dispose()
    {
        lock (_lock) { _host?.Dispose(); _host = null; }
    }
}

public static class PluginEndpoints
{
    public static void MapPlugins(this RouteGroupBuilder api)
    {
        api.MapGet("/plugins", (PluginService plugins) => Results.Json(plugins.View()));
        api.MapPost("/plugins/scan", (PluginService plugins, bool? full) =>
        {
            plugins.StartScan(full == true);
            return Results.Json(plugins.View());
        });
        // Output devices for the Settings dialog: WASAPI endpoints and ASIO drivers.
        api.MapGet("/audio-devices", () => Results.Json(HSAssist.Server.Playback.NativeEngine.Devices()));
        // Loads a plug-in, reads what it reports, and unloads it: the first check that it runs in the host.
        api.MapPost("/plugins/probe", async (PluginService plugins, ProbeRequest request) =>
        {
            try
            {
                var host = plugins.Host;
                var loaded = await host.CallAsync<LoadResult>(Ops.Load, new LoadArgs(request.Path, request.ClassId, 44100, 512), TimeSpan.FromSeconds(30));
                var parameters = await host.CallAsync<List<ParameterInfo>>(Ops.Parameters, new InstanceArgs(loaded.Instance), TimeSpan.FromSeconds(10));
                var state = await host.CallAsync<StateBlob>(Ops.GetState, new InstanceArgs(loaded.Instance), TimeSpan.FromSeconds(10));
                await host.CallAsync(Ops.Unload, new InstanceArgs(loaded.Instance), TimeSpan.FromSeconds(10));
                return Results.Json(new { loaded, parameters = parameters.Take(40), parameterCount = parameters.Count, stateBytes = Convert.FromBase64String(state.State).Length, host.Generation });
            }
            catch (Exception e) when (e is PluginHostException or PluginHostCrashedException or FileNotFoundException or InvalidOperationException)
            {
                return Results.BadRequest(new { error = e.Message });
            }
        });
    }

    public sealed record ProbeRequest(string Path, string ClassId);
}
