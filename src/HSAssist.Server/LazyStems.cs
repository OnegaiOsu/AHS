using HSAssist.Core.Audio;

namespace HSAssist.Server;

/// <summary>
/// A song's kit stems by name, decoded only when a feature reads one (ghosts, closest sounds, a stem's
/// playback file) and let go once it is done with it: kept whole they were most of the app's memory.
/// </summary>
public sealed class LazyStems(IReadOnlyList<string> names, Func<string, AudioBuffer> load)
{
    private readonly Dictionary<string, WeakReference<AudioBuffer>> _loaded = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> Names { get; } = names;

    public AudioBuffer this[string name]
    {
        get
        {
            lock (_loaded)
            {
                if (_loaded.TryGetValue(name, out var weak) && weak.TryGetTarget(out var known)) return known;
                if (!Names.Contains(name, StringComparer.OrdinalIgnoreCase)) throw new KeyNotFoundException($"No stem '{name}'.");
                var audio = load(name);
                _loaded[name] = new WeakReference<AudioBuffer>(audio);
                return audio;
            }
        }
    }
}
