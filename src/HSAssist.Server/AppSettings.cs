using System.Text.Json;

namespace HSAssist.Server;

/// <summary>
/// The app's own settings (Settings dialog), kept in %LocalAppData%\HSAssist\settings.json:
/// the osu! Songs folder, the sample folders, the VST3 folders and the render tail cap.
/// The sample folders are read when the app starts.
/// </summary>
public sealed record AppSettings
{
    public string? OsuSongsFolder { get; init; }
    public List<string> SampleFolders { get; init; } = [];
    public List<string> Vst3Folders { get; init; } = [];
    /// <summary>Longest a plug-in render may ring on after the sample ends, in seconds.</summary>
    public double TailCapSeconds { get; init; } = 5;
    /// <summary>Plug-in audition output: "wasapi" (shared), "wasapi-exclusive" or "asio".</summary>
    public string AudioDriver { get; init; } = "wasapi";
    /// <summary>The output device (WASAPI) or driver (ASIO) by name; empty for the default.</summary>
    public string AudioDevice { get; init; } = "";
    public int AudioLatencyMs { get; init; } = 30;
    /// <summary>Who plays the arrangement: "browser" (Web Audio, the system output) or "native" (this output: WASAPI or ASIO).</summary>
    public string Playback { get; init; } = "native";
    /// <summary>The app's UI size (Ctrl+= and Ctrl+-): 1 is 100 %.</summary>
    public double UiScale { get; init; } = 1;

    /// <summary>%LocalAppData%\HSAssist, or HSASSIST_SETTINGS_DIR (a test instance's own settings and caches).</summary>
    public static string Folder => Environment.GetEnvironmentVariable("HSASSIST_SETTINGS_DIR") is { Length: > 0 } own
        ? own : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HSAssist");
    public static string FilePath => Path.Combine(Folder, "settings.json");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static AppSettings Load()
    {
        try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json) ?? new() : new(); }
        catch (JsonException) { return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
    }

    /// <summary>The standard VST3 folder plus the user's own, existing ones only.</summary>
    public IReadOnlyList<string> Vst3SearchFolders() =>
        new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles), "VST3") }
            .Concat(Vst3Folders).Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public static void MapSettings(RouteGroupBuilder api)
    {
        api.MapGet("/settings", () => Results.Json(new { settings = Load(), file = FilePath, vst3Search = Load().Vst3SearchFolders() }, Json));
        api.MapPut("/settings", (AppSettings settings) =>
        {
            if (settings.TailCapSeconds is < 0.25 or > 30) return Results.BadRequest(new { error = "The tail cap is 0.25 to 30 seconds." });
            if (settings.AudioDriver is not ("wasapi" or "wasapi-exclusive" or "asio")) return Results.BadRequest(new { error = "The driver is wasapi, wasapi-exclusive or asio." });
            if (settings.Playback is not ("browser" or "native")) return Results.BadRequest(new { error = "Playback is browser or native." });
            if (settings.AudioLatencyMs is < 3 or > 200) return Results.BadRequest(new { error = "The output latency is 3 to 200 ms." });
            var missing = settings.SampleFolders.Concat(settings.Vst3Folders).Append(settings.OsuSongsFolder ?? "")
                .Where(f => f.Length > 0 && !Directory.Exists(f)).ToList();
            if (missing.Count > 0) return Results.BadRequest(new { error = $"No such folder: {string.Join(", ", missing)}" });
            settings.Save();
            return Results.Json(new { settings, file = FilePath, vst3Search = settings.Vst3SearchFolders() }, Json);
        });
    }
}
