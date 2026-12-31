using AHS.Core.Drums;
using AHS.Core.Refinement;

namespace AHS.Server;

/// <summary>Hit edits (each one an undo step) and the hits worked out from them.</summary>
public sealed partial class ProjectSession
{
    // ---- Edits (each one is an undo step) ----------------------------------------------------

    /// <summary>Applies one edit as an undo step: the history closes the step before it, the hits are worked out again and everything is saved.</summary>
    private void Edit(string label, Action change)
    {
        BeforeEdit?.Invoke();
        lock (_gate)
        {
            change();
            LastEdit = label;
            Recompute();
            SaveFiles();
        }
    }

    /// <summary>Sections only name parts of the song now (and mark them on the timeline).</summary>
    public void SetSections(IReadOnlyList<SectionEntry> sections) => Edit("Change sections", () =>
    {
        _ = new SongSections(sections.Select(s => new Section(s.FirstBar, s.LastBar, s.Name)));   // validates
        Refine.Sections = sections.Select(s => new SectionEntry { Name = s.Name, FirstBar = s.FirstBar, LastBar = s.LastBar }).ToList();
    });

    /// <summary>The samples a lane plays for the whole song, as copies in the project (none: back to the pick it had before, if any).</summary>
    public void SetLaneSamples(string lane, IReadOnlyList<string> files)
    {
        _ = Entry(lane);     // validates the lane
        List<string> own = [.. files.Select(f => KeptSamples.Picked(OutDir, f)).Distinct(StringComparer.OrdinalIgnoreCase)];
        Edit(files.Count == 0 ? $"Clear {lane} sample" : $"Pick {lane} sample", () =>
        {
            if (files.Count > 0) Refine.LaneSamples[lane] = own;
            else Refine.LaneSamples.Remove(lane);
        });
    }

    /// <summary>Adds a hit at <paramref name="time"/> on a sample lane (kick, snare, clap, hat, ...).</summary>
    public void AddHit(string lane, double time) => Edit($"Add {lane} hit", () => Correct(lane, time, add: true));

    /// <summary>Removes the hit nearest <paramref name="time"/> on a sample lane.</summary>
    public void RejectHit(string lane, double time) => Edit($"Remove {lane} hit", () => Correct(lane, time, add: false));

    /// <summary>Moves a hit: the old place is removed and the new one added, as one undo step.</summary>
    public void MoveHit(string lane, double from, double to) => Edit($"Move {lane} hit", () =>
    {
        double velocity = Remove(lane, from) ?? 0.8;
        Place(lane, to, velocity);
    });

    /// <summary>Adds several hits to a lane in one undo step (a drag in Draw mode).</summary>
    public void AddHits(string lane, IReadOnlyList<double> times)
    {
        if (times.Count == 0) return;
        Edit($"Draw {times.Count} {lane} hits", () => { foreach (double t in times) Correct(lane, t, add: true); });
    }

    /// <summary>
    /// Moves every hit of a lane in [start, end) onto the nearest slot of a grid with
    /// <paramref name="division"/> slots per beat (one undo step). Hits already on a slot stay.
    /// Returns how many moved.
    /// </summary>
    public int QuantiseHits(string lane, double start, double end, int division) => QuantiseHits([lane], start, end, division);

    /// <summary>A recorded take: the tapped hits of every armed lane added as one undo step. Returns how many.</summary>
    public int AddTake(IReadOnlyDictionary<string, List<double>> lanes, string? label = null)
    {
        int added = lanes.Sum(kv => kv.Value.Count);
        if (added == 0) return 0;
        foreach (string lane in lanes.Keys) _ = Entry(lane);     // validates
        Edit(label ?? $"Record {added} hit{(added == 1 ? "" : "s")}", () =>
        {
            foreach (var (lane, times) in lanes)
                foreach (double t in times.Distinct().Order())
                    if (double.IsFinite(t) && t >= 0) Place(lane, t, within: label is null ? TappedAgain : SamePlace);
        });
        return added;
    }

    /// <summary>Quantise (Ctrl+U): every hit of these lanes in [start, end) onto the grid, one undo step. Returns how many moved.</summary>
    public int QuantiseHits(IReadOnlyList<string> lanes, double start, double end, int division)
    {
        if (division < 1 || division > 32) throw new ArgumentException("The grid division must be 1 to 32 slots per beat.");
        int moved = 0;
        Edit(lanes.Count == 1 ? $"Quantise {lanes[0]}" : "Quantise", () =>
        {
            foreach (string lane in lanes)
            {
                var own = Hits.Where(h => string.Equals(h.Instrument, lane, StringComparison.OrdinalIgnoreCase) && !h.Silent
                                          && h.OutputTime >= start && h.OutputTime < end).ToList();
                foreach (var hit in own)
                {
                    double target = Grid.TimeAt(Math.Round(Grid.BeatPosition(hit.OutputTime) * division) / division);
                    double by = Math.Abs(target - hit.Time);
                    if (by < 1e-7) continue;
                    Place(lane, target, Remove(lane, hit.Time) ?? hit.Velocity);
                    if (by > 0.001) moved++;      // less than that is only made exact
                }
            }
        });
        return moved;
    }

    /// <summary>
    /// Pastes hits (Ctrl+V, Ctrl+D), one undo step: on each lane given, the hits now in
    /// [<paramref name="start"/>, <paramref name="end"/>) are removed and the given times added, as
    /// pasting over a time selection replaces what was there. Returns how many were added.
    /// </summary>
    /// <remarks>With a source range (a drag of the selection) that range is emptied first: a move.</remarks>
    public int PasteHits(IReadOnlyDictionary<string, List<double>> lanes, double start, double end, double? fromStart = null, double? fromEnd = null)
    {
        int added = 0;
        int count = lanes.Values.Sum(t => t.Count);
        Edit($"{(fromStart is null ? "Paste" : "Move")} {count} hit{(count == 1 ? "" : "s")}", () =>
        {
            if (fromStart is { } a && fromEnd is { } b)
                foreach (string lane in lanes.Keys) ClearRange(lane, a, b);
            foreach (var (lane, times) in lanes)
            {
                ClearRange(lane, start, end);
                foreach (double t in times.Where(t => t >= 0)) { Correct(lane, t, add: true); added++; }
            }
        });
        return added;
    }

    /// <summary>Removes every hit of the lanes in [start, end) (Delete, Ctrl+X), one undo step.</summary>
    public int DeleteHits(IReadOnlyList<string> lanes, double start, double end)
    {
        int removed = 0;
        Edit($"Delete hits in {lanes.Count} lane{(lanes.Count == 1 ? "" : "s")}", () => { foreach (string lane in lanes) removed += ClearRange(lane, start, end); });
        return removed;
    }

    /// <summary>Removes these hits (a lane and where each is heard), one undo step.</summary>
    public int DeleteHits(IReadOnlyList<(string Lane, double Time)> hits)
    {
        int removed = 0;
        Edit($"Delete {hits.Count} hit{(hits.Count == 1 ? "" : "s")}", () =>
        {
            foreach (var (lane, time) in hits)
                if (Hits.FirstOrDefault(h => string.Equals(h.Instrument, lane, StringComparison.OrdinalIgnoreCase) && Math.Abs(h.OutputTime - time) < 0.0005) is { } hit && Remove(lane, hit.Time) is not null) removed++;
        });
        return removed;
    }

    private int ClearRange(string lane, double start, double end)
    {
        var own = Hits.Where(h => string.Equals(h.Instrument ?? LaneTypes.SampleLaneOf(h.Lane), lane, StringComparison.OrdinalIgnoreCase)
                                  && !h.Silent && h.OutputTime >= start - 0.0005 && h.OutputTime < end - 0.0005).ToList();
        foreach (var hit in own) Correct(lane, hit.Time, add: false);
        return own.Count;
    }

    private void Correct(string lane, double time, bool add)
    {
        if (add) Place(lane, time);
        else Remove(lane, time);
    }

    /// <summary>Two hits of a lane closer than this (seconds) are one hit. A step of a 1/16 grid is 12 ms at 300 BPM.</summary>
    private const double SamePlace = 0.002;
    /// <summary>A tap this close to a hit is that hit played again (a loop recorded over); no two taps of one lane come this close.</summary>
    private const double TappedAgain = 0.035;

    /// <summary>Places a hit exactly at <paramref name="time"/>; one already there is replaced.</summary>
    private void Place(string lane, double time, double velocity = 0.8, double within = SamePlace)
    {
        var hits = Fixes(lane).Hits;
        hits.RemoveAll(h => Math.Abs(h.Time - time) <= within);
        hits.Add(new PlacedHit(time, Math.Clamp(velocity, 0.01, 1)));
    }

    /// <summary>Removes the hit nearest <paramref name="time"/> (within 35 ms); returns its velocity, or null when there was none.</summary>
    private double? Remove(string lane, double time)
    {
        var hits = Fixes(lane).Hits;
        int i = -1;
        for (int k = 0; k < hits.Count; k++)
            if (Math.Abs(hits[k].Time - time) <= 0.035 && (i < 0 || Math.Abs(hits[k].Time - time) < Math.Abs(hits[i].Time - time))) i = k;
        if (i < 0) return null;
        double velocity = hits[i].Velocity;
        hits.RemoveAt(i);
        return velocity;
    }

    private LaneCorrections Fixes(string lane)
    {
        _ = Entry(lane);
        if (!Refine.Corrections.TryGetValue(lane, out var fixes))
            Refine.Corrections[lane] = fixes = new LaneCorrections();
        return fixes;
    }

    // ---- Hits ----------------------------------------------------------------------------

    /// <summary>The hits: every lane's placed hits, exactly where they were put, each with its lane and its lane's note.</summary>
    private void Recompute()
    {
        var hits = new List<DrumHit>();
        foreach (var entry in Lanes)
            if (Refine.Corrections.TryGetValue(entry.Id, out var lane))
                foreach (var placed in lane.Hits)
                    hits.Add(new DrumHit(DrumLaneOfType(entry.Type), placed.Time, placed.Velocity, 1) { Instrument = entry.Id });
        var notes = Lanes.ToDictionary(l => l.Id, l => l.Note ?? (l.Type == Perc ? PercNote : (int?)null), StringComparer.OrdinalIgnoreCase);
        Hits = hits.Where(h => h.Instrument is { } id && notes.ContainsKey(id))
            .Select(h => h with { Note = notes[h.Instrument!] })
            .OrderBy(h => h.Time).ThenBy(h => h.Lane).ToList();
    }
}
