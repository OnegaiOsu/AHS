namespace HSAssist.Core.Beats;

/// <param name="MaxResidualSeconds">How far a detected beat may sit from the constant-tempo line
/// predicted by the beats before it and still count as on it.</param>
/// <param name="MinSteadyBeats">Shortest run of beats accepted as a constant-tempo segment.</param>
/// <param name="MaxOutliersInRow">Detected beats allowed to miss the line in a row before a steady
/// segment is ended. Isolated misses are detector jitter; a run of misses is a tempo change.</param>
public sealed record BeatGridOptions(double MaxResidualSeconds = 0.020, int MinSteadyBeats = 8, int MaxOutliersInRow = 3);

/// <summary>
/// Turns detected beats into a <see cref="BeatGrid"/>:
/// <list type="number">
/// <item>Detected beats are numbered, so a missed beat leaves a gap in the numbering.</item>
/// <item>The numbered beats are split into the longest runs that follow one constant tempo, and
/// neighbouring runs that share a tempo and phase are joined. Runs are replaced by their fitted
/// line, which removes the detector's frame jitter on steady EDM; beats outside any run (a live
/// drummer drifting) are kept as detected.</item>
/// <item>Runs detected at double or half the song's main tempo (the classic octave error) are
/// brought back to the main tempo, and the whole fit is redone.</item>
/// <item>Where the runs before and after a stretch lie on one common line (one tempo and phase,
/// as in music produced to a click), the beats detected in between are replaced by that line.
/// This fixes breakdowns where the detector drifts onto the off-beat or loses the pulse.</item>
/// <item>Bars come from one meter and phase, voted for by the detected downbeats.</item>
/// </list>
/// </summary>
public static class BeatGridBuilder
{
    public static BeatGrid Build(DetectedBeats detected, double durationSeconds, BeatGridOptions? options = null)
    {
        options ??= new BeatGridOptions();
        var beats = RemoveDoubleDetections(detected.Beats);
        if (beats.Length < options.MinSteadyBeats)
            return Fallback(durationSeconds);

        var fit = Fit(beats, options);
        var corrected = CorrectTempoOctaves(beats, fit, detected.Downbeats);
        if (corrected is not null)
        {
            beats = RemoveDoubleDetections(corrected);
            fit = Fit(beats, options);
        }
        var bridged = BridgeSections(beats, fit, options);
        if (bridged is not null)
        {
            // Keep the bridged fit only if it leaves more of the song on steady runs.
            var bridgedFit = Fit(bridged, options);
            if (SteadyCoverage(bridgedFit) > SteadyCoverage(fit))
                (beats, fit) = (bridged, bridgedFit);
        }

        var gridTimes = GridTimes(beats, fit);
        var segments = DescribeSegments(fit, gridTimes);
        var (beatsPerBar, phase) = ChooseMeter(gridTimes, detected.Downbeats);
        return Extend(gridTimes, segments, beatsPerBar, phase, durationSeconds);
    }

    // ---- Numbering and fitting -------------------------------------------------------------

    private sealed record Fitted(int[] Index, List<Run> Runs);

    /// <summary>A steady run: detected beats <c>First..Last</c> (array positions) on one line.</summary>
    private sealed record Run(int First, int Last, List<int> Members, LineFit Line);

    private static Fitted Fit(double[] beats, BeatGridOptions options)
    {
        int[] index = NumberBeats(beats);
        var runs = new List<Run>();
        for (int start = 0; start < beats.Length;)
        {
            var run = GrowRun(beats, index, start, options);
            if (run is null) { start++; continue; }
            runs.Add(run);
            start = run.Last + 1;
        }
        return new Fitted(index, JoinRuns(runs, beats, index, options));
    }

    /// <summary>Share of the numbered beats that fall inside steady runs.</summary>
    private static double SteadyCoverage(Fitted fit) =>
        fit.Runs.Sum(r => fit.Index[r.Last] - fit.Index[r.First] + 1) / (double)(fit.Index[^1] + 1);

    /// <summary>Drops a beat that follows the previous one by less than 60 % of the typical beat period.</summary>
    private static double[] RemoveDoubleDetections(double[] beats)
    {
        if (beats.Length < 3) return beats;
        double period = Median(Intervals(beats));
        var kept = new List<double> { beats[0] };
        foreach (double b in beats.Skip(1))
            if (b - kept[^1] >= 0.6 * period)
                kept.Add(b);
        return kept.ToArray();
    }

    /// <summary>Gives each detected beat a beat number; a gap of about two periods skips one number.</summary>
    private static int[] NumberBeats(double[] beats)
    {
        var intervals = Intervals(beats);
        var index = new int[beats.Length];
        for (int i = 1; i < beats.Length; i++)
        {
            int from = Math.Max(0, i - 1 - 8), to = Math.Min(intervals.Length, i - 1 + 9);
            double period = Median(intervals[from..to]);
            index[i] = index[i - 1] + Math.Max(1, (int)Math.Round(intervals[i - 1] / period));
        }
        return index;
    }

    /// <summary>
    /// Grows a constant-tempo run from <paramref name="start"/>. Each next beat is checked against
    /// the line through the run so far: within tolerance it joins (and the line is refitted),
    /// otherwise it is skipped as an outlier; too many outliers in a row end the run.
    /// </summary>
    private static Run? GrowRun(double[] beats, int[] index, int start, BeatGridOptions options)
    {
        int seedEnd = start + options.MinSteadyBeats - 1;
        if (seedEnd >= beats.Length) return null;

        var members = Enumerable.Range(start, options.MinSteadyBeats).ToList();
        var line = LineFit.Of(members, beats, index);
        if (line.MaxResidual > options.MaxResidualSeconds) return null;

        int last = seedEnd, misses = 0;
        for (int next = seedEnd + 1; next < beats.Length; next++)
        {
            if (Math.Abs(beats[next] - line.At(index[next])) <= options.MaxResidualSeconds)
            {
                members.Add(next);
                line = LineFit.Of(members, beats, index);
                last = next;
                misses = 0;
            }
            else if (++misses > options.MaxOutliersInRow)
            {
                break;
            }
        }
        return new Run(start, last, members, line);
    }

    /// <summary>Joins consecutive runs when one line fits both within tolerance.</summary>
    private static List<Run> JoinRuns(List<Run> runs, double[] beats, int[] index, BeatGridOptions options)
    {
        var joined = new List<Run>();
        foreach (var run in runs)
        {
            if (joined.Count > 0)
            {
                var previous = joined[^1];
                var members = previous.Members.Concat(run.Members).ToList();
                var line = LineFit.Of(members, beats, index);
                if (line.MaxResidual <= options.MaxResidualSeconds)
                {
                    joined[^1] = new Run(previous.First, run.Last, members, line);
                    continue;
                }
            }
            joined.Add(run);
        }
        return joined;
    }

    // ---- Tempo octave correction -----------------------------------------------------------

    /// <summary>
    /// Finds the song's main beat period (the period covering the most time) and fixes runs
    /// detected at double or half of it. Returns corrected beat times, or null if nothing changed.
    /// </summary>
    private static double[]? CorrectTempoOctaves(double[] beats, Fitted fit, double[] downbeats)
    {
        if (fit.Runs.Count == 0) return null;
        double main = fit.Runs
            .GroupBy(r => Math.Round(Math.Log2(r.Line.Slope) * 12))      // cluster by semitone of tempo
            .MaxBy(g => g.Sum(r => beats[r.Last] - beats[r.First]))!
            .Average(r => r.Line.Slope);

        bool changed = false;
        var result = beats.ToList();
        var mainRuns = fit.Runs.Where(r => Near(r.Line.Slope / main, 1)).ToList();

        // Work from the last run backwards so earlier array positions stay valid.
        foreach (var run in fit.Runs.OrderByDescending(r => r.First))
        {
            double ratio = main / run.Line.Slope;
            if (Near(ratio, 2))
            {
                int keep = ChooseParity(run, beats, fit.Index, mainRuns, downbeats, main);
                for (int i = run.Last; i >= run.First; i--)
                    if (((fit.Index[i] - fit.Index[run.First]) & 1) != keep)
                        result.RemoveAt(i);
                changed = true;
            }
            else if (Near(ratio, 0.5))
            {
                for (int i = run.Last - 1; i >= run.First; i--)
                    result.Insert(i + 1, 0.5 * (beats[i] + beats[i + 1]));
                changed = true;
            }
        }
        return changed ? result.ToArray() : null;
    }

    /// <summary>
    /// For a run at double tempo, which half of its beats are the real beats: the half that
    /// continues the nearest main-tempo run's grid, or failing that the half nearer the downbeats.
    /// </summary>
    private static int ChooseParity(Run run, double[] beats, int[] index, List<Run> mainRuns, double[] downbeats, double mainPeriod)
    {
        var neighbour = mainRuns.MinBy(r => Math.Min(Math.Abs(r.First - run.Last), Math.Abs(r.Last - run.First)));
        var scores = new double[2];
        for (int i = run.First; i <= run.Last; i++)
        {
            int parity = (index[i] - index[run.First]) & 1;
            if (neighbour is not null)
            {
                // Distance to the neighbour's grid extended into this run, in beats.
                double phase = (beats[i] - neighbour.Line.Intercept) / neighbour.Line.Slope;
                double offGrid = Math.Abs(phase - Math.Round(phase));
                scores[parity] += 2 * (0.5 - offGrid);
            }
            if (downbeats.Any(d => Math.Abs(d - beats[i]) < 0.125 * mainPeriod))
                scores[parity] += 1;
        }
        return scores[0] >= scores[1] ? 0 : 1;
    }

    private static bool Near(double ratio, double target) => Math.Abs(ratio / target - 1) < 0.04;

    // ---- Bridging ---------------------------------------------------------------------------

    /// <summary>
    /// For each pair of steady runs A and C with something between them, checks whether C lies on
    /// A's line (same tempo, whole-beat phase). If so, the detected beats between them are removed,
    /// so the refit grows one run across the stretch. Returns corrected beats, or null if unchanged.
    /// </summary>
    private static double[]? BridgeSections(double[] beats, Fitted fit, BeatGridOptions options)
    {
        var remove = new HashSet<int>();
        for (int a = 0; a < fit.Runs.Count; a++)
        {
            for (int c = a + 1; c < fit.Runs.Count; c++)
            {
                var runA = fit.Runs[a];
                var runC = fit.Runs[c];
                if (!Near(runC.Line.Slope / runA.Line.Slope, 1)) continue;
                if (!SharesLine(runA, runC, beats, fit.Index, options)) continue;

                for (int i = runA.Last + 1; i < runC.First; i++)
                    remove.Add(i);
                a = c - 1;     // continue from C
                break;
            }
        }
        if (remove.Count == 0) return null;
        return beats.Where((_, i) => !remove.Contains(i)).ToArray();
    }

    /// <summary>
    /// True when one least-squares line fits the members of both runs, numbering C's beats by
    /// whole periods from A's line (the detector's own numbering may be off after an off-beat stretch).
    /// </summary>
    private static bool SharesLine(Run runA, Run runC, double[] beats, int[] index, BeatGridOptions options)
    {
        var points = runA.Members.Select(i => ((double)index[i], beats[i])).ToList();
        foreach (int i in runC.Members)
            points.Add((Math.Round((beats[i] - runA.Line.Intercept) / runA.Line.Slope), beats[i]));

        double mx = points.Average(p => p.Item1), my = points.Average(p => p.Item2);
        double sxx = points.Sum(p => (p.Item1 - mx) * (p.Item1 - mx));
        double slope = points.Sum(p => (p.Item1 - mx) * (p.Item2 - my)) / sxx;
        double intercept = my - slope * mx;

        // Allow a few stray members (as a run itself does); the bulk must sit within tolerance.
        var residuals = points.Select(p => Math.Abs(p.Item2 - (intercept + slope * p.Item1))).Order().ToArray();
        return residuals[(int)(0.95 * (residuals.Length - 1))] <= options.MaxResidualSeconds;
    }

    // ---- Grid assembly ---------------------------------------------------------------------

    /// <summary>One time per beat number: fitted inside runs, detected elsewhere, interpolated across gaps.</summary>
    private static List<double> GridTimes(double[] beats, Fitted fit)
    {
        var index = fit.Index;
        var times = new double?[index[^1] + 1];
        for (int i = 0; i < beats.Length; i++)
            times[index[i]] = beats[i];
        foreach (var run in fit.Runs)
            for (int k = index[run.First]; k <= index[run.Last]; k++)
                times[k] = run.Line.At(k);

        for (int k = 0; k < times.Length; k++)
        {
            if (times[k] is not null) continue;
            int prev = k - 1, next = k + 1;
            while (times[next] is null) next++;
            times[k] = times[prev] + (times[next] - times[prev]) * (k - prev) / (next - prev);
        }
        return times.Select(t => t!.Value).ToList();
    }

    /// <summary>Steady segments from the runs, and free segments for the beats between them.</summary>
    private static List<TempoSegment> DescribeSegments(Fitted fit, List<double> times)
    {
        var segments = new List<TempoSegment>();
        int nextFree = 0;
        foreach (var run in fit.Runs)
        {
            int first = fit.Index[run.First], last = fit.Index[run.Last];
            if (first > nextFree)
                segments.Add(FreeSegment(nextFree, first - 1, times));
            segments.Add(new TempoSegment(first, last, run.Line.Slope, Steady: true, run.Line.MaxResidual * 1000));
            nextFree = last + 1;
        }
        if (nextFree < times.Count)
            segments.Add(FreeSegment(nextFree, times.Count - 1, times));
        return segments;
    }

    private static TempoSegment FreeSegment(int first, int last, List<double> times)
    {
        int to = Math.Min(times.Count - 1, Math.Max(last, first + 1));
        int from = Math.Min(first, to - 1);
        return new TempoSegment(first, last, (times[to] - times[from]) / (to - from), Steady: false, 0);
    }

    /// <summary>
    /// Picks the meter (3 or 4 beats per bar) and the beat number of a bar line that agree with the
    /// most detected downbeats, net of grid bar lines with no downbeat near them.
    /// </summary>
    private static (int BeatsPerBar, int Phase) ChooseMeter(List<double> grid, double[] downbeats)
    {
        var isDownbeat = new bool[grid.Count];
        for (int k = 0; k < grid.Count; k++)
        {
            double period = k + 1 < grid.Count ? grid[k + 1] - grid[k] : grid[k] - grid[k - 1];
            isDownbeat[k] = downbeats.Any(d => Math.Abs(d - grid[k]) < 0.25 * period);
        }

        (int Meter, int Phase, int Score) best = (4, 0, int.MinValue);
        foreach (int meter in new[] { 4, 3 })            // 4/4 first, so it wins ties
            for (int phase = 0; phase < meter; phase++)
            {
                int score = 0;
                for (int k = phase; k < grid.Count; k += meter)
                    score += isDownbeat[k] ? 1 : -1;
                if (score > best.Score)
                    best = (meter, phase, score);
            }
        return (best.Meter, best.Phase);
    }

    /// <summary>
    /// Renumbers so beat 0 is a bar line at or before 0 s, and extends the grid to the end of the
    /// song, continuing at the tempo of the first and last beats.
    /// </summary>
    private static BeatGrid Extend(List<double> gridTimes, List<TempoSegment> segments, int beatsPerBar, int phase, double durationSeconds)
    {
        var times = new List<double>(gridTimes);
        int shift = 0;
        double firstPeriod = times[1] - times[0];
        while (times[0] > 0 || (phase + shift) % beatsPerBar != 0)
        {
            times.Insert(0, times[0] - firstPeriod);
            shift++;
        }
        double lastPeriod = times[^1] - times[^2];
        while (times[^1] < durationSeconds)
            times.Add(times[^1] + lastPeriod);

        var shifted = segments.Select(s => s with { FirstBeat = s.FirstBeat + shift, LastBeat = s.LastBeat + shift }).ToList();
        return new BeatGrid(times, beatsPerBar, shifted, durationSeconds);
    }

    private static BeatGrid Fallback(double durationSeconds)
    {
        // No usable beats (e.g. no pulse at all): a nominal 120 BPM grid, marked as not steady.
        const double period = 0.5;
        var times = Enumerable.Range(0, (int)Math.Ceiling(durationSeconds / period) + 2).Select(i => i * period).ToList();
        return new BeatGrid(times, 4, [new TempoSegment(0, times.Count - 1, period, Steady: false, 0)], durationSeconds);
    }

    private static double[] Intervals(double[] beats) => beats.Zip(beats.Skip(1), (a, b) => b - a).ToArray();

    private static double Median(double[] values)
    {
        if (values.Length == 0) return 0;
        var sorted = values.Order().ToArray();
        int mid = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[mid] : 0.5 * (sorted[mid - 1] + sorted[mid]);
    }

    /// <summary>Least-squares line time = Intercept + Slope * beatNumber, with its worst residual.</summary>
    private readonly record struct LineFit(double Intercept, double Slope, double MaxResidual)
    {
        public double At(double beatNumber) => Intercept + Slope * beatNumber;

        public static LineFit Of(IReadOnlyList<int> members, double[] beats, int[] index)
        {
            double mx = 0, my = 0;
            foreach (int i in members) { mx += index[i]; my += beats[i]; }
            mx /= members.Count;
            my /= members.Count;
            double sxx = 0, sxy = 0;
            foreach (int i in members)
            {
                sxx += (index[i] - mx) * (index[i] - mx);
                sxy += (index[i] - mx) * (beats[i] - my);
            }
            double slope = sxy / sxx, intercept = my - slope * mx;
            double max = 0;
            foreach (int i in members)
                max = Math.Max(max, Math.Abs(beats[i] - (intercept + slope * index[i])));
            return new LineFit(intercept, slope, max);
        }
    }
}
