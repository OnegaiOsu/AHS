using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using HSAssist.Core.Packs;
using HSAssist.Core.Updates;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>
/// The app's updates: looks for a newer release, downloads its installer when asked, and hands over to it. The
/// installer waits for AHS to close, replaces the program folder and opens AHS again; projects, settings and
/// downloaded components are outside that folder. State changes are raised on the UI thread.
/// </summary>
public sealed class Updater(Studio? studio)
{
    public enum Step { Idle, Checking, UpToDate, Available, Downloading, Ready, Starting }

    public Step State { get; private set; }
    public AppUpdate? Update { get; private set; }
    public PackProgress? Progress { get; private set; }
    /// <summary>What went wrong last, or null.</summary>
    public string? Error { get; private set; }
    public event Action? Changed;

    private CancellationTokenSource? _download;

    public static AppVersion Current => AppVersion.TryParse(AboutPage.Version) ?? AppVersion.TryParse("0.0.0")!;
    public static string Folder => Path.Combine(AppSettings.Folder, "updates");

    /// <summary>A build made for testing the updater reads its releases elsewhere (msbuild -p:UpdateTestFeed=...); a normal build has no such value.</summary>
    private static readonly string? TestFeed = Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "UpdateTestFeed")?.Value;

    /// <summary>The models Setup put beside this copy.</summary>
    private static string? Models() => ModelMark.Of(Path.Combine(AppContext.BaseDirectory, "models"));

    private static UpdateFeed Feed() => TestFeed is { Length: > 0 } test ? new(releases: test + "releases.json", downloads: test) : new();

    private void Set(Step state, string? error = null)
    {
        State = state;
        Error = error;
        Changed?.Invoke();
    }

    /// <summary>Looks for a newer release. Quiet (at start): a failure is not shown.</summary>
    public async Task CheckAsync(bool quiet = false)
    {
        if (State is Step.Checking or Step.Downloading or Step.Ready or Step.Starting) return;
        Set(Step.Checking);
        try
        {
            Update = await Task.Run(() => Feed().NewerAsync(Current, Models()));
            Set(Update is null ? Step.UpToDate : Step.Available);
        }
        catch (UpdateCheckException e) { Set(Step.Idle, quiet ? null : e.Message); }
    }

    /// <summary>Downloads the installer (it resumes after a stop) and checks its SHA-256.</summary>
    public async Task DownloadAsync()
    {
        if (State != Step.Available || Update is not { } update) return;
        using var cancel = new CancellationTokenSource();
        _download = cancel;
        Progress = null;
        Set(Step.Downloading);
        try
        {
            var progress = new Progress<PackProgress>(p => { if (State != Step.Downloading) return; Progress = p; Changed?.Invoke(); });
            await Task.Run(() =>
            {
                UpdateFolder.Clean(Folder, Current, keep: update.Version);
                return new PackDownloader().InstallAsync(update.AsPack(), Folder, progress, cancel.Token);
            });
            Set(Step.Ready);
        }
        catch (OperationCanceledException) { Set(Step.Available); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Set(Step.Available, e.Message); }
        finally { _download = null; }
    }

    public void CancelDownload() => _download?.Cancel();

    /// <summary>Starts the installer and closes AHS. Nothing closes when it does not start (Windows asked for permission and got a no).</summary>
    public async Task InstallAsync()
    {
        if (State != Step.Ready || Update is not { } update) return;
        if (Blocked() is { } why) { Set(Step.Ready, why); return; }
        Set(Step.Starting);
        try
        {
            studio?.Save();
            await Task.Run(() => Launch(update));
        }
        catch (PackDownloadException e) { Set(Step.Available, e.Message); return; }
        catch (ModelsChangedException e) { Set(Step.Idle, e.Message); return; }          // the next look finds the whole installer
        catch (Win32Exception e) when (e.NativeErrorCode == 1223) { Set(Step.Ready, "Not installed: permission was not given."); return; }
        catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException) { Set(Step.Ready, e.Message); return; }
        (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }

    /// <summary>Why AHS can't be replaced right now, or null.</summary>
    private string? Blocked()
    {
        if (studio?.State.Paths.IsDevelopment == true) return "This copy runs from the source folder. Install from the release page instead.";
        if (studio?.Job is { } job) return $"{job.What} is still running.";
        if (studio?.State.Job is { Finished: false }) return "A song is still being processed.";
        return OtherWindows() ? "Close the other AHS window first." : null;
    }

    /// <summary>Another AHS from this folder: the installer would close it, whatever it was doing.</summary>
    private static bool OtherWindows()
    {
        using var self = Process.GetCurrentProcess();
        foreach (var p in Process.GetProcessesByName(self.ProcessName))
            using (p)
            {
                if (p.Id == self.Id) continue;
                try { if (string.Equals(p.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) return true; }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException) { /* another user's, or just closed */ }
            }
        return false;
    }

    private sealed class ModelsChangedException() : Exception("AHS's models are not what they were when the update was found. Check again.");

    /// <summary>Checks the installer once more (it may have waited a while), a small one against the models that are here, and starts it.</summary>
    internal static void Launch(AppUpdate update)
    {
        if (update.IsSmall && update.FileName != UpdateFeed.SmallName(update.Version, Models() ?? "none")) throw new ModelsChangedException();
        string setup = update.PathIn(Folder);
        // Held open so it can't be exchanged between the check and the start.
        using var hold = new FileStream(setup, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (hold.Length != update.Size || Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(hold)).ToLowerInvariant() != update.Sha256)
            throw new PackDownloadException("The downloaded installer has changed. Download it again.");
        Process.Start(new ProcessStartInfo(setup, UpdateFolder.SetupArguments(Environment.ProcessId)) { UseShellExecute = true })?.Dispose();
    }

    /// <summary>At start: removes installers already used, then looks for a newer release unless Settings says not to.</summary>
    public async Task AtStart()
    {
        if (studio?.State.Paths.IsDevelopment == true) return;
        await Task.Run(() => UpdateFolder.Clean(Folder, Current));
        if (!AppSettings.Load().CheckUpdates) return;
        await Task.Delay(TimeSpan.FromSeconds(3));           // the window first
        await CheckAsync(quiet: true);
    }

    /// <summary>
    /// <c>--selftest-update &lt;log&gt; [install]</c>: no window. Looks for a newer release and writes what it found;
    /// with <c>install</c> also downloads it, starts the installer and ends.
    /// </summary>
    internal static int SelfTest(string log, bool install)
    {
        void Line(string text) => File.AppendAllText(log, $"{DateTime.Now:HH:mm:ss.fff} {text}{Environment.NewLine}");
        try
        {
            Line($"AHS {Current} (process {Environment.ProcessId}) in {AppContext.BaseDirectory}; releases from {TestFeed ?? UpdateFeed.GitHubReleases}, models {Models() ?? "none"}");
            var found = Feed().NewerAsync(Current, Models()).GetAwaiter().GetResult();
            Line(found is null ? "no newer release" : $"newer: {found.Version} \"{found.Title}\", {found.FileName}, {found.Size} bytes, sha256 {found.Sha256}");
            if (found is null || !install) return 0;
            UpdateFolder.Clean(Folder, Current, keep: found.Version);
            new PackDownloader().InstallAsync(found.AsPack(), Folder).GetAwaiter().GetResult();
            Line($"downloaded and checked: {found.PathIn(Folder)}");
            Launch(found);
            Line("installer started; closing");
            return 0;
        }
        catch (Exception e) { Line($"failed: {e}"); return 1; }
    }
}
