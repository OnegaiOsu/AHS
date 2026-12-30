using HSAssist.Core.Audio;
using HSAssist.Core.Models;

namespace HSAssist.Core.Separation;

public sealed record EnsembleMember(IStemSeparator Separator, double Weight);

/// <summary>
/// Runs several separators on the same mix and takes the weighted average of each requested
/// stem. Averaging waveforms is valid here because every member is zero-latency, so their
/// outputs are sample-aligned. The ensemble is itself an <see cref="IStemSeparator"/>.
/// </summary>
public sealed class EnsembleSeparator : IStemSeparator
{
    private readonly EnsembleMember[] _members;

    public EnsembleSeparator(ModelInfo info, IReadOnlyList<string> stems, IEnumerable<EnsembleMember> members, int sampleRate = 44100)
    {
        _members = members.ToArray();
        if (_members.Length == 0)
            throw new ArgumentException("An ensemble needs at least one member.", nameof(members));
        foreach (var member in _members)
        {
            if (member.Weight <= 0)
                throw new ArgumentException($"{member.Separator.Info.Id} has a non-positive weight.", nameof(members));
            var missing = stems.Where(s => !member.Separator.Stems.Contains(s, StringComparer.OrdinalIgnoreCase)).ToList();
            if (missing.Count > 0)
                throw new ArgumentException($"{member.Separator.Info.Id} does not produce: {string.Join(", ", missing)}.", nameof(members));
        }
        Info = info;
        Stems = stems.ToArray();
        SampleRate = sampleRate;
    }

    public ModelInfo Info { get; }
    public int SampleRate { get; }
    public IReadOnlyList<string> Stems { get; }
    public IReadOnlyList<EnsembleMember> Members => _members;

    /// <summary>Raised with each member's own output, so callers can keep or compare them.</summary>
    public event Action<IStemSeparator, StemSet>? MemberSeparated;

    public StemSet Separate(AudioBuffer mix, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        double totalWeight = _members.Sum(m => m.Weight);
        Dictionary<string, AudioBuffer>? sum = null;

        for (int m = 0; m < _members.Length; m++)
        {
            int index = m;
            var memberProgress = progress is null ? null
                : new SyncProgress<double>(p => progress.Report((index + p) / _members.Length));
            var result = _members[m].Separator.Separate(mix, memberProgress, cancellationToken);
            MemberSeparated?.Invoke(_members[m].Separator, result);

            float weight = (float)(_members[m].Weight / totalWeight);
            sum ??= Stems.ToDictionary(s => s, s => AudioBuffer.Silence(SampleRate, 2, LengthAt(mix, SampleRate)));
            foreach (string stem in Stems)
                AddScaled(sum[stem], Resampler.Resample(result[stem].ToStereo(), SampleRate), weight);
        }
        return new StemSet(sum!);
    }

    public void Dispose()
    {
        foreach (var member in _members)
            member.Separator.Dispose();
    }

    private static int LengthAt(AudioBuffer audio, int rate) =>
        audio.SampleRate == rate ? audio.Length : (int)Math.Ceiling(audio.Length * (double)rate / audio.SampleRate);

    private static void AddScaled(AudioBuffer target, AudioBuffer source, float weight)
    {
        for (int c = 0; c < target.ChannelCount; c++)
        {
            var dst = target.Channels[c];
            var src = source.Channels[c];
            int n = Math.Min(dst.Length, src.Length);
            for (int i = 0; i < n; i++)
                dst[i] += src[i] * weight;
        }
    }
}
