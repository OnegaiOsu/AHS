using HSAssist.Core.Drums;
using HSAssist.Core.Refinement;

namespace HSAssist.Server;

/// <summary>Project format migrations (see <see cref="ProjectFormat"/>).</summary>
public sealed partial class ProjectSession
{
    /// <summary>
    /// Files of features that were taken out. The pattern ghost hits (their dismissed bars and hits, ghosts.json) are
    /// gone with the feature, and so is the session's own undo list (history.json): the app's history covers every file and
    /// starts empty. A project that has the files loses them when it opens. Nothing else reads them.
    /// </summary>
    internal static readonly string[] RetiredFiles = ["ghosts.json", "history.json"];

    private void DropRetiredFiles()
    {
        foreach (string name in RetiredFiles)
        {
            try { File.Delete(Path.Combine(OutDir, name)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }      // a locked file stays: it is never read
        }
        // A save that was cut off by a crash: with a synth's samples in the settings hundreds of megabytes.
        try
        {
            foreach (var file in new DirectoryInfo(OutDir).EnumerateFiles("chains.json.*.tmp"))
                if (DateTime.UtcNow - file.LastWriteTimeUtc > TimeSpan.FromMinutes(10)) file.Delete();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* another time */ }
    }

    /// <summary>What is saved next can only be read from this version on: the project says so first.</summary>
    internal void NeedsFormat(int version)
    {
        lock (_gate)
        {
            if (Refine.FormatVersion >= version) return;
            Refine.FormatVersion = version;
            Refine.Save(RefinePath);
        }
    }

    /// <summary>Brings the project up to <see cref="ProjectFormat.Current"/>, one migration at a time (the project's files were backed up before this).</summary>
    private void Migrate()
    {
        if (Refine.FormatVersion >= ProjectFormat.Current) return;
        if (Refine.FormatVersion < 1) UpgradeToPlacedHits();     // migration 1
        if (Refine.FormatVersion < 2) CarryPlayedTimes();        // migration 2
        if (Refine.FormatVersion < 3) CarryPlayedVolumes();      // migration 3
        Refine.FormatVersion = ProjectFormat.Current;
        SaveFiles();
    }

    // ---- Migration 1: projects from before placed-only hits -----------------------------------------------

    /// <summary>
    /// Once per project: a project whose hits came partly from the transcription, autofill or
    /// confirmations gets every hit it showed as a placed hit (time and velocity), so it plays and
    /// exports as before.
    /// </summary>
    private void UpgradeToPlacedHits()
    {
        if (Refine.PlacedOnly) return;
        var shown = LegacyHits();
        var lanes = Lanes.ToList();
        var placed = new SongCorrections();
        foreach (var entry in lanes) placed[entry.Id] = new LaneCorrections();
        foreach (var hit in shown)
            if (placed.TryGetValue(hit.Instrument!, out var lane)) lane.Hits.Add(new PlacedHit(hit.Time, hit.Velocity));
        foreach (var lane in placed.Values) lane.Hits.Sort((a, b) => a.Time.CompareTo(b.Time));
        Refine.InstrumentLanes = lanes;
        Refine.Instruments = null;
        Refine.Corrections = placed;
        Refine.Detect.Clear();
        Refine.AutoDetect = null;
        Refine.Autofills.Clear();
        Refine.PlacedOnly = true;
        SaveFiles();
    }

    /// <summary>The hits the project showed under the old model (transcription, autofills, then the user's adds and removes).</summary>
    private List<DrumHit> LegacyHits()
    {
        var hits = new List<DrumHit>();
        foreach (var hit in V1Hits)
            if (LaneForDetected(hit.Lane) is { } id && LaneDetect(id) == true) hits.Add(hit with { Instrument = id });
        var kept = new List<(double Start, double End)>();
        foreach (var run in Refine.Autofills)
        {
            kept.Add((run.Start, run.End));
            bool Fillable(double t) => !kept.Any(w => t >= w.Start - 0.035 && t <= w.End + 0.035);
            var lanes = run.Lanes.ToHashSet(StringComparer.OrdinalIgnoreCase);
            hits = hits.Where(h => !(h.Instrument is { } id && lanes.Contains(id) && Fillable(h.Time)))
                .Concat(run.Hits.Where(h => Fillable(h.Time)).Select(h => new DrumHit(h.Lane, h.Time, h.Velocity, h.Confidence)
                    { Instrument = h.Instrument ?? LaneForDetected(h.Lane) }))
                .Where(h => h.Instrument is not null).ToList();
        }
        foreach (var (id, fixes) in Refine.Corrections)
        {
            var entry = Lanes.FirstOrDefault(l => l.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (entry is null) continue;
            foreach (double t in fixes.Reject ?? [])
                hits.RemoveAll(h => string.Equals(h.Instrument, entry.Id, StringComparison.OrdinalIgnoreCase) && Math.Abs(h.Time - t) <= 0.035);
            foreach (double t in fixes.Add ?? [])
                if (!hits.Any(h => string.Equals(h.Instrument, entry.Id, StringComparison.OrdinalIgnoreCase) && Math.Abs(h.Time - t) <= 0.035))
                    hits.Add(new DrumHit(DrumLaneOfType(entry.Type), t, 0.8, 1) { Instrument = entry.Id });
            foreach (var placed in fixes.Hits)
                hits.Add(new DrumHit(DrumLaneOfType(entry.Type), placed.Time, placed.Velocity, 1) { Instrument = entry.Id });
        }
        return hits;
    }

    // ---- Migration 2: projects whose hits were pulled onto the grid ----------------------------------------

    /// <summary>What opening an older project did to its hits; null when it was not needed.</summary>
    public PlayedTimes? Carried { get; private set; }

    /// <summary>
    /// Once per project: hits were kept where they were put but played (and exported) on the nearest sixteenth or triplet when
    /// that was within 35 ms. They are played where they are kept now, so each is kept where it played: nothing sounds different.
    /// </summary>
    private void CarryPlayedTimes()
    {
        Carried = PlayedTimes.Carry(Refine.Corrections, Lanes.Select(l => l.Id), Grid);
        Refine.FormatVersion = 2;
    }

    // ---- Migration 3: projects whose volume boxes were on another scale than osu!'s ---------------------------

    /// <summary>What opening an older project did to its volume boxes; null when it was not needed.</summary>
    public PlayedVolumes? CarriedVolumes { get; private set; }

    /// <summary>
    /// Once per project: a track turned down came out louder in osu! than the box said and playback had it. The boxes are set to what
    /// osu! played, so the map keeps its volumes and playback plays them too.
    /// </summary>
    private void CarryPlayedVolumes()
    {
        CarriedVolumes = PlayedVolumes.Carry(this);
        Refine.FormatVersion = 3;
    }

    public List<SectionPlan> Plan() => Refine.ToPlan(Grid, Mix.DurationSeconds);

    /// <summary>
    /// The sections as drawn, looped and zoomed to: exactly on their bar lines. <see cref="Plan"/>
    /// starts each 30 ms early so a hit detected just before a downbeat belongs to the new section;
    /// drawn that way, a section's edge was a second line beside the bar's.
    /// </summary>
    public List<SectionPlan> BarPlan()
    {
        var plan = Plan();
        if (Refine.Sections is not { Count: > 0 } sections || sections.Count != plan.Count) return plan;
        return plan.Select((s, i) => s with
        {
            Start = i == 0 ? s.Start : Grid.TimeAt((sections[i].FirstBar - 1) * Grid.BeatsPerBar),
            End = i == plan.Count - 1 ? s.End : Grid.TimeAt(sections[i].LastBar * Grid.BeatsPerBar),
        }).ToList();
    }
}
