using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HSAssist.Plugins;

/// <summary>
/// One plug-in on a lane: which plug-in (module path and class), its saved state (base64, as the
/// plug-in saves it) and whether it is bypassed. <see cref="Id"/> is the device's own, stable id.
/// </summary>
public sealed record ChainDevice(string Id, string Path, string ClassId, string Name, string Vendor, string State, bool Bypass = false);

/// <summary>
/// A lane's devices in order: the lane's sample goes through each one before it is exported.
/// <see cref="Roll"/> counts re-rolls: each one renders every sound of the lane anew (for plug-ins
/// that sound a little different each time).
/// </summary>
public sealed record LaneChain(List<ChainDevice> Devices, int Roll = 0)
{
    /// <summary>
    /// An instrument that plays the lane instead of its sample: each hit sounds <see cref="Note"/>
    /// at <see cref="Velocity"/> for <see cref="LengthSeconds"/>, rendered once as a one-shot that
    /// then goes through the chain like a sample. Null: the lane plays its sample.
    /// </summary>
    public ChainDevice? Instrument { get; init; }
    public int Note { get; init; } = 60;
    public double Velocity { get; init; } = 0.8;
    public double LengthSeconds { get; init; } = 0.25;
    /// <summary>Silence fed before the note, for instruments that load their samples in the background.</summary>
    public int WarmupMs { get; init; } = 1500;

    /// <summary>What makes the instrument's note sound different (null without an instrument, or when it is not installed).</summary>
    public string? NoteKey(RenderRules rules)
    {
        if (Instrument is not { } i || i.Bypass || !Installed(i)) return null;
        string text = FormattableString.Invariant($"note{ChainFile.Version}|{rules}|{i.Path.ToLowerInvariant()}|{i.ClassId}|{i.State}|{Note}|{Velocity}|{LengthSeconds}|{WarmupMs}|roll{Roll}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16].ToLowerInvariant();
    }

    /// <summary>The devices that render: switched on, and installed on this computer.</summary>
    public IReadOnlyList<ChainDevice> Active => Devices.Where(d => !d.Bypass && Installed(d)).ToList();

    /// <summary>Active by choice, but missing here (the project came from another computer, or the plug-in was removed).</summary>
    public IReadOnlyList<ChainDevice> Missing => Devices.Where(d => !d.Bypass && !Installed(d)).ToList();

    public static bool Installed(ChainDevice d) => IsNative(d) || Directory.Exists(d.Path) || File.Exists(d.Path);

    /// <summary>A built-in device (Utility, Limiter): rendered in the app, its settings as JSON in the state.</summary>
    public static bool IsNative(ChainDevice d) => d.Path.StartsWith("native:", StringComparison.Ordinal);

    /// <summary>
    /// What makes a rendered sound different: each active device's plug-in and state, and the
    /// render rules. Null when nothing is active (the sound is the plain bounce).
    /// </summary>
    public string? Key(RenderRules rules)
    {
        var active = Active;
        if (active.Count == 0) return null;
        var text = new StringBuilder($"chain{ChainFile.Version}|{rules}|roll{Roll}");
        foreach (var d in active) text.Append('|').Append(d.Path.ToLowerInvariant()).Append('|').Append(d.ClassId).Append('|').Append(d.State);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..12].ToLowerInvariant();
    }
}

/// <summary>
/// How a render ends: once the output stays below <see cref="ThresholdDb"/> for
/// <see cref="HoldMs"/> after the sample ends (cut where that quiet began), or at
/// <see cref="CapSeconds"/> of tail.
/// </summary>
public sealed record RenderRules(double ThresholdDb = -80, double HoldMs = 250, double CapSeconds = 5)
{
    public override string ToString() => FormattableString.Invariant($"{ThresholdDb}/{HoldMs}/{CapSeconds}");
}

/// <summary>chains.json in the project folder: every lane's device chain.</summary>
public sealed record ChainFile(Dictionary<string, LaneChain> Lanes)
{
    public const int Version = 2;     // 2: renders pre-roll 0.2 s of silence (plug-ins that glide their settings in)
    public const string DefaultName = "chains.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public LaneChain Of(string lane) => Lanes.TryGetValue(lane, out var chain) ? chain : new([]);

    public static ChainFile Empty() => new(new Dictionary<string, LaneChain>(StringComparer.OrdinalIgnoreCase));

    public static ChainFile Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return Empty();
            var file = JsonSerializer.Deserialize<ChainFile>(File.ReadAllText(path), Json);
            return new ChainFile(new Dictionary<string, LaneChain>(file?.Lanes ?? [], StringComparer.OrdinalIgnoreCase));
        }
        catch (JsonException) { return Empty(); }
    }

    public void Save(string path)
    {
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
        File.Move(temp, path, overwrite: true);
    }
}
