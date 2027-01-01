using AHS.Plugins;

namespace AHS.PluginHost.Live;

/// <summary>
/// The lanes' hits as the audio thread plays them. A lane an edit left alone keeps the ones it had: an edit to one track
/// costs what that track costs, however many hits the others have. One per load; the next load is given it.
/// </summary>
internal sealed class LaneHits(LiveArrangement arrangement, int rate, IReadOnlySet<string> unchanged, LaneHits? before)
{
    private sealed record Lane(int Index, (string Path, float[][]? Data)[] Samples, LiveHitState[] States);

    private readonly int _rate = rate;
    private LaneHits? _before = before;
    private readonly Dictionary<string, Lane> _done = new(StringComparer.Ordinal);
    private readonly ILookup<int, LiveHit> _hits = arrangement.Hits.ToLookup(h => h.Lane);
    /// <summary>How many lanes went on with the hits they had.</summary>
    public int Kept { get; private set; }

    private Lane? Held(int lane) =>
        _before is { } last && last._rate == _rate && unchanged.Contains(arrangement.Lanes[lane].Id) ? last._done.GetValueOrDefault(arrangement.Lanes[lane].Id) : null;

    /// <summary>Every hit in time order (at the same frame in the lanes' order).</summary>
    /// <param name="audio">A sample's data now, or null when the file is gone.</param>
    public LiveHitState[] All(Func<string, float[][]?> audio)
    {
        var all = new List<LiveHitState>(arrangement.Hits.Count);
        // Hits in no lane stay in the list, but the mixer plays nothing for them.
        foreach (var group in _hits.Where(g => g.Key < 0 || g.Key >= arrangement.Lanes.Count))
            all.AddRange(group.Select(h => State(h, h.Sample is { } path ? audio(path) : null)));
        for (int l = 0; l < arrangement.Lanes.Count; l++)
        {
            Lane made;
            if (Held(l) is { } held && held.Samples.All(s => ReferenceEquals(audio(s.Path), s.Data)))
            {
                int index = l;
                made = held.Index == l ? held : held with { Index = l, States = Array.ConvertAll(held.States, s => s with { Lane = index }) };
                Kept++;
            }
            else
            {
                var samples = _hits[l].Select(h => h.Sample).OfType<string>().Distinct(StringComparer.Ordinal).ToDictionary(p => p, audio, StringComparer.Ordinal);
                made = new Lane(l, [.. samples.Select(s => (s.Key, s.Value))],
                                [.. _hits[l].Select(h => State(h, h.Sample is { } path ? samples[path] : null)).OrderBy(h => h.Frame)]);
            }
            _done[arrangement.Lanes[l].Id] = made;
            all.AddRange(made.States);
        }
        _before = null;         // not one behind the other from the first load on
        return [.. all.OrderBy(h => h.Frame)];
    }

    private LiveHitState State(LiveHit h, float[][]? data) =>
        new((long)Math.Round(h.Time * _rate), h.Lane, data, h.Start, h.End > 0 ? h.End : data?[0].Length ?? 0, h.Left, h.Right, h.Step, h.Velocity,
            h.Note is { } note ? Math.Clamp(note, 0, 127) : -1, h.NoteSeconds is { } length ? Math.Max(1, (int)(length * _rate)) : 0,
            h.PostGain, h.PanL, h.PanR, h.FadeIn, h.FadeOut);
}
