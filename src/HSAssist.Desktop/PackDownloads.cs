using HSAssist.Core.Packs;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>
/// The components that are being downloaded, one after the other, whether a window shows them or not. What was asked for is in the
/// settings until it is there: a download that was cut off, by a lost connection or because AHS was closed, goes on where it
/// stopped. For the UI thread.
/// </summary>
public sealed class PackDownloads(Studio studio)
{
    private readonly List<PackInfo> _asked = [];
    private readonly Dictionary<string, string> _errors = [];
    private CancellationTokenSource? _stop;

    internal PackDownloader Downloader { get; set; } = new();
    /// <summary>How long it waits for a lost connection to come back, each time it does not.</summary>
    internal TimeSpan[] Waits { get; set; } = [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5)];

    /// <summary>Another one, or the one that runs is further.</summary>
    public event Action? Changed;

    /// <summary>The one that is being downloaded.</summary>
    public PackInfo? Current { get; private set; }
    public PackProgress? Progress { get; private set; }
    /// <summary>The connection is lost: what it does about it.</summary>
    public string? Lost { get; private set; }

    /// <summary>Whether it is being downloaded, or waits for its turn.</summary>
    public bool Asked(PackInfo pack) => _asked.Contains(pack);

    /// <summary>Why its last download ended without it.</summary>
    public string? ErrorOf(PackInfo pack) => _errors.GetValueOrDefault(pack.Id);

    /// <summary>What was asked for before and is not there yet goes on.</summary>
    public void AtStart() => Start([.. AppSettings.Load().Downloads.Select(studio.State.Packs.Find).OfType<PackInfo>()]);

    public void Start(params PackInfo[] packs)
    {
        foreach (var pack in packs)
        {
            _errors.Remove(pack.Id);
            if (!_asked.Contains(pack)) _asked.Add(pack);
        }
        Tell();
        if (_stop is null && _asked.Count > 0) _ = Run();
    }

    /// <summary>Not wanted any more. What is there of it stays, for another time.</summary>
    public void Stop(PackInfo pack)
    {
        _asked.Remove(pack);
        if (Current == pack) _stop?.Cancel();
        Tell();
    }

    private void Tell()
    {
        var settings = AppSettings.Load();
        List<string> asked = [.. _asked.Select(p => p.Id)];
        if (!asked.SequenceEqual(settings.Downloads)) (settings with { Downloads = asked }).Save();
        Changed?.Invoke();
    }

    private async Task Run()
    {
        while (_asked.FirstOrDefault() is { } pack)
        {
            using var stop = _stop = new CancellationTokenSource();
            Current = pack;
            Changed?.Invoke();
            try
            {
                await Fetch(pack, stop.Token);
                _asked.Remove(pack);
                studio.Say(pack.Kind == PackInfo.Gpu ? $"{pack.Title} installed. Restart AHS to use it." : $"{pack.Title} installed.", info: true);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { studio.Say($"{pack.Title}: download stopped (it resumes next time).", info: true); }
            catch (Exception e) when (e is PackDownloadException or PackUnavailableException or IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                _asked.Remove(pack);
                _errors[pack.Id] = e.Message;
                studio.Say($"{pack.Title}: {e.Message}");
            }
            (_stop, Current, Progress, Lost) = (null, null, null, null);
            Tell();
        }
    }

    private async Task Fetch(PackInfo pack, CancellationToken stop)
    {
        var progress = new Progress<PackProgress>(p =>
        {
            if (Current != pack || stop.IsCancellationRequested) return;
            (Progress, Lost) = (p, null);
            Changed?.Invoke();
        });
        for (int lost = 0; ; lost++)
        {
            try
            {
                await Task.Run(() => Downloader.InstallAsync(pack, PackStore.TargetOf(pack, studio.State.Paths), progress, stop), stop);
                return;
            }
            catch (PackDownloadException e) when (e.MayPass)
            {
                App.Trace($"{pack.Id}: {e.Message}");
                var wait = Waits[Math.Min(lost, Waits.Length - 1)];
                Lost = $"No connection. It goes on by itself; the next try is at {DateTime.Now + wait:HH:mm:ss}.";
                Changed?.Invoke();
                await Task.Delay(wait, stop);
            }
        }
    }
}
