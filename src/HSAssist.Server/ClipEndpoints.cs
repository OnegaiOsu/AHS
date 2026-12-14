using System.Text.Json;
using HSAssist.Osu;

namespace HSAssist.Server;

/// <summary>
/// Each lane's sample box (start, end and gain of its sample), saved as clips.json in the
/// project. The export bakes it into the bounced sample; the player applies it live.
/// </summary>
public static class ClipEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static string PathOf(ProjectSession p) => Path.Combine(p.OutDir, "clips.json");

    public static Dictionary<string, SampleTrim> Load(ProjectSession p)
    {
        string path = PathOf(p);
        var saved = File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, SampleTrim>>(File.ReadAllText(path), Json) : null;
        return new Dictionary<string, SampleTrim>(saved ?? [], StringComparer.OrdinalIgnoreCase);
    }

    public static void MapClips(this RouteGroupBuilder api)
    {
        api.MapGet("/clips", (AppState s) => s.Session is not { } p ? Results.NotFound() : Results.Json(Load(p), Json));

        api.MapPut("/clips/{lane}", (AppState s, string lane, SampleTrim trim) =>
        {
            if (s.Session is not { } p) return Results.NotFound();
            try { return Results.Json(Save(p, lane, trim), Json); }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
        });
    }

    /// <summary>A lane's sample box (start and end in ms, 0 = the sample's end; gain in dB); a neutral box is removed.</summary>
    public static Dictionary<string, SampleTrim> Save(ProjectSession p, string lane, SampleTrim trim)
    {
        if (!p.Instruments.Contains(lane, StringComparer.OrdinalIgnoreCase)) throw new ArgumentException($"No lane {lane}.");
        if (trim.StartMs < 0 || trim.EndMs < 0 || (trim.EndMs > 0 && trim.EndMs <= trim.StartMs) || trim.GainDb is < -60 or > 24)
            throw new ArgumentException("Start and end are milliseconds into the sample (end after start, 0 = its end); gain is -60 to +24 dB.");
        var clips = Load(p);
        if (trim.Neutral) clips.Remove(lane); else clips[lane] = trim;
        File.WriteAllText(PathOf(p), JsonSerializer.Serialize(clips, Json));
        return clips;
    }
}
