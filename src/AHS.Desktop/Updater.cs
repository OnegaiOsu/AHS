using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using AHS.Core.Packs;
using AHS.Core.Updates;
using AHS.Server;

namespace AHS.Desktop;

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

    /// <summary>The keys an update has to be signed with one of. None: its size and SHA-256 are what is checked.</summary>
    internal IReadOnlyList<string> Keys { get; init; } = UpdateKeys.Accepted;
    internal Func<UpdateFeed> Releases { get; init; } = Feed;
    internal Action<ProcessStartInfo> Open { get; init; } = Start;
    internal Func<bool> OthersOpen { get; init; } = OtherWindows;
    internal static void Start(ProcessStartInfo installer) => Process.Start(installer)?.Dispose();

    private CancellationTokenSource? _download;

    public static AppVersion Current => AppVersion.TryParse(AboutPage.Version) ?? AppVersion.TryParse("0.0.0")!;
    public static string Folder => Path.Combine(AppSettings.Folder, "updates");

    /// <summary>A build made for testing the updater reads its releases elsewhere (msbuild -p:UpdateTestFeed=...); a normal build has no such value.</summary>
    internal static readonly string? TestFeed = Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "UpdateTestFeed")?.Value;

    /// <summary>The models Setup put beside this copy.</summary>
    internal static string? Models() => ModelMark.Of(Path.Combine(AppContext.BaseDirectory, "models"));

    internal static UpdateFeed Feed() => TestFeed is { Length: > 0 } test ? new(releases: test + "releases.json", downloads: test) : new();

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
            Update = await Task.Run(() => Releases().NewerAsync(Current, Models()));
            Set(Update is null ? Step.UpToDate : Step.Available);
        }
        catch (UpdateCheckException e) { Set(Step.Idle, quiet ? null : e.Message); }
    }

    /// <summary>Downloads the installer (it resumes after a stop) and checks its SHA-256. With <see cref="Keys"/>, its signature is looked at first.</summary>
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
            update = await Task.Run(async () =>
            {
                var known = await SignedAsync(update, Releases(), Keys, cancel.Token);
                UpdateFolder.Clean(Folder, Current, keep: known.Version);
                await new PackDownloader().InstallAsync(known.AsPack(), Folder, progress, cancel.Token);
                return known;
            });
            Update = update;
            Set(Step.Ready);
        }
        catch (NotSignedException e) { Drop(e); }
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
            await Task.Run(() => Launch(update, Keys, Open));
        }
        catch (NotSignedException e) { Drop(e); return; }
        catch (PackDownloadException e) { Set(Step.Available, e.Message); return; }
        catch (ModelsChangedException e) { Set(Step.Idle, e.Message); return; }          // the next look finds the whole installer
        catch (Win32Exception e) when (e.NativeErrorCode == 1223) { Set(Step.Ready, "Not installed: permission denied."); return; }
        catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException) { Set(Step.Ready, e.Message); return; }
        (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }

    /// <summary>Why AHS can't be replaced right now, or null.</summary>
    private string? Blocked()
    {
        if (studio?.State.Paths.IsDevelopment == true) return "This copy runs from source. Update from the release page.";
        if (studio?.Job is { } job) return $"{job.What} is still running.";
        if (studio?.State.Job is { Finished: false }) return "A song is still being processed.";
        return OthersOpen() ? "Close the other AHS window first." : null;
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

    /// <summary>The update with its signature, which fits what GitHub lists for it. Without keys it is as it was.</summary>
    internal static async Task<AppUpdate> SignedAsync(AppUpdate update, UpdateFeed releases, IReadOnlyList<string> keys, CancellationToken cancel = default)
    {
        if (keys.Count == 0) return update;
        update = update with { Signature = await releases.SignatureAsync(update, cancel) };
        return update.IsSigned(update.Size, update.Sha256, keys) ? update : throw new NotSignedException();
    }

    private sealed class NotSignedException() : Exception("The signature is missing or wrong. Don't install this update, check again later.");

    /// <summary>It is not offered any more: neither its button nor its notes. The next check asks again.</summary>
    private void Drop(NotSignedException e)
    {
        Update = null;
        Set(Step.Idle, e.Message);
    }

    private sealed class ModelsChangedException() : Exception("AHS's models changed since the check. Check again.");

    /// <summary>Checks the installer once more (it may have waited a while), a small one against the models that are here, and starts it.</summary>
    internal static void Launch(AppUpdate update, IReadOnlyList<string> keys, Action<ProcessStartInfo> open)
    {
        if (update.IsSmall && update.FileName != UpdateFeed.SmallName(update.Version, Models() ?? "none")) throw new ModelsChangedException();
        string setup = update.PathIn(Folder);
        // Held open so it can't be exchanged between the check and the start.
        using var hold = new FileStream(setup, FileMode.Open, FileAccess.Read, FileShare.Read);
        string sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(hold)).ToLowerInvariant();
        if (hold.Length != update.Size || sha256 != update.Sha256) throw new PackDownloadException("The installer changed. Download it again.");
        if (keys.Count > 0 && !update.IsSigned(hold.Length, sha256, keys)) throw new NotSignedException();
        open(new ProcessStartInfo(setup, UpdateFolder.SetupArguments(Environment.ProcessId)) { UseShellExecute = true });
    }

    /// <summary>At start: removes installers already used, then looks for a newer release unless Settings says not to.</summary>
    public async Task AtStart()
    {
        if (studio?.State.Paths.IsDevelopment == true) return;
        var cleaned = CleanAsync();
        await LookAsync();
        await cleaned;
    }

    /// <summary>How long it waits before it tries once more to remove a used installer. After the last one, the next start does.</summary>
    internal IReadOnlyList<TimeSpan> CleansAgain { get; init; } = [.. new[] { 2, 5, 10, 20, 60, 300 }.Select(s => TimeSpan.FromSeconds(s))];

    /// <summary>The installer that opened AHS still runs for a moment, and its file can't go before it has ended.</summary>
    private async Task CleanAsync()
    {
        foreach (var wait in CleansAgain)
        {
            if (await Task.Run(() => UpdateFolder.Clean(Folder, Current))) return;
            await Task.Delay(wait);
        }
        await Task.Run(() => UpdateFolder.Clean(Folder, Current));
    }

    private async Task LookAsync()
    {
        if (!AppSettings.Load().CheckUpdates) return;
        await Task.Delay(TimeSpan.FromSeconds(3));           // the window first
        await CheckAsync(quiet: true);
    }
}
