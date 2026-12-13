using System.Text.Json;
using HSAssist.Core.Audio;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Midi;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Refinement;
using HSAssist.Core.Separation;
using HSAssist.Osu;

namespace HSAssist.Server;

/// <summary>The project's timing (osu! red lines, or the detected beats).</summary>
public sealed partial class ProjectSession
{
    // ---- Timing ---------------------------------------------------------------------------

    private static readonly JsonSerializerOptions TimingJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>
    /// Sets the project's timing (null: back to the detected beats) and snaps every hit again to the
    /// new grid. Not part of the undo history.
    /// </summary>
    public void SetTiming(TimingMap? timing)
    {
        lock (_gate)
        {
            if (timing is not null) timing.ToBeatGrid(Mix.DurationSeconds);   // throws on a timing without a usable red line
            Timing = timing;
            Grid = timing?.ToBeatGrid(Mix.DurationSeconds) ?? DetectedGrid;
            Recompute();
            if (timing is null) File.Delete(TimingPath);
            else SaveTiming();
            SaveFiles();
        }
    }

    /// <summary>osu! difficulties of the song's own mapset (matched by AudioFilename), most objects first.</summary>
    public IReadOnlyList<OsuTimingCandidate> OsuTimingCandidates() =>
        Refine.SourcePath is { } source && File.Exists(source) ? OsuTimingSource.Find(source) : [];

    private TimingMap? LoadTiming()
    {
        if (!File.Exists(TimingPath)) return null;
        try { return JsonSerializer.Deserialize<TimingMap>(File.ReadAllText(TimingPath), TimingJson); }
        catch (JsonException) { return null; }
    }

    private void SaveTiming() => File.WriteAllText(TimingPath, JsonSerializer.Serialize(Timing, TimingJson));

    /// <summary>
    /// A song imported from an osu! mapset takes the timing of its difficulty with the most objects,
    /// with the audio offset estimated from the detected beats (0 when the estimate is unclear).
    /// </summary>
    private TimingMap? LiftOsuTiming()
    {
        var best = OsuTimingCandidates().FirstOrDefault();
        if (best is null) return null;
        var lifted = OsuTimingSource.Lift(best.Path);
        var fit = TimingScores.Fit(lifted, DetectedGrid, Mix.DurationSeconds);
        return fit.SuggestedOffsetMs is { } offset && Math.Abs(offset) <= 60 ? lifted with { AudioOffsetMs = offset } : lifted;
    }
}
