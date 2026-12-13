using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows;

namespace HSAssist.App;

/// <summary>
/// The desktop window: starts HSAssist.Server on a free local port, shows its UI in WebView2
/// (Windows' built-in browser control) and stops the server when the window closes. It remembers
/// its size, place and the UI size between runs.
/// </summary>
public partial class MainWindow : Window
{
    private const double MinZoom = 0.5, MaxZoom = 2.5;

    private static readonly string SettingsPath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HSAssist", "window.json");

    private Process? _server;
    private WindowSettings _settings = WindowSettings.Load(SettingsPath);

    public MainWindow()
    {
        InitializeComponent();
        RestorePlacement();
        Loaded += async (_, _) => await StartAsync();
        Closing += (_, _) => SaveSettings();
        Closed += (_, _) => StopServer();
    }

    private async Task StartAsync()
    {
        try
        {
            string repo = FindRepositoryRoot()
                ?? throw new InvalidOperationException("Could not find HSAssist.sln above the app's folder.");
            string serverDir = Path.Combine(repo, "src", "HSAssist.Server");
            string exe = Path.Combine(serverDir, "bin", "Release", "net10.0-windows", "win-x64", "HSAssist.Server.exe");
            if (!File.Exists(exe))
                throw new FileNotFoundException("Build the server first: dotnet build -c Release src\\HSAssist.Server", exe);

            int port = FreePort();
            string url = $"http://127.0.0.1:{port}";
            // --owner: plug-in windows the server opens float over this window.
            long owner = new System.Windows.Interop.WindowInteropHelper(this).Handle.ToInt64();
            _server = Process.Start(new ProcessStartInfo(exe, $"--urls {url} --owner {owner}")
            {
                WorkingDirectory = serverDir,     // the server serves its UI from wwwroot here
                UseShellExecute = false,
                CreateNoWindow = true,
            }) ?? throw new InvalidOperationException("The server did not start.");

            Status.Text = "Starting the engine…";
            await WaitUntilReady(url);
            await Browser.EnsureCoreWebView2Async();
            // The page sets the UI size through messages (its own buttons and Ctrl +/-), so the
            // built-in zoom is off: Ctrl+wheel belongs to the timeline, and the size is remembered.
            Browser.CoreWebView2.Settings.IsZoomControlEnabled = false;
            Browser.ZoomFactor = Math.Clamp(_settings.Zoom, MinZoom, MaxZoom);
            Browser.CoreWebView2.WebMessageReceived += (_, e) => OnPageMessage(e.WebMessageAsJson, e.AdditionalObjects);
            Browser.CoreWebView2.NavigationCompleted += (_, _) =>
            {
                Browser.ZoomFactor = Math.Clamp(_settings.Zoom, MinZoom, MaxZoom);
                PostZoom();
            };
            Browser.ZoomFactorChanged += (_, _) => PostZoom();
            Browser.CoreWebView2.Navigate(url);
            Browser.Visibility = Visibility.Visible;
            Status.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            // Startup failures are shown in the window rather than crashing it.
            Status.Text = $"HSAssist could not start.\n\n{ex.Message}";
            StopServer();
        }
    }

    private void OnPageMessage(string json, System.Collections.IEnumerable? objects)
    {
        try
        {
            using var message = JsonDocument.Parse(json);
            // Windows' Open dialog for Browse: the page gets the chosen song's full path.
            if (message.RootElement.TryGetProperty("browse", out _))
            {
                // kind "preset": a VST3 preset for a plug-in on a lane; "midi": a .mid for a MIDI track; otherwise a song.
                string what = message.RootElement.TryGetProperty("kind", out var kind) ? kind.GetString() ?? "" : "";
                var dialog = new Microsoft.Win32.OpenFileDialog
                {
                    Title = what switch { "preset" => "Load a VST3 preset", "midi" => "Import a MIDI file", _ => "Import a song" },
                    Filter = what switch
                    {
                        "preset" => "VST3 presets|*.vstpreset|All files|*.*",
                        "midi" => "MIDI files|*.mid;*.midi|All files|*.*",
                        _ => "Songs|*.flac;*.mp3;*.wav;*.ogg;*.m4a;*.aac|All files|*.*",
                    },
                };
                string? chosen = dialog.ShowDialog(this) == true ? dialog.FileName : null;
                Browser.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { browsed = chosen }));
                return;
            }
            // Dropped files arrive as File objects; their full paths let the project keep finding the
            // song's own folder (osu! hitsounds) and import without copying the bytes through the page.
            if (message.RootElement.TryGetProperty("dropped", out _))
            {
                var paths = (objects?.OfType<Microsoft.Web.WebView2.Core.CoreWebView2File>() ?? []).Select(f => f.Path).ToList();
                Browser.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { dropped = paths }));
                return;
            }
            if (message.RootElement.TryGetProperty("zoom", out var zoom) && zoom.TryGetDouble(out double factor))
            {
                _settings = _settings with { Zoom = Math.Clamp(factor, MinZoom, MaxZoom) };
                Browser.ZoomFactor = _settings.Zoom;
                SaveSettings();
            }
            else if (message.RootElement.TryGetProperty("getZoom", out _)) PostZoom();
        }
        catch (JsonException) { }
    }

    private void PostZoom() =>
        Browser.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new { zoom = Math.Round(Browser.ZoomFactor, 3) }));

    /// <summary>Puts the window where it was, if that place is still on a screen.</summary>
    private void RestorePlacement()
    {
        if (_settings.Width is not { } width || _settings.Height is not { } height) return;
        double left = _settings.Left ?? 0, top = _settings.Top ?? 0;
        bool visible = left + 100 < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth
                       && left + width - 100 > SystemParameters.VirtualScreenLeft
                       && top >= SystemParameters.VirtualScreenTop - 10
                       && top + 50 < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight;
        if (!visible) return;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = left;
        Top = top;
        Width = Math.Max(MinWidth, width);
        Height = Math.Max(MinHeight, height);
        if (_settings.Maximized) WindowState = WindowState.Maximized;
    }

    private void SaveSettings()
    {
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (!bounds.IsEmpty)
            _settings = _settings with { Left = bounds.Left, Top = bounds.Top, Width = bounds.Width, Height = bounds.Height,
                                         Maximized = WindowState == WindowState.Maximized };
        _settings.Save(SettingsPath);
    }

    private async Task WaitUntilReady(string url)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        for (int attempt = 0; attempt < 120; attempt++)
        {
            if (_server is { HasExited: true })
                throw new InvalidOperationException($"The server stopped during start-up (exit code {_server.ExitCode}).");
            try
            {
                var response = await http.GetAsync($"{url}/api/status");
                if (response.StatusCode == HttpStatusCode.OK) return;
            }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) { }
            await Task.Delay(500);
        }
        throw new TimeoutException("The server did not answer within a minute.");
    }

    private void StopServer()
    {
        if (_server is { HasExited: false })
            _server.Kill(entireProcessTree: true);
        _server = null;
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed record WindowSettings(double? Left = null, double? Top = null, double? Width = null, double? Height = null,
                                         bool Maximized = false, double Zoom = 1)
    {
        public static WindowSettings Load(string path)
        {
            try { return File.Exists(path) ? JsonSerializer.Deserialize<WindowSettings>(File.ReadAllText(path)) ?? new() : new(); }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
        }

        public void Save(string path)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, JsonSerializer.Serialize(this));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string? FindRepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "HSAssist.sln"))) return dir.FullName;
        return null;
    }
}
