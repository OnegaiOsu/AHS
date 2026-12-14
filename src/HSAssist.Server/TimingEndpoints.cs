using System.Text.Json;
using HSAssist.Core.Beats;
using HSAssist.Osu;

namespace HSAssist.Server;

/// <summary>
/// The timing editor's API. The project's timing is either lifted from a difficulty of the song's
/// osu! mapset, follows the detected beats, or is edited by hand; every change snaps the hits again.
/// </summary>
public static class TimingEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);


    private static object View(ProjectSession p, TimingMap? timing)
    {
        var shown = timing ?? TimingMap.FromBeatGrid(p.DetectedGrid);
        return new
        {
            timing = shown,
            following = timing is null ? "detected" : timing.Source,
            candidates = p.OsuTimingCandidates(),
            scores = Scores(p, shown),
            hits = p.Hits.Count(h => !h.Silent),
            offGrid = p.Hits.Count(h => !h.Silent && h.Flag == "off-grid"),
            duration = p.Mix.DurationSeconds,
        };
    }

    /// <summary>Takes a difficulty's red lines, with the audio offset estimated from the detected beats (0 when unclear).</summary>
    public static void Lift(ProjectSession p, string path)
    {
        var lifted = OsuTimingSource.Lift(path);
        var fit = TimingScores.Fit(lifted, p.DetectedGrid, p.Mix.DurationSeconds);
        p.SetTiming(fit.SuggestedOffsetMs is { } offset && Math.Abs(offset) <= 60 ? lifted with { AudioOffsetMs = offset } : lifted);
    }

    /// <summary>How well a timing fits the detected beats, and how many of the project's hits land on the mapset's objects.</summary>
    public static TimingScoreView ScoresOf(ProjectSession p, TimingMap timing) => (TimingScoreView)Scores(p, timing);

    private static object Scores(ProjectSession p, TimingMap timing)
    {
        var fit = TimingScores.Fit(timing, p.DetectedGrid, p.Mix.DurationSeconds);
        string? osuFile = timing.OsuFile ?? p.OsuTimingCandidates().FirstOrDefault()?.Path;
        double? onObjects = null;
        if (osuFile is not null && File.Exists(osuFile))
        {
            // Snapped as they would be with this timing, then moved onto the beatmap clock.
            var grid = timing.ToBeatGrid(p.Mix.DurationSeconds);
            var snapped = HSAssist.Core.Drums.GridQuantizer.Snap(p.Hits.Where(h => !h.Silent).Select(h => h with { SnappedTime = null }).ToList(), grid);
            onObjects = TimingScores.OnObjects(snapped.Select(h => timing.ToOsuMs(h.OutputTime)).ToList(), OsuTimingSource.ObjectTimes(osuFile));
        }
        return new TimingScoreView(fit.Beats, fit.MedianErrorMs, fit.Within10Ms, fit.SuggestedOffsetMs, onObjects, osuFile is null ? null : Path.GetFileName(osuFile));
    }
}

/// <summary>A timing's scores: detected beats compared, their median error, the share within 10 ms, a suggested offset, hits on the beatmap's objects.</summary>
public sealed record TimingScoreView(int Beats, double MedianErrorMs, double Within10Ms, double? SuggestedOffsetMs, double? OnObjects, string? ObjectsFile);
