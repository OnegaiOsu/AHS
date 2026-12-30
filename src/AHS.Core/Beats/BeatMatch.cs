namespace HSAssist.Core.Beats;

/// <summary>
/// Moves times from one beat grid to another of the same song: every old beat goes to the closest new one and what lies
/// inside a beat keeps its place there. Beats are matched by where they are in the song, never by counting them, so a
/// doubled tempo or a first beat that moved leaves the music where it is. Where the beat length changed a lot (half or
/// one and a half as fast) the old beats may also go to a half, third or quarter of a new one.
/// An old beat with nothing close (more than a quarter of a beat away) stays where it is in the song, and is not clear.
/// </summary>
public sealed class BeatMatch
{
    private readonly BeatGrid _old, _next;
    private readonly bool[] _clear;
    private readonly List<Knot> _knots = [];

    /// <param name="Time">An old beat.</param>
    /// <param name="Shift">How far it moves.</param>
    /// <param name="Until">Where the beat before it ends on the old grid: there, or a little earlier when a red line cut that beat off.</param>
    /// <param name="UntilShift">How far that end moves.</param>
    private readonly record struct Knot(double Time, double Shift, double Until, double UntilShift);

    /// <summary>A beat cut short by the next red line: below this share of its length it is no beat of its own.</summary>
    private const double Sliver = 0.25;
    /// <summary>The furthest an old beat goes, as a share of the shorter beat.</summary>
    private const double Reach = 0.25;

    public BeatMatch(BeatGrid old, BeatGrid next)
    {
        (_old, _next) = (old, next);
        var beats = old.BeatTimes;
        _clear = new bool[beats.Count];
        Array.Fill(_clear, true);
        Same = old.BeatsPerBar == next.BeatsPerBar && beats.SequenceEqual(next.BeatTimes);
        if (Same) return;
        for (int i = 0; i < beats.Count; i++)
        {
            double length = Length(old, i);
            if (IsSliver(old, i)) continue;
            var (to, beat, whole) = Closest(beats[i], length);
            double shift = Tidy(to - beats[i]);
            _clear[i] = Math.Abs(shift) <= Reach * Math.Min(length, beat) + 1e-9;
            if (!_clear[i]) { Add(new(beats[i], 0, beats[i], 0)); continue; }
            // What is left of a beat before a red line belongs to neither side: the beat before it ends where that begins.
            double until = i > 0 && IsSliver(old, i - 1) ? beats[i - 1] : beats[i];
            double lands = whole > 0 && IsSliver(next, whole - 1) ? next.BeatTimes[whole - 1] : to;
            if (Math.Abs(lands - until) > Reach * Math.Min(length, beat)) (until, lands) = (beats[i], to);
            Add(new(beats[i], shift, until, Tidy(lands - until)));
        }
    }

    private static double Tidy(double shift) => Math.Abs(shift) < 1e-7 ? 0 : shift;

    private static bool IsSliver(BeatGrid grid, int beat) =>
        beat >= 0 && beat + 1 < grid.BeatTimes.Count && grid.BeatTimes[beat + 1] - grid.BeatTimes[beat] < Sliver * Length(grid, beat);

    /// <summary>The two grids are the same: nothing moves.</summary>
    public bool Same { get; }

    /// <summary>Two beats may not land on one place or change order: of two that would, the one that moves less stays.</summary>
    private void Add(Knot knot)
    {
        var (time, shift) = (knot.Time, knot.Shift);
        while (_knots.Count > 0)
        {
            var last = _knots[^1];
            if (time + shift - (last.Time + last.Shift) >= 0.1 * (time - last.Time)) break;
            if (Math.Abs(shift) >= Math.Abs(last.Shift)) return;
            _knots.RemoveAt(_knots.Count - 1);
        }
        if (_knots.Count > 0 && _knots[^1] is var before && knot.Until + knot.UntilShift - (before.Time + before.Shift) < 0.1 * (knot.Until - before.Time))
            knot = knot with { Until = time, UntilShift = shift };
        _knots.Add(knot);
    }

    /// <summary>How long a beat is by its tempo (the last one before a red line may be cut short).</summary>
    private static double Length(BeatGrid grid, int beat)
    {
        var beats = grid.BeatTimes;
        int i = Math.Clamp(beat, 0, beats.Count - 1);
        if (grid.SegmentOf(i) is { Steady: true } steady) return steady.SecondsPerBeat;
        return i + 1 < beats.Count ? beats[i + 1] - beats[i] : beats[i] - beats[i - 1];
    }

    /// <summary>The place on the new grid closest to an old beat, how long the new beat there is, and which it is (-1: a part of one).</summary>
    private (double Time, double Beat, int Whole) Closest(double time, double length)
    {
        var beats = _next.BeatTimes;
        int at = (int)Math.Floor(_next.BeatPosition(time));
        double best = double.NaN, beat = length;
        int whole = -1;
        for (int k = at - 1; k <= at + 2; k++)
        {
            double own = Length(_next, k), start = _next.TimeAt(k);
            double end = k >= 0 && k + 1 < beats.Count ? beats[k + 1] : start + own;
            if (IsSliver(_next, k)) continue;
            int parts = Parts(length / own);
            for (int part = 0; part < parts; part++)
            {
                double place = start + part * own / parts;
                if (part > 0 && place > end - Sliver * own / parts) break;
                if (!double.IsNaN(best) && Math.Abs(place - time) >= Math.Abs(best - time)) continue;
                (best, beat, whole) = (place, own, part == 0 && k >= 0 && k < beats.Count ? k : -1);
            }
        }
        return double.IsNaN(best) ? (time, length, -1) : (best, beat, whole);
    }

    /// <summary>Into how many parts a new beat is cut so that an old one is a whole number of them (1: beats to beats).</summary>
    private static int Parts(double ratio)
    {
        if (ratio is >= 0.9 and <= 1.1) return 1;
        for (int parts = 1; parts <= 4; parts++)
            if (Math.Round(ratio * parts) >= 1 && Math.Abs(ratio * parts - Math.Round(ratio * parts)) <= 0.02) return parts;
        return ratio < 0.75 ? 2 : 1;
    }

    /// <summary>Where a time of the old grid belongs on the new one.</summary>
    public double Move(double time)
    {
        if (Same || _knots.Count == 0) return time;
        double moved = time + ShiftAt(time);
        // On a grid line exactly, not a rounding beside it: a step of a curve and the hit on it stay together.
        double line = _next.TimeAt(Math.Round(_next.BeatPosition(moved) * 48) / 48);
        return Math.Abs(line - moved) < 1e-6 ? line : moved;
    }

    private double ShiftAt(double time)
    {
        if (time <= _knots[0].Time) return _knots[0].Shift;
        if (time >= _knots[^1].Time) return _knots[^1].Shift;
        int lo = 0, hi = _knots.Count - 1;
        while (hi - lo > 1)
        {
            int mid = (lo + hi) / 2;
            if (_knots[mid].Time <= time) lo = mid; else hi = mid;
        }
        var (a, b) = (_knots[lo], _knots[hi]);
        return time < b.Until
            ? a.Shift + (b.UntilShift - a.Shift) * (time - a.Time) / (b.Until - a.Time)
            : b.UntilShift + (b.Shift - b.UntilShift) * (time - b.Until) / (b.Time - b.Until);
    }

    /// <summary>Whether the beats around a time had a clear match.</summary>
    public bool IsClear(double time)
    {
        double position = _old.BeatPosition(time), near = Math.Round(position);
        if (Math.Abs(position - near) * Length(_old, (int)near) < 0.001) return Clear((int)near);
        return Clear((int)Math.Floor(position)) && Clear((int)Math.Floor(position) + 1);
    }

    private bool Clear(int beat) => _clear[Math.Clamp(beat, 0, _clear.Length - 1)];
}
