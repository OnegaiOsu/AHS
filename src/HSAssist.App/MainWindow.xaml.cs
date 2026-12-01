using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Windows;

namespace HSAssist.App;

/// <summary>
/// The desktop window: starts HSAssist.Server on a free local port, shows its UI in WebView2
/// (Windows' built-in browser control) and stops the server when the window closes.
/// </summary>
public partial class MainWindow : Window
{
    private Process? _server;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) => await StartAsync();
        Closed += (_, _) => StopServer();
    }

    private async Task StartAsync()
    {
        try
        {
            string repo = FindRepositoryRoot()
                ?? throw new InvalidOperationException("Could not find HSAssist.sln above the app's folder.");
            string serverDir = Path.Combine(repo, "src", "HSAssist.Server");
            string exe = Path.Combine(serverDir, "bin", "Release", "net8.0-windows", "win-x64", "HSAssist.Server.exe");
            if (!File.Exists(exe))
                throw new FileNotFoundException("Build the server first: dotnet build -c Release src\\HSAssist.Server", exe);

            int port = FreePort();
            string url = $"http://127.0.0.1:{port}";
            _server = Process.Start(new ProcessStartInfo(exe, $"--urls {url}")
            {
                WorkingDirectory = serverDir,     // the server serves its UI from wwwroot here
                UseShellExecute = false,
                CreateNoWindow = true,
            }) ?? throw new InvalidOperationException("The server did not start.");

            Status.Text = "Starting the engine…";
            await WaitUntilReady(url);
            await Browser.EnsureCoreWebView2Async();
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

    private static string? FindRepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "HSAssist.sln"))) return dir.FullName;
        return null;
    }
}
