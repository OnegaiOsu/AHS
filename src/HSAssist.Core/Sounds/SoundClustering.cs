namespace HSAssist.Core.Sounds;

/// <summary>
/// A merge tree over clips (average-linkage agglomerative clustering on <see cref="ClipExtractor.Distance"/>).
/// Nodes 0..n-1 are the clips; node n + i is the i-th merge. Cutting the tree at a distance gives
/// the sound groups; splitting a group is going one level down the tree, merging two groups is
/// just putting their clips together.
/// </summary>
public sealed class SoundTree
{
    private readonly int[] _left, _right, _size;
    private readonly float[] _height;

    private SoundTree(int leaves, int[] left, int[] right, float[] height, int[] size)
    {
        Leaves = leaves;
        _left = left;
        _right = right;
        _height = height;
        _size = size;
    }

    public int Leaves { get; }
    public int Root => Leaves == 0 ? -1 : Leaves + _left.Length - 1;

    public bool IsLeaf(int node) => node < Leaves;
    public (int Left, int Right) Children(int node) => (_left[node - Leaves], _right[node - Leaves]);
    public float Height(int node) => IsLeaf(node) ? 0 : _height[node - Leaves];
    public int Size(int node) => IsLeaf(node) ? 1 : _size[node - Leaves];

    public IEnumerable<int> ClipsUnder(int node)
    {
        var stack = new Stack<int>();
        stack.Push(node);
        while (stack.Count > 0)
        {
            int n = stack.Pop();
            if (IsLeaf(n)) { yield return n; continue; }
            var (l, r) = Children(n);
            stack.Push(r);
            stack.Push(l);
        }
    }

    /// <summary>The nodes whose subtrees are the groups when no merge above <paramref name="maxHeight"/> is allowed.</summary>
    public List<int> Cut(double maxHeight)
    {
        var groups = new List<int>();
        if (Leaves == 0) return groups;
        var stack = new Stack<int>();
        stack.Push(Root);
        while (stack.Count > 0)
        {
            int n = stack.Pop();
            if (IsLeaf(n) || Height(n) <= maxHeight) { groups.Add(n); continue; }
            var (l, r) = Children(n);
            stack.Push(r);
            stack.Push(l);
        }
        return groups;
    }

    /// <summary>
    /// Builds the tree with the nearest-neighbour chain algorithm (exact average linkage, O(n²) time
    /// and memory: 3,000 clips take a 36 MB distance matrix).
    /// </summary>
    public static SoundTree Build(IReadOnlyList<float[]> shapes, CancellationToken cancellationToken = default)
    {
        int n = shapes.Count;
        if (n == 0) return new SoundTree(0, [], [], [], []);
        if (n == 1) return new SoundTree(1, [], [], [], []);

        // Condensed lower-triangle matrix, updated in place by Lance-Williams.
        var d = new float[(long)n * (n - 1) / 2];
        static long At(int i, int j) => i > j ? (long)i * (i - 1) / 2 + j : (long)j * (j - 1) / 2 + i;
        Parallel.For(1, n, i =>
        {
            for (int j = 0; j < i; j++) d[At(i, j)] = ClipExtractor.Distance(shapes[i], shapes[j]);
        });
        cancellationToken.ThrowIfCancellationRequested();

        var active = new bool[n];
        Array.Fill(active, true);
        var size = Enumerable.Repeat(1, n).ToArray();
        var node = Enumerable.Range(0, n).ToArray();       // tree node currently held in each slot
        var merges = new List<(int A, int B, float H, int Size)>(n - 1);
        var chain = new List<int>();

        while (merges.Count < n - 1)
        {
            if (chain.Count == 0) chain.Add(Array.IndexOf(active, true));
            int a = chain[^1];
            int previous = chain.Count > 1 ? chain[^2] : -1;
            int best = -1;
            float bestD = float.MaxValue;
            for (int k = 0; k < n; k++)
            {
                if (!active[k] || k == a) continue;
                float dk = d[At(a, k)];
                // Prefer the previous chain element on ties, so the chain terminates.
                if (dk < bestD || (dk == bestD && k == previous)) { bestD = dk; best = k; }
            }
            if (best == previous)
            {
                chain.RemoveAt(chain.Count - 1);
                chain.RemoveAt(chain.Count - 1);
                int keep = Math.Min(a, best), gone = Math.Max(a, best);
                int total = size[a] + size[best];
                for (int k = 0; k < n; k++)
                {
                    if (!active[k] || k == a || k == best) continue;
                    d[At(keep, k)] = (size[a] * d[At(a, k)] + size[best] * d[At(best, k)]) / total;
                }
                merges.Add((node[a], node[best], bestD, total));
                active[gone] = false;
                size[keep] = total;
                node[keep] = n + merges.Count - 1;
                if (merges.Count % 256 == 0) cancellationToken.ThrowIfCancellationRequested();
            }
            else chain.Add(best);
        }

        // NN-chain finds merges out of height order; re-order them so parents come after children.
        var order = Enumerable.Range(0, merges.Count).OrderBy(i => merges[i].H).ToArray();
        var renumber = new int[merges.Count];
        for (int i = 0; i < order.Length; i++) renumber[order[i]] = i;
        int Map(int x) => x < n ? x : n + renumber[x - n];
        var left = new int[merges.Count];
        var right = new int[merges.Count];
        var height = new float[merges.Count];
        var sizes = new int[merges.Count];
        for (int i = 0; i < order.Length; i++)
        {
            var m = merges[order[i]];
            left[i] = Map(m.A);
            right[i] = Map(m.B);
            height[i] = m.H;
            sizes[i] = m.Size;
        }
        return new SoundTree(n, left, right, height, sizes);
    }
}

/// <summary>A group of clips that sound alike, with its most typical clip (the medoid).</summary>
public sealed record SoundGroup(int Node, IReadOnlyList<int> Clips, int Medoid, double Spread);

/// <summary>The groups of a song, plus the clips that sounded like no group (for the user to sort or ignore).</summary>
public sealed record SoundGrouping(double CutHeight, IReadOnlyList<SoundGroup> Groups, IReadOnlyList<int> Unsorted);

public static class SoundGroups
{
    /// <summary>
    /// Picks the lowest cut at which groups of at least <paramref name="minSize"/> clips hold
    /// <paramref name="coverage"/> of all clips (on four real songs: 13 to 23 groups at 80 %), then gives
    /// each remaining clip to the group whose typical clip it is closest to, if within the cut;
    /// the rest are unsorted.
    /// </summary>
    public static SoundGrouping Auto(SoundTree tree, IReadOnlyList<float[]> shapes, double coverage = 0.8, int minSize = 5)
    {
        double cut = 0.05;
        List<List<int>> groups = [];
        for (; cut <= 0.6; cut += 0.01)
        {
            groups = tree.Cut(cut).Select(n => tree.ClipsUnder(n).ToList()).ToList();
            if (groups.Where(g => g.Count >= minSize).Sum(g => g.Count) >= coverage * tree.Leaves) break;
        }
        var big = groups.Where(g => g.Count >= minSize).Select(g => Describe(-1, g, shapes)).ToList();
        var members = big.Select(g => g.Clips.ToList()).ToList();
        var unsorted = new List<int>();
        foreach (int clip in groups.Where(g => g.Count < minSize).SelectMany(g => g))
        {
            int best = -1;
            float bestDistance = float.MaxValue;
            for (int k = 0; k < big.Count; k++)
            {
                float d = ClipExtractor.Distance(shapes[clip], shapes[big[k].Medoid]);
                if (d < bestDistance) { bestDistance = d; best = k; }
            }
            if (best >= 0 && bestDistance <= cut) members[best].Add(clip);
            else unsorted.Add(clip);
        }
        var result = big.Select((g, k) => g with { Clips = members[k].Order().ToList() })
            .OrderByDescending(g => g.Clips.Count).ToList();
        return new SoundGrouping(Math.Round(cut, 2), result, unsorted.Order().ToList());
    }

    /// <summary>
    /// Groups at a cut height, largest first. Groups smaller than <paramref name="minSize"/> are kept
    /// (they may be one-off fills or crashes) but come last.
    /// </summary>
    public static List<SoundGroup> FromTree(SoundTree tree, IReadOnlyList<float[]> shapes, double cutHeight, int minSize = 3) =>
        tree.Cut(cutHeight).Select(node => Describe(node, tree.ClipsUnder(node).ToList(), shapes))
            .OrderByDescending(g => g.Clips.Count >= minSize).ThenByDescending(g => g.Clips.Count).ToList();

    public static SoundGroup Describe(int node, IReadOnlyList<int> clips, IReadOnlyList<float[]> shapes)
    {
        // Medoid: the clip with the smallest mean distance to the others (sampled for big groups).
        var probe = clips.Count <= 200 ? clips : clips.Where((_, i) => i % (clips.Count / 200 + 1) == 0).ToList();
        int medoid = clips[0];
        double best = double.MaxValue;
        foreach (int c in clips.Count <= 400 ? clips : probe)
        {
            double mean = probe.Average(o => ClipExtractor.Distance(shapes[c], shapes[o]));
            if (mean < best) { best = mean; medoid = c; }
        }
        return new SoundGroup(node, clips, medoid, best);
    }
}
