namespace AHS.Core.Beats;

/// <summary>An osu! red line: from <paramref name="OffsetMs"/> on, one beat lasts <paramref name="MsPerBeat"/>.</summary>
/// <param name="OffsetMs">Where the red line sits, in osu! time (milliseconds of the beatmap).</param>
/// <param name="MsPerBeat">Beat length in milliseconds (60000 / BPM).</param>
/// <param name="Meter">Beats per bar.</param>
public sealed record RedLine(double OffsetMs, double MsPerBeat, int Meter = 4)
{
    public double Bpm => 60000.0 / MsPerBeat;
}

/// <summary>Where a project's timing came from.</summary>
public static class TimingSources
{
    /// <summary>The beat grid AHS detected in the song.</summary>
    public const string Detected = "detected";
    /// <summary>Lifted from a difficulty of the song's osu! mapset.</summary>
    public const string Osu = "osu";
    /// <summary>Changed by hand in the timing editor.</summary>
    public const string Edited = "edited";
}

/// <summary>
/// A project's timing in osu!'s terms: red lines in beatmap milliseconds, plus the offset between
/// the song as AHS decodes it and the beatmap clock (osu! time = audio time + AudioOffsetMs).
/// The editor's grid, hit snapping and the osu! export all come from this one map, so hits snapped
/// here land on the beatmap's own snap positions.
/// </summary>
public sealed record TimingMap(IReadOnlyList<RedLine> RedLines, double AudioOffsetMs, string Source, string? OsuFile = null)
{
    /// <summary>Beatmap time in milliseconds of a time in the decoded audio.</summary>
    public double ToOsuMs(double audioSeconds) => audioSeconds * 1000 + AudioOffsetMs;

    /// <summary>Time in the decoded audio of a beatmap time.</summary>
    public double ToAudioSeconds(double osuMs) => (osuMs - AudioOffsetMs) / 1000;

    /// <summary>
    /// The grid the editor and the snapping use: beats from every red line until the next, in audio
    /// time, extended back to before 0 s in whole bars of the first red line and on past the end.
    /// Every beat belongs to a steady segment, so snapping applies everywhere.
    /// A timing no song has (a red line years away, a bar of millions of beats) gets beats over the song only.
    /// </summary>
    public BeatGrid ToBeatGrid(double durationSeconds)
    {
        var lines = RedLines.Where(l => l.MsPerBeat > 0 && double.IsFinite(l.MsPerBeat) && double.IsFinite(l.OffsetMs))
            .OrderBy(l => l.OffsetMs).ToList();
        if (lines.Count == 0)
            throw new InvalidOperationException("The timing has no red line.");

        var times = new List<double>();
        var segments = new List<TempoSegment>();
        var first = lines[0];
        int meter = Math.Max(1, first.Meter);
        double firstStart = ToAudioSeconds(first.OffsetMs);
        double beat = first.MsPerBeat / 1000;
        int barsBefore = Math.Max(0, (int)Math.Ceiling(firstStart / (beat * meter) + 1e-9));
        double origin = firstStart - barsBefore * meter * beat;
        // Written so that a count that is no number is too many as well.
        if (!(BeatsOf(lines, durationSeconds) <= MostBeats))
        {
            (lines, meter, origin) = OverTheSong(lines, durationSeconds);
            first = lines[0];
        }

        for (int i = 0; i < lines.Count; i++)
        {
            double start = i == 0 ? origin : ToAudioSeconds(lines[i].OffsetMs);
            double length = lines[i].MsPerBeat / 1000;
            double end = i + 1 < lines.Count ? ToAudioSeconds(lines[i + 1].OffsetMs) - 1e-6 : durationSeconds + 4 * length * meter;
            int firstBeat = times.Count;
            for (int n = 0; ; n++)
            {
                double t = start + n * length;
                if (n > 0 && t > end) break;
                if (times.Count > 0 && t <= times[^1] + 1e-9) continue;
                times.Add(t);
            }
            if (times.Count > firstBeat)
                segments.Add(new TempoSegment(firstBeat, times.Count - 1, length, Steady: true, MaxResidualMs: 0));
        }
        if (times.Count < 2)
            times.Add(times[0] + first.MsPerBeat / 1000);
        return new BeatGrid(times, meter, segments, durationSeconds);
    }

    /// <summary>More beats than any song has: ten hours at 300 BPM are 180,000.</summary>
    private const double MostBeats = 250_000;
    /// <summary>osu!'s own limits for a beat, and more beats than a bar has; only for a timing with too many beats.</summary>
    private const double ShortestBeatMs = 6, LongestBeatMs = 60000, LongestBar = 1000;

    /// <summary>About how many beats the grid of these lines would have (it can be more than fit in a number).</summary>
    private double BeatsOf(List<RedLine> lines, double durationSeconds)
    {
        double meter = Math.Max(1, lines[0].Meter), firstStart = ToAudioSeconds(lines[0].OffsetMs);
        double beats = firstStart > 0 ? firstStart / (lines[0].MsPerBeat / 1000) + meter : 0;
        for (int i = 0; i < lines.Count; i++)
        {
            double length = lines[i].MsPerBeat / 1000;
            double end = i + 1 < lines.Count ? ToAudioSeconds(lines[i + 1].OffsetMs) : durationSeconds + 4 * length * meter;
            beats += Math.Max(0, (end - ToAudioSeconds(lines[i].OffsetMs)) / length);
        }
        return beats;
    }

    /// <summary>
    /// The lines that matter for the song, and the bar line at or before its start. The bars go on counting from the first red
    /// line: only the remainders are worked out, never the beats before the song.
    /// </summary>
    private (List<RedLine> Lines, int Meter, double Origin) OverTheSong(List<RedLine> all, double durationSeconds)
    {
        int meter = all[0].Meter is > 0 and <= (int)LongestBar ? all[0].Meter : 4;
        var lines = all.Select(l => l with { MsPerBeat = Math.Clamp(l.MsPerBeat, ShortestBeatMs, LongestBeatMs) }).ToList();
        int at = Math.Max(0, lines.FindLastIndex(l => ToAudioSeconds(l.OffsetMs) <= 0));      // the line the song starts in

        double inBar = 0;       // which beat of its bar the line begins with
        for (int i = 0; i < at; i++)
        {
            double gap = ToAudioSeconds(lines[i + 1].OffsetMs) - 1e-6 - ToAudioSeconds(lines[i].OffsetMs);
            if (gap > -1e-6) inBar = (inBar + Math.Floor(gap / (lines[i].MsPerBeat / 1000)) % meter + 1) % meter;
        }

        double start = ToAudioSeconds(lines[at].OffsetMs), beat = lines[at].MsPerBeat / 1000;
        double before = -start % beat;                                                      // from the last beat at or before 0 to 0
        if (before < 0) before += beat;
        double number = (Math.Round((-start - before) / beat) + inBar) % meter;
        if (number < 0) number += meter;
        double origin = -before - number * beat;
        return ([.. lines.Skip(at).Where((l, i) => i == 0 || ToAudioSeconds(l.OffsetMs) <= durationSeconds)], meter, origin);
    }

    /// <summary>
    /// Red lines that reproduce a detected grid: one per steady segment (its fitted tempo), and one
    /// per beat where the tempo drifts, so every detected beat stays a grid beat.
    /// </summary>
    public static TimingMap FromBeatGrid(BeatGrid grid)
    {
        var lines = new List<RedLine>();
        var beats = grid.BeatTimes;
        int beat = 0;
        foreach (var segment in grid.Segments.OrderBy(s => s.FirstBeat))
        {
            for (; beat < segment.FirstBeat && beat + 1 < beats.Count; beat++)
                lines.Add(new RedLine(beats[beat] * 1000, (beats[beat + 1] - beats[beat]) * 1000, grid.BeatsPerBar));
            if (segment.Steady)
            {
                lines.Add(new RedLine(beats[segment.FirstBeat] * 1000, segment.SecondsPerBeat * 1000, grid.BeatsPerBar));
                beat = segment.LastBeat + 1;
            }
        }
        for (; beat + 1 < beats.Count; beat++)
            lines.Add(new RedLine(beats[beat] * 1000, (beats[beat + 1] - beats[beat]) * 1000, grid.BeatsPerBar));
        if (lines.Count == 0)
            lines.Add(new RedLine(beats[0] * 1000, (beats[1] - beats[0]) * 1000, grid.BeatsPerBar));

        // Merge neighbours that carry on the same tempo and phase (within 1 ms over the run).
        var merged = new List<RedLine> { lines[0] };
        foreach (var line in lines.Skip(1))
        {
            var last = merged[^1];
            double predicted = last.OffsetMs + Math.Round((line.OffsetMs - last.OffsetMs) / last.MsPerBeat) * last.MsPerBeat;
            if (Math.Abs(line.MsPerBeat - last.MsPerBeat) < 0.01 && Math.Abs(predicted - line.OffsetMs) < 1)
                continue;
            merged.Add(line);
        }
        return new TimingMap(merged, 0, TimingSources.Detected);
    }
}

/// <summary>How well a timing map fits the song.</summary>
/// <param name="Beats">Detected beats compared.</param>
/// <param name="MedianErrorMs">Median distance from a detected beat to the nearest beat of the timing.</param>
/// <param name="Within10Ms">Share of detected beats within 10 ms of a timing beat.</param>
/// <param name="SuggestedOffsetMs">The audio offset that would put the timing's beats on the detected ones (null when unclear).
/// A timing beat sits at audio time (osu! time - offset), so raising the offset moves the grid earlier.</param>
public sealed record TimingFit(int Beats, double MedianErrorMs, double Within10Ms, double? SuggestedOffsetMs);

public static class TimingScores
{
    /// <summary>
    /// Compares the timing's beats with the beats detected in the audio (which follow the drum
    /// attacks). The suggested offset is the median signed difference, and is only given when at
    /// least half the detected beats fall within a quarter beat of the timing.
    /// </summary>
    public static TimingFit Fit(TimingMap timing, BeatGrid detected, double durationSeconds)
    {
        var grid = timing.ToBeatGrid(durationSeconds);
        var errors = new List<double>();
        foreach (double t in detected.BeatTimes.Where(t => t >= 0 && t <= durationSeconds))
        {
            double position = grid.BeatPosition(t);
            double nearest = grid.TimeAt(Math.Round(position));
            double beatLength = grid.TimeAt(Math.Round(position) + 1) - nearest;
            double error = (nearest - t) * 1000;
            if (Math.Abs(error) <= 250 * beatLength) errors.Add(error);   // within a quarter beat
        }
        int total = detected.BeatTimes.Count(t => t >= 0 && t <= durationSeconds);
        if (errors.Count == 0) return new TimingFit(total, double.NaN, 0, null);

        var absolute = errors.Select(Math.Abs).Order().ToList();
        double median = absolute[absolute.Count / 2];
        double within = errors.Count(e => Math.Abs(e) <= 10) / (double)Math.Max(1, total);
        var signed = errors.Order().ToList();
        double? suggestion = errors.Count * 2 >= total
            ? Math.Round(timing.AudioOffsetMs + signed[signed.Count / 2], 1)
            : null;
        return new TimingFit(total, Math.Round(median, 1), Math.Round(within, 3), suggestion);
    }

    /// <summary>Share of <paramref name="hitTimesMs"/> (beatmap time) within <paramref name="toleranceMs"/> of an object time.</summary>
    public static double OnObjects(IReadOnlyList<double> hitTimesMs, IReadOnlyList<double> objectTimesMs, double toleranceMs = 5)
    {
        if (hitTimesMs.Count == 0 || objectTimesMs.Count == 0) return 0;
        var objects = objectTimesMs.Order().ToArray();
        int on = 0;
        foreach (double t in hitTimesMs)
        {
            int i = Array.BinarySearch(objects, t);
            if (i >= 0) { on++; continue; }
            i = ~i;
            double best = double.MaxValue;
            if (i < objects.Length) best = objects[i] - t;
            if (i > 0) best = Math.Min(best, t - objects[i - 1]);
            if (best <= toleranceMs + 0.5) on++;
        }
        return Math.Round(on / (double)hitTimesMs.Count, 3);
    }
}
