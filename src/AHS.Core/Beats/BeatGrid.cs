namespace HSAssist.Core.Beats;

/// <summary>A run of grid beats. A steady segment was fitted with one constant tempo.</summary>
public sealed record TempoSegment(int FirstBeat, int LastBeat, double SecondsPerBeat, bool Steady, double MaxResidualMs)
{
    public double Bpm => 60.0 / SecondsPerBeat;
    public int BeatCount => LastBeat - FirstBeat + 1;
}

/// <summary>
/// The song's beat grid: one time per beat, covering the whole song, plus bar structure.
/// Beat 0 is the first downbeat at or before the start of the audio, so its time is ≤ 0;
/// bar lines fall on every <see cref="BeatsPerBar"/>-th beat from there.
/// </summary>
public sealed class BeatGrid
{
    public BeatGrid(IReadOnlyList<double> beatTimes, int beatsPerBar, IReadOnlyList<TempoSegment> segments, double durationSeconds)
    {
        if (beatTimes.Count < 2)
            throw new ArgumentException("A grid needs at least two beats.", nameof(beatTimes));
        for (int i = 1; i < beatTimes.Count; i++)
            if (beatTimes[i] <= beatTimes[i - 1])
                throw new ArgumentException("Beat times must increase.", nameof(beatTimes));
        BeatTimes = beatTimes;
        BeatsPerBar = beatsPerBar;
        Segments = segments;
        DurationSeconds = durationSeconds;
    }

    public IReadOnlyList<double> BeatTimes { get; }
    public int BeatsPerBar { get; }
    public IReadOnlyList<TempoSegment> Segments { get; }
    public double DurationSeconds { get; }

    /// <summary>Time of beat 0 (the first bar line), ≤ 0 s.</summary>
    public double Origin => BeatTimes[0];

    /// <summary>Share of beats that lie in constant-tempo segments.</summary>
    public double SteadyFraction => Segments.Where(s => s.Steady).Sum(s => s.BeatCount) / (double)BeatTimes.Count;

    /// <summary>Fractional beat position of a time; linear between beats, extrapolated past the ends.</summary>
    public double BeatPosition(double time)
    {
        var beats = BeatTimes;
        if (time <= beats[0])
            return (time - beats[0]) / (beats[1] - beats[0]);
        if (time >= beats[^1])
            return beats.Count - 1 + (time - beats[^1]) / (beats[^1] - beats[^2]);

        int lo = 0, hi = beats.Count - 1;
        while (hi - lo > 1)
        {
            int mid = (lo + hi) / 2;
            if (beats[mid] <= time) lo = mid; else hi = mid;
        }
        return lo + (time - beats[lo]) / (beats[hi] - beats[lo]);
    }

    /// <summary>Time of a fractional beat position (the inverse of <see cref="BeatPosition"/>).</summary>
    public double TimeAt(double beatPosition)
    {
        var beats = BeatTimes;
        if (beatPosition <= 0)
            return beats[0] + beatPosition * (beats[1] - beats[0]);
        if (beatPosition >= beats.Count - 1)
            return beats[^1] + (beatPosition - (beats.Count - 1)) * (beats[^1] - beats[^2]);
        int i = (int)Math.Floor(beatPosition);
        return beats[i] + (beatPosition - i) * (beats[i + 1] - beats[i]);
    }

    /// <summary>The same grid moved later by <paramref name="seconds"/> (earlier when negative).</summary>
    public BeatGrid Shifted(double seconds)
    {
        var times = BeatTimes.Select(t => t + seconds).ToList();
        // Keep beat 0 at or before the start of the audio by adding one bar in front if needed.
        if (times[0] > 0)
        {
            double period = times[1] - times[0];
            for (int i = 0; i < BeatsPerBar; i++) times.Insert(0, times[0] - period);
            return new BeatGrid(times, BeatsPerBar,
                Segments.Select(s => s with { FirstBeat = s.FirstBeat + BeatsPerBar, LastBeat = s.LastBeat + BeatsPerBar }).ToList(),
                DurationSeconds);
        }
        return new BeatGrid(times, BeatsPerBar, Segments, DurationSeconds);
    }

    /// <summary>The tempo segment containing a beat, or null for extrapolated beats outside all segments.</summary>
    public TempoSegment? SegmentOf(int beat) => Segments.FirstOrDefault(s => beat >= s.FirstBeat && beat <= s.LastBeat);
}
