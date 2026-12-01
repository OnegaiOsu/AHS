using HSAssist.Core.Audio;
using HSAssist.Core.Models;

namespace HSAssist.Core.Separation;

/// <summary>Audio in, named stems out. Implemented by single models and by ensembles alike.</summary>
public interface IStemSeparator : IModel
{
    int SampleRate { get; }
    IReadOnlyList<string> Stems { get; }

    /// <summary>Separates <paramref name="mix"/>, which may be at any sample rate or channel count.</summary>
    StemSet Separate(AudioBuffer mix, IProgress<double>? progress = null, CancellationToken cancellationToken = default);
}

/// <summary>Separated stems by name, all at the same sample rate and length.</summary>
public sealed class StemSet
{
    private readonly Dictionary<string, AudioBuffer> _stems;

    public StemSet(IEnumerable<KeyValuePair<string, AudioBuffer>> stems)
    {
        _stems = new Dictionary<string, AudioBuffer>(stems, StringComparer.OrdinalIgnoreCase);
    }

    public IEnumerable<string> Names => _stems.Keys;
    public AudioBuffer this[string stem] => _stems.TryGetValue(stem, out var audio)
        ? audio
        : throw new KeyNotFoundException($"No stem named '{stem}'. Available: {string.Join(", ", _stems.Keys)}.");
    public bool Contains(string stem) => _stems.ContainsKey(stem);
}
