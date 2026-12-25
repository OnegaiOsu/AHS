using System.Text.Json;

namespace HSAssist.Server;

/// <summary>
/// The app's own settings (Settings dialog), kept in %LocalAppData%\HSAssist\settings.json:
/// the osu! Songs folder, the sample folders, the VST3 folders and the render tail cap.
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
    /// <summary>The output's buffer in frames (as DAWs set it); 0: from <see cref="AudioLatencyMs"/> (settings saved before).</summary>
    public int AudioBufferFrames { get; init; }
    /// <summary>The output's sample rate (ASIO); 0: the driver's own.</summary>
    public int AudioSampleRate { get; init; }
    /// <summary>The rate the output last ran at: the export runs plug-ins at it too, since many sound a little different at another.</summary>
    public int EngineRate { get; init; } = 48000;
    /// <summary>Recording: taps are placed this much earlier (ms), for the keyboard's and your own delay.</summary>
    public double RecordOffsetMs { get; init; }
    /// <summary>Who plays the arrangement: "browser" (Web Audio, the system output) or "native" (this output: WASAPI or ASIO).</summary>
    public string Playback { get; init; } = "native";
    /// <summary>Split a newly imported song into stems (drums, kit). Off: no stems, no GPU work, the song plays whole.</summary>
    public bool SeparateStems { get; init; } = true;
    /// <summary>The app's UI size (Ctrl+= and Ctrl+-): 1 is 100 %.</summary>
    public double UiScale { get; init; } = 1;
    /// <summary>The colour theme: "graphite" (lighter grey, the default) or "dark" (the design system's black); applies on the next start.</summary>
    public string Theme { get; init; } = "graphite";
    /// <summary>Look for a newer release on GitHub when the app starts (nothing is downloaded without a click).</summary>
    public bool CheckUpdates { get; init; } = true;
    /// <summary>The components that were asked for and are not there yet, by their ids: their downloads go on when the app starts.</summary>
    public List<string> Downloads { get; init; } = [];

    /// <summary>%LocalAppData%\HSAssist, or HSASSIST_SETTINGS_DIR (a test instance's own settings and caches).</summary>
    public static string Folder => Environment.GetEnvironmentVariable("HSASSIST_SETTINGS_DIR") is { Length: > 0 } own
        ? own : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HSAssist");
    public static string FilePath => Path.Combine(Folder, "settings.json");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static readonly HSAssist.Core.IO.FileCache<AppSettings> Files = new(Read);

    /// <summary>The settings as saved now (read again only when the file changed: the engine asks many times a second).</summary>
    public static AppSettings Load() => Files.Get(FilePath);

    private static AppSettings Read(string path)
    {
        try { return HSAssist.Core.IO.AtomicFile.Exists(path) ? JsonSerializer.Deserialize<AppSettings>(HSAssist.Core.IO.AtomicFile.ReadAllText(path), Json) ?? new() : new(); }
        catch (JsonException) { return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(Folder);
        HSAssist.Core.IO.AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
    }

    /// <summary>The standard VST3 folder plus the user's own, existing ones only.</summary>
    public IReadOnlyList<string> Vst3SearchFolders() =>
        new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles), "VST3") }
            .Concat(Vst3Folders).Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

}
