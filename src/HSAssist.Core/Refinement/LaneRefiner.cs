namespace HSAssist.Core.Refinement;

/// <summary>
/// A hit found by the template fit. <see cref="Score"/> is the activation relative to a typical hit
/// on the lane (<see cref="LaneRefiner.Reference"/>). <see cref="FromPrior"/>: the hit is one of the
/// earlier transcriber's (v1's) hits that the fit kept.
/// </summary>
public sealed record RefinedHit(int Frame, double Score, bool Locked, bool FromPrior = false)
{
    public double Time => MelFeatures.TimeOf(Frame);
}

/// <summary>
/// One lane's sample-guided detection: its templates are fitted to the lane's audio, hits are the
/// peaks of the summed activation, and the user's corrections are locks. The fit refines v1's hits
/// rather than replacing them: a v1 hit stays unless the sample is clearly absent there, and a hit
/// v1 did not find needs to be as strong as v1's typical hit and to pass the caller's check of the
/// audio. Corrections never teach the template (that did not beat locking in the prototype's tests).
/// </summary>
public sealed class LaneRefiner
{
    private const int LockRadius = 3;          // frames (35 ms): a lock covers a peak this close
    private const int MinReferenceHits = 8;
    private readonly List<int> _added = [];
    private readonly List<int> _rejected = [];
    private int[] _priorFrames = [];

    /// <param name="minGapFrames">Closest two hits may be (5 frames = 58 ms for kick and clap, 3 for hats in the prototype).</param>
    public LaneRefiner(string lane, IReadOnlyList<DrumTemplate> templates, int minGapFrames = 5, double threshold = DefaultThreshold)
    {
        if (templates.Count == 0)
            throw new ArgumentException("A lane needs at least one template.", nameof(templates));
        Lane = lane;
        Templates = templates;
        MinGapFrames = minGapFrames;
        Threshold = threshold;
    }

    public const double DefaultThreshold = 1.0;

    public string Lane { get; }
    public IReadOnlyList<DrumTemplate> Templates { get; }
    public int MinGapFrames { get; }

    /// <summary>
    /// Peak height a hit v1 did not find needs, relative to <see cref="Reference"/> (1.0 = as strong as
    /// v1's typical hit on this lane). v1's own hits need only <see cref="PriorKeepRatio"/> of it.
    /// </summary>
    public double Threshold { get; set; }

    /// <summary>
    /// A v1 hit is kept when the fit gives it at least this share of <see cref="Threshold"/>: the sample
    /// confirms v1's hits easily and must be clearly absent to drop one (quiet or filtered hits in an
    /// intro otherwise fall away).
    /// </summary>
    public double PriorKeepRatio { get; set; } = 0.1;

    /// <summary>
    /// Below this <see cref="SampleMatch"/> the sample does not sound like the lane's hits, so the fit
    /// only confirms v1's hits and adds none. (Measured on two songs: kick and hat samples matched at
    /// 0.23 to 0.74, snare samples that did not sound like the song's snare at 0.007 to 0.024.)
    /// </summary>
    public double MinSampleMatch { get; set; } = DefaultMinSampleMatch;

    public const double DefaultMinSampleMatch = 0.1;

    /// <summary>The lane's activation (sum over its templates), after <see cref="Fit"/>.</summary>
    public float[]? Activation { get; private set; }

    /// <summary>
    /// What Score 1.0 means: the median activation at v1's clear hits (those passed as reference
    /// frames to <see cref="Fit"/>). Without enough of them, 0.4 of the median of the 15 strongest
    /// peaks (a guess: clear v1 hits measured 0.25 to 0.75 of that when the sample matched).
    /// </summary>
    public double Reference { get; private set; } = 1;

    /// <summary>
    /// How well the sample explains v1's clear hits: their median activation relative to the median of
    /// the 15 strongest peaks. Null when there were too few clear v1 hits to tell.
    /// </summary>
    public double? SampleMatch { get; private set; }

    public NmfdResult? LastFit { get; private set; }

    /// <summary>
    /// Fits the templates to the lane's audio. Known hit frames (v1's hits) give the fit a head
    /// start: the activation starts at a small random level everywhere, as in the prototype, plus a
    /// bump of ±1 frame at each known hit. Starting at zero elsewhere would stop the fit from ever
    /// finding a hit v1 missed (multiplicative updates cannot grow a zero).
    /// </summary>
    /// <param name="referenceFrames">v1 hits with a clear attack in the lane's audio; they set <see cref="Reference"/>.</param>
    public void Fit(MelSpectrogram audio, NmfdOptions? options = null, IReadOnlyCollection<int>? seedFrames = null,
                    IReadOnlyCollection<int>? referenceFrames = null)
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

        var top = Peaks(sum, 1e-12, MinGapFrames).Select(t => (double)sum[t]).OrderDescending().Take(15).ToList();
        double topReference = top.Count == 0 ? 1 : Median(top) + 1e-9;
        var atReference = (referenceFrames ?? []).Where(f => f >= 0 && f < sum.Length).Select(f => (double)sum[StrongestNear(f, 2)]).ToList();
        if (atReference.Count >= MinReferenceHits)
        {
            Reference = Median(atReference) + 1e-9;
            SampleMatch = Reference / topReference;
        }
        else
        {
            Reference = 0.4 * topReference;
            SampleMatch = null;
        }
    }

    /// <summary>Whether hits v1 did not find may be added (the sample matches the lane's sound well enough).</summary>
    public bool MayAdd => SampleMatch is not { } match || match >= MinSampleMatch;

    /// <param name="confirmNew">Extra check for a hit v1 did not find (e.g. a clear attack in the audio at that frame).</param>
    /// <param name="attackAt">Whether the audio shows an attack at a v1 hit's frame: such a hit stays even
    /// when the fit gives it little. (On two hard EDM songs nearly every v1 hit the fit scored low still had
    /// a clear attack in its stem: filtered build-up kick rolls, and loud snares unlike the chosen sample.)</param>
    public IReadOnlyList<RefinedHit> Hits(Func<int, bool>? confirmNew = null, Func<int, bool>? attackAt = null)
    {
        var activation = Activation ?? throw new InvalidOperationException("Fit the lane first.");
        var frames = new List<(int Frame, bool Prior)>();

        // v1's hits that the fit still supports or that show an attack, at the fit's own peak frame near them.
        foreach (int prior in _priorFrames)
        {
            int peak = StrongestNear(prior, 2);
            bool keep = activation[peak] / Reference >= Threshold * PriorKeepRatio || (attackAt?.Invoke(prior) ?? false);
            if (keep && frames.All(f => Math.Abs(f.Frame - peak) >= MinGapFrames))
                frames.Add((peak, true));
        }

        // Strong peaks v1 did not have.
        if (MayAdd)
            foreach (int peak in Peaks(activation, Threshold * Reference, MinGapFrames))
                if (frames.All(f => Math.Abs(f.Frame - peak) >= MinGapFrames) && (confirmNew is null || confirmNew(peak)))
                    frames.Add((peak, false));

        var hits = new List<RefinedHit>();
        foreach (var (frame, prior) in frames)
        {
            if (_rejected.Any(r => Math.Abs(r - frame) <= LockRadius) || _added.Any(a => Math.Abs(a - frame) <= LockRadius))
                continue;
            hits.Add(new RefinedHit(frame, activation[frame] / Reference, Locked: false, FromPrior: prior));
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
        for (int i = 0; i <= 295; i++)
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
        int current = Hits().Count;
        double previous = Threshold;
        Threshold = best;
        if (current > 0 && Hits().Count < 0.88 * current) Threshold = previous;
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
