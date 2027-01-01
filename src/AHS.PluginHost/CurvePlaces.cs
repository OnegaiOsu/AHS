using System.Globalization;

namespace AHS.PluginHost;

/// <summary>
/// Which places in a plug-in's settings are its curves': what is another there is no change of the user's. Learned while the song plays,
/// from its settings read again and again with no hand on it: a curve's place changes each time the curve has moved, and what comes late
/// from something done in the window changes once.
/// </summary>
internal sealed class CurvePlaces
{
    /// <summary>A place counts once it changed twice in a row, and a curve is known after so many such pairs.</summary>
    internal const int Pairs = 2;
    /// <summary>A curve that moved so many times with nothing else changing is not in the settings at all.</summary>
    internal const int Nowhere = 12;
    /// <summary>After so many readings in a row that differ in more than values, nothing can be learned (settings that are packed or locked).</summary>
    internal const int Unread = 3;

    /// <summary>Where each curve was last seen, and since when.</summary>
    private readonly Dictionary<uint, (double Value, long Since)> _at = [];
    private readonly HashSet<uint> _known = [];
    private readonly HashSet<string> _places = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, int> _pairs = [], _unseen = [];
    private (HashSet<string> Places, HashSet<uint> Moved)? _last;
    private int _unread;

    /// <summary>Its settings say nothing of where something changed.</summary>
    public bool Blind => _unread >= Unread;

    /// <summary>Where the curves are now. One that is gone has moved too: its knob goes back.</summary>
    public void See(IReadOnlyList<(uint Id, double Value)> curves, long now)
    {
        foreach (var (id, value) in curves)
            if (!_at.TryGetValue(id, out var was) || !was.Value.Equals(value)) _at[id] = (value, now);
        if (_at.Count == curves.Count) return;
        foreach (uint gone in _at.Keys.Where(id => !curves.Any(c => c.Id == id)).ToList())
            if (!double.IsNaN(_at[gone].Value)) _at[gone] = (double.NaN, now);
    }

    /// <summary>The curves that moved after a moment.</summary>
    public HashSet<uint> MovedSince(long time) => [.. _at.Where(c => c.Value.Since > time).Select(c => c.Key)];

    public bool Knows(HashSet<uint> curves) => _known.IsSupersetOf(curves);

    /// <summary>A hand is on the plug-in: what changes now is not to be taken for a curve's.</summary>
    public void Hand() => _last = null;

    /// <summary>
    /// Other settings than before, by where they differ: its places have other names in them. Texts that differ in more than numbers and
    /// happen to be equally long differ in bytes.
    /// </summary>
    public bool Elsewhere(IReadOnlySet<string>? differ) => differ is null || differ.Any(p => Byte(p) is not null) && _places.Any(p => Byte(p) is null);

    /// <summary>Other settings: the places may be others too.</summary>
    public void Forget()
    {
        _known.Clear();
        _places.Clear();
        _pairs.Clear();
        _unseen.Clear();
        (_last, _unread) = (null, 0);
    }

    /// <summary>Two readings with no hand on the plug-in in between.</summary>
    /// <param name="differ">Where they differ (null: in more than values).</param>
    /// <param name="moved">The curves that moved in between.</param>
    /// <param name="itself">The places that change without any curve.</param>
    public void Learn(IReadOnlySet<string>? differ, HashSet<uint> moved, HashSet<string> itself)
    {
        if (differ is null)
        {
            _unread++;
            _last = null;
            return;
        }
        _unread = 0;
        bool nothing = Explain(differ, itself);
        foreach (uint id in moved.Where(id => !_known.Contains(id)).ToList())
        {
            _unseen[id] = nothing ? _unseen.GetValueOrDefault(id) + 1 : 0;
            if (_unseen[id] >= Nowhere) _known.Add(id);
        }
        HashSet<string> places = [.. differ.Where(p => !itself.Contains(p))];
        if (_last is { } last)
        {
            HashSet<uint> both = [.. moved.Intersect(last.Moved)];
            HashSet<string> again = [.. places.Intersect(last.Places)];
            if (both.Count > 0)
            {
                _places.UnionWith(again);
                // As many numbers as curves: each has its place.
                if (Numbers(again) >= both.Count)
                    foreach (uint id in both)
                        if ((_pairs[id] = _pairs.GetValueOrDefault(id) + 1) >= Pairs) _known.Add(id);
            }
        }
        _last = (places, moved);
    }

    /// <summary>All of these places are the curves', or change by themselves.</summary>
    public bool Explain(IReadOnlySet<string> differ, HashSet<string> itself)
    {
        List<(int First, int Last)>? runs = null;
        return differ.All(p => Theirs(p) || Beside(p));

        bool Theirs(string place) => itself.Contains(place) || _places.Contains(place);

        // A number is several bytes, and its upper ones change now and then only.
        bool Beside(string place)
        {
            if (Byte(place) is not { } at) return false;
            foreach (var (first, last) in runs ??= Runs(_places.Union(itself)))
            {
                int length = last - first + 1, size = length > 4 ? 8 : 4;
                if (length < 2 || at <= last - size || at >= first + size) continue;
                int step = at < first ? 1 : -1;
                int same = 0;
                for (int i = at + step; i < first || i > last; i += step) if (!differ.Contains(Name(i)) && !Theirs(Name(i))) same++;
                if (same <= 1) return true;
            }
            return false;
        }
    }

    private const string ByteName = "byte ";
    private static string Name(int at) => ByteName + at.ToString(CultureInfo.InvariantCulture);
    private static int? Byte(string place) =>
        place.StartsWith(ByteName, StringComparison.Ordinal) && int.TryParse(place.AsSpan(ByteName.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int at) ? at : null;

    /// <summary>The bytes among some places that stand together (one in between may have stayed the same by chance).</summary>
    private static List<(int First, int Last)> Runs(IEnumerable<string> places)
    {
        var runs = new List<(int First, int Last)>();
        foreach (int at in places.Select(Byte).OfType<int>().Order())
            if (runs.Count > 0 && at - runs[^1].Last <= 2) runs[^1] = (runs[^1].First, at); else runs.Add((at, at));
        return runs;
    }

    /// <summary>How many numbers these places are, at least those of 4 bytes.</summary>
    private static int Numbers(HashSet<string> places) => places.Count(p => Byte(p) is null) + Runs(places).Sum(r => (r.Last - r.First + 4) / 4);
}
