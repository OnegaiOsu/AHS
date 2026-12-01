namespace HSAssist.Core.Refinement;

/// <summary>A hit found by the template fit. <see cref="Score"/> is the activation relative to the lane's loud hits.</summary>
public sealed record RefinedHit(int Frame, double Score, bool Locked)
{
    public double Time => MelFeatures.TimeOf(Frame);
}

/// <summary>
/// One lane's sample-guided detection: its templates are fitted to the lane's audio, hits are the
/// peaks of the summed activation above a threshold, and the user's corrections are locks.
/// This follows the research prototype's default arm ("fit + threshold"): corrections never
/// teach the template, because that did not beat locking in the prototype's tests.
/// </summary>
public sealed class LaneRefiner
{
    private const int LockRadius = 3;          // frames (35 ms): a lock covers a peak this close
    private readonly List<int> _added = [];
    private readonly List<int> _rejected = [];

    /// <param name="minGapFrames">Closest two hits may be (5 frames = 58 ms for kick and clap, 3 for hats in the prototype).</param>
    public LaneRefiner(string lane, IReadOnlyList<DrumTemplate> templates, int minGapFrames = 5, double threshold = 0.3)
    {
        if (templates.Count == 0)
            throw new ArgumentException("A lane needs at least one template.", nameof(templates));
        Lane = lane;
        Templates = templates;
        MinGapFrames = minGapFrames;
        Threshold = threshold;
    }

    public string Lane { get; }
    public IReadOnlyList<DrumTemplate> Templates { get; }
    public int MinGapFrames { get; }

    /// <summary>Peak height needed for a hit, relative to the lane's loud hits (1.0 = as strong as those).</summary>
    public double Threshold { get; set; }

    /// <summary>
    /// A hit the earlier transcriber (v1) already found is kept when the fit gives it at least this share
    /// of <see cref="Threshold"/>: the sample confirms v1's hits easily and must be clearly absent to drop one,
    /// while hits v1 missed need the full threshold. (Quiet or filtered hits in an intro otherwise fall
    /// below a threshold set by the section's loudest hits.)
    /// </summary>
    public double PriorKeepRatio { get; set; } = 0.33;

    private int[] _priorFrames = [];

    /// <summary>The lane's activation (sum over its templates), after <see cref="Fit"/>.</summary>
    public float[]? Activation { get; private set; }

    /// <summary>Median height of the 15 strongest peaks: what Score 1.0 means.</summary>
    public double Reference { get; private set; } = 1;

    public NmfdResult? LastFit { get; private set; }

    /// <summary>
    /// Fits the templates to the lane's audio. Known hit frames (e.g. v1's hits) give the fit a head
    /// start: the activation starts at a small random level everywhere, as in the prototype, plus a
    /// bump of ±1 frame at each known hit. Starting at zero elsewhere would stop the fit from ever
    /// finding a hit v1 missed (multiplicative updates cannot grow a zero).
    /// </summary>
    public void Fit(MelSpectrogram audio, NmfdOptions? options = null, IReadOnlyCollection<int>? seedFrames = null)
    {
        float[]? seed = null;
        if (seedFrames is { Count: > 0 })
        {
            var random = new Random(options?.Seed ?? 0);
            double mean = audio.Data.Average(v => (double)v);
            seed = new float[audio.Frames];
            for (int t = 0; t < seed.Length; t++)
                seed[t] = (float)(mean * MelFeatures.Bands / Templates.Count * 0.02 * (0.5 + random.NextDouble()));
            float bump = (float)(mean * MelFeatures.Bands);
            foreach (int f in seedFrames)
                for (int d = -1; d <= 1; d++)
                    if (f + d >= 0 && f + d < seed.Length)
                        seed[f + d] += d == 0 ? bump : 0.5f * bump;
        }
        _priorFrames = seedFrames?.ToArray() ?? [];
        var initial = Templates.Select(_ => seed).ToList();
        LastFit = Nmfd.Fit(audio, Templates, options, initial);

        var sum = new float[audio.Frames];
        foreach (var h in LastFit.Activations)
            for (int t = 0; t < sum.Length; t++) sum[t] += h[t];
        Activation = sum;
        var peaks = Peaks(sum, 1e-12, MinGapFrames).Select(t => (double)sum[t]).OrderDescending().Take(15).ToList();
        Reference = peaks.Count == 0 ? 1 : Median(peaks) + 1e-9;
    }

    public IReadOnlyList<RefinedHit> Hits()
    {
        var activation = Activation ?? throw new InvalidOperationException("Fit the lane first.");
        var frames = Peaks(activation, Threshold * Reference, MinGapFrames);

        // v1's hits that the fit still supports, at the fit's own peak frame near them.
        foreach (int prior in _priorFrames)
        {
            int peak = StrongestNear(prior, 2);
            if (activation[peak] / Reference >= Threshold * PriorKeepRatio && frames.All(f => Math.Abs(f - peak) >= MinGapFrames))
                frames.Add(peak);
        }

        var hits = new List<RefinedHit>();
        foreach (int frame in frames)
        {
            if (_rejected.Any(r => Math.Abs(r - frame) <= LockRadius) || _added.Any(a => Math.Abs(a - frame) <= LockRadius))
                continue;
            hits.Add(new RefinedHit(frame, activation[frame] / Reference, Locked: false));
        }
        hits.AddRange(_added.Select(f => new RefinedHit(f, ScoreAt(f), Locked: true)));
        return hits.OrderBy(h => h.Frame).ToList();
    }

    private int StrongestNear(int frame, int radius)
    {
        var a = Activation!;
        int best = Math.Clamp(frame, 0, a.Length - 1);
        for (int f = Math.Max(0, frame - radius); f <= Math.Min(a.Length - 1, frame + radius); f++)
            if (a[f] > a[best]) best = f;
        return best;
    }

    /// <summary>The user says there is no hit here: it never comes back, whatever the threshold.</summary>
    public void Reject(int frame)
    {
        _added.RemoveAll(a => Math.Abs(a - frame) <= LockRadius);
        _rejected.Add(frame);
    }

    /// <summary>The user says there is a hit here (snapped to the strongest activation within 3 frames).</summary>
    public void Add(int frame)
    {
        if (Activation is { } activation)
        {
            int from = Math.Max(0, frame - LockRadius), to = Math.Min(activation.Length - 1, frame + LockRadius);
            for (int f = from; f <= to; f++)
                if (activation[f] > activation[frame]) frame = f;
        }
        _rejected.RemoveAll(r => Math.Abs(r - frame) <= LockRadius);
        if (_added.All(a => Math.Abs(a - frame) > LockRadius)) _added.Add(frame);
    }

    public IReadOnlyList<int> AddedFrames => _added;
    public IReadOnlyList<int> RejectedFrames => _rejected;

    /// <summary>
    /// Moves the threshold to the value that best separates the user's added hits from the rejected
    /// ones. With only one kind of correction, it may not drop more than 12 % of the current hits,
    /// so a single fix cannot empty a lane (the prototype's guard).
    /// </summary>
    public void Calibrate()
    {
        if (Activation is null || (_added.Count == 0 && _rejected.Count == 0)) return;
        var positives = _added.Select(ScoreAt).ToList();
        var negatives = _rejected.Select(ScoreAt).ToList();

        double best = Threshold;
        (int Score, double Distance) bestKey = (int.MinValue, 0);
        for (int i = 0; i <= 75; i++)
        {
            double t = 0.05 + 0.01 * i;
            int score = positives.Count(s => s >= t) - negatives.Count(s => s >= t);
            var key = (score, -Math.Abs(t - Threshold));
            if (key.CompareTo(bestKey) > 0) { bestKey = key; best = t; }
        }

        if (positives.Count > 0 && negatives.Count > 0)
        {
            Threshold = best;
            return;
        }
        int current = Peaks(Activation, Threshold * Reference, MinGapFrames).Count;
        int proposed = Peaks(Activation, best * Reference, MinGapFrames).Count;
        if (current == 0 || proposed >= 0.88 * current) Threshold = best;
    }

    /// <summary>The strongest activation within 2 frames of <paramref name="frame"/>, relative to the reference.</summary>
    public double ScoreAt(int frame)
    {
        var a = Activation ?? throw new InvalidOperationException("Fit the lane first.");
        int from = Math.Max(0, frame - 2), to = Math.Min(a.Length - 1, frame + 2);
        float max = 0;
        for (int f = from; f <= to; f++) max = Math.Max(max, a[f]);
        return max / Reference;
    }

    /// <summary>Local maxima at or above <paramref name="threshold"/>, at least <paramref name="minGap"/> frames apart (higher wins).</summary>
    internal static List<int> Peaks(float[] h, double threshold, int minGap)
    {
        var candidates = new List<int>();
        for (int t = 1; t < h.Length - 1; t++)
            if (h[t] >= h[t - 1] && h[t] > h[t + 1] && h[t] >= threshold)
                candidates.Add(t);
        var taken = new List<int>();
        foreach (int t in candidates.OrderByDescending(t => h[t]))
            if (taken.All(u => Math.Abs(t - u) >= minGap))
                taken.Add(t);
        taken.Sort();
        return taken;
    }

    private static double Median(List<double> values)
    {
        var sorted = values.Order().ToArray();
        int mid = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[mid] : 0.5 * (sorted[mid - 1] + sorted[mid]);
    }
}
