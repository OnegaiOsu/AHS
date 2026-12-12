using HSAssist.Plugins;

namespace HSAssist.Server;

/// <summary>
/// The app's plug-ins: the scan cache, a scan running in the background, and the host process the
/// plug-ins run in (started on first use, restarted after a crash).
/// </summary>
public sealed class PluginService : IDisposable
{
    private readonly object _lock = new();
    private PluginHostClient? _host;
    private Task? _scan;
    private ScanProgress? _progress;
    private string? _scanError;

    public string CachePath { get; } = PluginScanner.DefaultCachePath;
    public string? HostExe { get; } = PluginHostClient.FindHost(AppContext.BaseDirectory);

    public PluginHostClient Host
    {
        get
        {
            lock (_lock)
                return _host ??= new PluginHostClient(HostExe ?? throw new InvalidOperationException(
                    "The plug-in host is not built next to the server (pluginhost\\HSAssist.PluginHost.exe). Build src\\HSAssist.Server again."));
        }
    }

    public bool Scanning => _scan is { IsCompleted: false };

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
