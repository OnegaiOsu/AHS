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

    public sealed record LiftRequest(string Path);

    public static void MapTiming(this RouteGroupBuilder api)
    {
        api.MapGet("/timing", (AppState s) => s.Session is not { } p ? Results.NotFound() : Results.Json(View(p, p.Timing), Json));

        // Scores for a timing that is being edited, without saving it.
        api.MapPost("/timing/score", (AppState s, TimingMap timing) =>
            s.Session is not { } p ? Results.NotFound() : Guard(() => Scores(p, timing)));

        api.MapPut("/timing", (AppState s, TimingMap timing) =>
            s.Session is not { } p ? Results.NotFound() : Guard(() => { p.SetTiming(timing); return View(p, p.Timing); }));

        api.MapPost("/timing/lift", (AppState s, LiftRequest request) =>
        {
            if (s.Session is not { } p) return Results.NotFound();
            if (!p.OsuTimingCandidates().Any(c => string.Equals(c.Path, request.Path, StringComparison.OrdinalIgnoreCase)))
                return Results.BadRequest(new { error = "That difficulty is not one of the song's own mapset." });
            return Guard(() => { Lift(p, request.Path); return View(p, p.Timing); });
        });

        api.MapPost("/timing/detected", (AppState s) =>
            s.Session is not { } p ? Results.NotFound() : Guard(() => { p.SetTiming(null); return View(p, p.Timing); }));
    }

    private static IResult Guard(Func<object> action)
    {
        try { return Results.Json(action(), Json); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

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
