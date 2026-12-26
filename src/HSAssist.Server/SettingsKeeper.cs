using HSAssist.Plugins;

namespace HSAssist.Server;

/// <summary>A device's settings for its project.</summary>
/// <param name="ClassId">The plug-in they are from (null: whichever the device has).</param>
/// <param name="ByApp">The app set a value; false: they were changed in the plug-in's window.</param>
public sealed record KeptSettings(string Lane, string Device, string? ClassId, string State, bool ByApp = false);

/// <summary>
/// Saves the settings that plug-ins in use hand over (<see cref="Ops.SettingsChanged"/>) in their projects, in order and on a thread of
/// its own: chains.json is megabytes, and every answer of the plug-in host waits behind the thread that hears them.
/// </summary>
public sealed class SettingsKeeper
{
    private readonly object _gate = new();
    /// <summary>What is not saved yet: the last of each device, in the order they came.</summary>
    private readonly List<DeviceSettings> _waiting = [];
    private readonly Dictionary<string, DateTime> _saved = new(StringComparer.Ordinal);
    private readonly HashSet<string> _refusing = new(StringComparer.Ordinal);
    private bool _writing;
    private long _taken;

    /// <summary>Puts settings into a project's folder. The app makes them steps to undo.</summary>
    public Action<string, IReadOnlyList<KeptSettings>> Write { get; set; } = (folder, all) => ChainEndpoints.SetStates(folder, all);

    /// <summary>A plug-in does not hand over its settings: the project's folder, the lane and the device. Once until it does.</summary>
    public event Action<string, string, string>? Refused;
    /// <summary>They cannot be written (why): once, and it goes on trying. Null: now they were.</summary>
    public event Action<string?>? Failed;

    /// <summary>The latest <see cref="DeviceSettings.At"/> that is saved: read before the chains, it says what an arrangement made of them has.</summary>
    public long Taken => Volatile.Read(ref _taken);

    /// <summary>When a device's settings were saved last since the app started (null: they were not).</summary>
    public DateTime? SavedAt(string key) { lock (_gate) return _saved.TryGetValue(key, out var at) ? at : null; }

    /// <summary>What the host said: returns at once.</summary>
    internal void Take(DeviceSettings told)
    {
        if (told.State is null)
        {
            lock (_gate) if (!_refusing.Add(told.Key)) return;
            var (folder, lane, device) = PluginService.PartsOf(told.Key);
            Refused?.Invoke(folder, lane, device);
            return;
        }
        lock (_gate)
        {
            _refusing.Remove(told.Key);
            // With a change by hand that waits, it stays one by hand.
            if (_waiting.Find(w => w.Key == told.Key) is { } before)
            {
                _waiting.Remove(before);
                if (!before.ByApp) told = told with { ByApp = false };
            }
            _waiting.Add(told);
            if (_writing) return;
            _writing = true;
        }
        _ = Task.Run(Work);
    }

    /// <summary>Waits until all that was told is saved; false when that takes longer.</summary>
    public bool Flush(TimeSpan wait)
    {
        long until = Environment.TickCount64 + (long)wait.TotalMilliseconds;
        lock (_gate)
        {
            while (_writing)
            {
                long left = until - Environment.TickCount64;
                if (left <= 0 || !Monitor.Wait(_gate, (int)Math.Min(left, int.MaxValue))) return !_writing;
            }
            return true;
        }
    }

    private void Work()
    {
        bool failing = false;
        while (true)
        {
            List<DeviceSettings> now;
            lock (_gate)
            {
                now = [.. _waiting];
                if (now.Count == 0) { _writing = false; Monitor.PulseAll(_gate); return; }
            }
            bool written = true;
            try
            {
                foreach (var project in now.GroupBy(t => PluginService.PartsOf(t.Key).OutDir, StringComparer.Ordinal))
                    Write(project.Key, [.. project.Select(t => { var (_, lane, device) = PluginService.PartsOf(t.Key); return new KeptSettings(lane, device, t.ClassId, t.State!, t.ByApp); })]);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                if (!failing) Failed?.Invoke(e.Message);
                failing = true;
                // The file is held by another program, or the disk is full: that may pass.
                if (e is IOException or UnauthorizedAccessException) { Thread.Sleep(1000); continue; }
                written = false;
            }
            lock (_gate)
            {
                foreach (var told in now)
                {
                    _waiting.RemoveAll(w => ReferenceEquals(w, told));
                    if (!written) continue;
                    _saved[told.Key] = DateTime.UtcNow;
                    if (told.At > _taken) Volatile.Write(ref _taken, told.At);
                }
            }
            // chains.json with very large ones went through memory several times over.
            if (now.Any(t => StateStore.IsKept(t.State!))) GC.Collect(2, GCCollectionMode.Forced, blocking: false);
            if (failing && written) { failing = false; Failed?.Invoke(null); }
        }
    }
}
