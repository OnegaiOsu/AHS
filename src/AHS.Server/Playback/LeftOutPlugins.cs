using HSAssist.Plugins;

namespace HSAssist.Server.Playback;

/// <summary>
/// The plug-ins playback goes without, and why: they failed or took the plug-in process down as they were loaded, or the user did not
/// wait for them. The rest plays. Each is left out until it is another plug-in or has other settings, or is to be tried again. An export
/// takes no notice of this: a file without a plug-in the project has would be wrong.
/// </summary>
public sealed class LeftOutPlugins
{
    private sealed record Entry(string Path, string ClassId, string State, string Why)
    {
        public bool Is(LiveDevice d) => (Path, ClassId, State) == (d.Path, d.ClassId, d.State);
    }

    private readonly object _lock = new();
    private readonly Dictionary<(string Lane, string Device), Entry> _all = [];
    private int _version;

    /// <summary>Goes up when playback is to try one again.</summary>
    internal int Version => Volatile.Read(ref _version);

    /// <summary>Which are left out has changed (on any thread).</summary>
    public event Action? Changed;

    /// <param name="why">As in "Serum 2 …": "could not be loaded: …".</param>
    /// <returns>False: it was left out already.</returns>
    internal bool Add(string lane, LiveDevice d, string why)
    {
        lock (_lock)
        {
            if (_all.TryGetValue((lane, d.Id), out var known) && known.Is(d)) return false;
            _all[(lane, d.Id)] = new(d.Path, d.ClassId, d.State, why);
        }
        Changed?.Invoke();
        return true;
    }

    /// <summary>Why playback goes without this device as it is now (null: it does not).</summary>
    public string? Why(string lane, ChainDevice d)
    {
        lock (_lock) return _all.TryGetValue((lane, d.Id), out var known) && known.Is(ArrangementBuilder.Live(d)) ? known.Why : null;
    }

    /// <summary>From here on it is loaded again.</summary>
    internal void Forget(string lane, string device)
    {
        lock (_lock)
        {
            if (!_all.Remove((lane, device))) return;
            _version++;
        }
        Changed?.Invoke();
    }

    /// <summary>Another project is open.</summary>
    internal void Clear()
    {
        lock (_lock)
        {
            if (_all.Count == 0) return;
            _all.Clear();
            _version++;
        }
        Changed?.Invoke();
    }

    internal int Count { get { lock (_lock) return _all.Count; } }

    /// <summary>What playback is given: the arrangement without them.</summary>
    internal LiveArrangement Without(LiveArrangement a)
    {
        lock (_lock)
        {
            if (_all.Count == 0) return a;
            bool Stays(string owner, LiveDevice d) => !(_all.TryGetValue((owner, d.Id), out var known) && known.Is(d));
            bool Whole(string owner, IEnumerable<LiveDevice> devices) => devices.All(d => Stays(owner, d));
            LiveGroup Group(LiveGroup g) => Whole(g.Id, g.Devices) ? g : g with { Devices = [.. g.Devices.Where(d => Stays(g.Id, d))] };
            return a with
            {
                Lanes = [.. a.Lanes.Select(l => Whole(l.Id, l.Devices.Append(l.Instrument).OfType<LiveDevice>()) ? l
                    : l with { Devices = [.. l.Devices.Where(d => Stays(l.Id, d))], Instrument = l.Instrument is { } i && Stays(l.Id, i) ? i : null })],
                Groups = a.Groups?.Select(Group).ToList(),
                Main = a.Main is { } main ? Group(main) : null,
            };
        }
    }

    /// <summary>A device of an arrangement.</summary>
    internal static LiveDevice? Find(LiveArrangement a, string lane, string device) =>
        a.Lanes.Where(l => l.Id == lane).SelectMany(l => l.Devices.Append(l.Instrument)).Concat((a.Groups ?? []).Append(a.Main).Where(g => g?.Id == lane).SelectMany(g => g!.Devices)).FirstOrDefault(d => d?.Id == device);
}
