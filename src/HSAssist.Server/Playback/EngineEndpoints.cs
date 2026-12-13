namespace HSAssist.Server.Playback;

/// <summary>
/// The native engine's routes. The UI keeps its mixer state and sends it with each command; the
/// engine reads the project's hits, samples, automation and sample boxes itself.
/// </summary>
public static class EngineEndpoints
{
    public sealed record PlayRequest(double From, MixState Mix);
    public sealed record PreviewRequest(string Path, double StartMs = 0, double EndMs = 0, double GainDb = 0);
    public sealed record ClipsRequest(double[] Times, double Length, double Gap, string Tag);
    public sealed record BounceRequest(double From, double Seconds, string Output);

    private static IResult Run(Action action, NativeEngine engine)
    {
        try
        {
            action();
            return Results.Json(engine.State());
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or ArgumentException or System.Runtime.InteropServices.COMException
                                   or NAudio.MmException or FileNotFoundException)
        {
            return Results.BadRequest(new { error = $"Native playback: {e.Message}" });
        }
    }

    public static void MapEngine(this RouteGroupBuilder api)
    {
        api.MapGet("/engine", (NativeEngine engine) => Results.Json(engine.State()));
        api.MapPost("/engine/play", (AppState s, NativeEngine engine, PlayRequest request) =>
            s.Session is { } p ? Run(() => engine.Play(p, request.From, request.Mix), engine) : Results.NotFound());
        api.MapPost("/engine/stop", (NativeEngine engine) => Run(engine.Stop, engine));
        // Live playback: gets the project ready to play (output open, audio decoded, plug-ins loaded),
        // so the first Play after opening a project starts at once.
        api.MapPost("/engine/prepare", (AppState s, NativeEngine engine) =>
            s.Session is { } p ? Run(() => engine.Prepare(p), engine) : Results.NotFound());
        // Checks: when the live engine runs offline (Settings audio driver "offline"), plays from a time into a file.
        api.MapPost("/engine/bounce", (NativeEngine engine, BounceRequest request) => Run(() => engine.Bounce(request.From, request.Seconds, request.Output), engine));
        api.MapPut("/engine/mix", (AppState s, NativeEngine engine, MixState mix) => Run(() => engine.SetMix(s.Session, mix), engine));
        api.MapPost("/engine/preview", (NativeEngine engine, PreviewRequest request) =>
            File.Exists(request.Path) ? Run(() => engine.Preview(request.Path, request.StartMs, request.EndMs, request.GainDb, request.Path), engine)
                                      : Results.NotFound(new { error = "No such sample." }));
        api.MapPost("/engine/clips", (AppState s, NativeEngine engine, ClipsRequest request) =>
            s.Session is { } p ? Run(() => engine.PlayClips(p, request.Times, request.Length, request.Gap, request.Tag), engine) : Results.NotFound());
    }
}
