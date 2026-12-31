using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AHS.Plugins;

/// <summary>
/// One plug-in on a lane: which plug-in (module path and class), its saved state (base64, as the
/// plug-in saves it; very large ones are a name, <see cref="StateStore"/>) and whether it is bypassed. <see cref="Id"/> is the device's own, stable id.
/// </summary>
public sealed record ChainDevice(string Id, string Path, string ClassId, string Name, string Vendor, [property: JsonConverter(typeof(StateStore.InFile))] string State, bool Bypass = false)
{
    /// <summary>The file it is loaded from here: the installed one (<see cref="PluginList"/>). <see cref="Path"/> stays the project's, and names what was rendered with it.</summary>
    [JsonIgnore] public string File => LaneChain.IsNative(this) ? Path : PluginList.Installed.FileOf(Path, ClassId) ?? Path;
}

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
        string text = FormattableString.Invariant($"note{ChainFile.Version}|{rules}|{i.Path.ToLowerInvariant()}|{i.ClassId}|{ChainFile.StateDigest(i.State)}|{Note}|{Velocity}|{LengthSeconds}|{WarmupMs}|roll{Roll}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16].ToLowerInvariant();
    }

    /// <summary>The devices that render: switched on, and installed on this computer.</summary>
    [JsonIgnore] public IReadOnlyList<ChainDevice> Active => Devices.Where(d => !d.Bypass && Installed(d)).ToList();

    /// <summary>Active by choice, but missing here (the project came from another computer, or the plug-in was removed).</summary>
    [JsonIgnore] public IReadOnlyList<ChainDevice> Missing => Devices.Where(d => !d.Bypass && !Installed(d)).ToList();

    public static bool Installed(ChainDevice d) => IsNative(d) || PluginList.Installed.FileOf(d.Path, d.ClassId) is not null;

    /// <summary>A built-in device (Utility, Limiter): rendered in the app, its settings as JSON in the state.</summary>
    public static bool IsNative(ChainDevice d) => d.Path.StartsWith("native:", StringComparison.Ordinal);

    /// <summary>
    /// Set for a device that sounds different since an update: what was rendered through it before is not used again. A plug-in with one
    /// input got the left side only.
    /// </summary>
    private static string Made(ChainDevice d) => d.Path == "native:limiter" ? "|made2" : !IsNative(d) && PluginInputs.Of(d.Path, d.ClassId) == 1 ? "|middle" : "";

    /// <summary>
    /// What makes a rendered sound different: each active device's plug-in and state, and the
    /// render rules. Null when nothing is active (the sound is the plain bounce).
    /// </summary>
    public string? Key(RenderRules rules)
    {
        var active = Active;
        if (active.Count == 0) return null;
        var text = new StringBuilder($"chain{ChainFile.Version}|{rules}|roll{Roll}");
        foreach (var d in active) text.Append('|').Append(d.Path.ToLowerInvariant()).Append('|').Append(d.ClassId).Append('|').Append(ChainFile.StateDigest(d.State)).Append(Made(d));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..12].ToLowerInvariant();
    }
}

/// <summary>
/// How a render ends: once the output stays below <see cref="ThresholdDb"/> for
/// <see cref="HoldMs"/> after the sample ends (cut where that quiet began), or at
/// <see cref="CapSeconds"/> of tail. Plug-ins run at <see cref="Rate"/>, playback's sample rate: oversampling,
/// filters near the top and some synths' oscillators sound different at another. The rules are part of a render's cache name.
/// </summary>
public sealed record RenderRules(double ThresholdDb = -80, double HoldMs = 250, double CapSeconds = 5, int Rate = 48000)
{
    public override string ToString() => FormattableString.Invariant($"{ThresholdDb}/{HoldMs}/{CapSeconds}/{Rate}");
}

/// <summary>chains.json in the project folder: every lane's device chain.</summary>
public sealed record ChainFile(Dictionary<string, LaneChain> Lanes)
{
    /// <summary>Of the renders: 2 pre-roll 0.2 s of silence (plug-ins that glide their settings in); 3 are kept as float (nothing over full scale is cut before the export).</summary>
    public const int Version = 3;

    // A state is up to megabytes of text and names every sound it makes: hashed once, for as long as the string lives.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<string, string> Digests = new();
    /// <summary>A device's saved state as a short name.</summary>
    public static string StateDigest(string state) => StateStore.IsKept(state) ? StateStore.DigestOf(state) : Digests.GetValue(state, static s => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))));

    public const string DefaultName = "chains.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public LaneChain Of(string lane) => Lanes.TryGetValue(lane, out var chain) ? chain : new([]);

    public static ChainFile Empty() => new(new Dictionary<string, LaneChain>(StringComparer.OrdinalIgnoreCase));

    /// <summary>The file's chains, none without a file. A damaged one throws a <see cref="JsonException"/>.</summary>
    public static ChainFile Load(string path)
    {
        if (!Exists(path)) return Empty();
        var file = JsonSerializer.Deserialize<ChainFile>(Text(ReadFile(path)), Json) ?? throw new JsonException("The file holds nothing.");
        return new ChainFile(new Dictionary<string, LaneChain>(file.Lanes ?? [], StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>The very large settings in it, by their names (<see cref="StateStore"/>).</summary>
    [JsonIgnore] public IEnumerable<string> Kept => Lanes.Values.SelectMany(c => c.Devices.Append(c.Instrument)).OfType<ChainDevice>().Select(d => d.State).Where(StateStore.IsKept);

    /// <summary>The same as text with those names in it, for as long as the app runs: never a project's file.</summary>
    private static readonly JsonSerializerOptions Named = new(Json) { Converters = { StateStore.ByName } };
    public byte[] ToNamed() => JsonSerializer.SerializeToUtf8Bytes(this, Named);
    public static ChainFile FromNamed(ReadOnlySpan<byte> text) => new(new Dictionary<string, LaneChain>(JsonSerializer.Deserialize<ChainFile>(text, Named)!.Lanes, StringComparer.OrdinalIgnoreCase));

    /// <summary>In the instant a file is replaced Windows says it is not there: one that seems to be missing is looked for again once no save is under way.</summary>
    public static bool Exists(string path) => File.Exists(path) || IsBack(path);

    /// <summary>Whether a file that was not there a moment ago is there after all. For whoever has looked for it already.</summary>
    public static bool IsBack(string path)
    {
        // Never saved by this program, so not being replaced either: a save has its turn before it touches the file.
        if (!Turns.TryGetValue(Path.GetFullPath(path), out var turn)) return false;
        lock (turn) return File.Exists(path);
    }

    /// <summary>What the file holds, also when it is being replaced this very moment. Null: there is no such file. One that others hold throws at once.</summary>
    public static byte[]? ReadIfThere(string path)
    {
        for (int attempt = 0; Exists(path); attempt++)
        {
            try { return File.ReadAllBytes(path); }
            catch (FileNotFoundException) when (attempt < 40) { /* it went just now: there again, or deleted */ }
        }
        return null;
    }

    /// <summary>Without the mark some editors put before UTF-8.</summary>
    private static ReadOnlySpan<byte> Text(byte[] file) => file.AsSpan().StartsWith("\uFEFF"u8) ? file.AsSpan(3) : file;

    /// <summary>The file, waited for when it is being replaced this very moment.</summary>
    private static byte[] ReadFile(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return File.ReadAllBytes(path); }
            catch (FileNotFoundException) when (attempt < 40 && Exists(path)) { /* there again */ }
            catch (Exception e) when (e is IOException and not FileNotFoundException or UnauthorizedAccessException && attempt < 40) { Thread.Sleep(Random.Shared.Next(1, 8)); }
        }
    }

    // Each file has its own turn: a save may wait seconds for its file, and nobody who looks for another project's waits with it.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> Turns = new(StringComparer.OrdinalIgnoreCase);
    private static object TurnOf(string path) => Turns.GetOrAdd(Path.GetFullPath(path), static _ => new object());
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> Written = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>How many times this program has written the file: a change is noticed even when its time and size did not move.</summary>
    public static long Saves(string path) => Written.GetValueOrDefault(Path.GetFullPath(path));

    /// <param name="path">The file.</param>
    /// <param name="toDisk">Waits until the disk has it (up to a tenth of a second on a hard disk): a power cut right after a save can leave a file of nothing else.</param>
    public void Save(string path, bool toDisk = false)
    {
        Put(path, temp => WriteTo(temp, toDisk));
        Written.AddOrUpdate(Path.GetFullPath(path), 1, (_, n) => n + 1);
    }

    /// <summary>Straight to the file: through a stream of its own the serializer would hold very large settings in memory first.</summary>
    private void WriteTo(string path, bool toDisk)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using (var writer = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true })) JsonSerializer.Serialize(writer, this, Json);
        file.Flush(flushToDisk: toDisk);
    }

    /// <summary>Another way to make the file, in one step with every other save of it.</summary>
    /// <param name="write">Writes it to the path it is given. Null: there is none any more.</param>
    public static void Save(string path, Action<string>? write)
    {
        if (write is null) lock (TurnOf(path)) File.Delete(path);
        else Put(path, write);
        Written.AddOrUpdate(Path.GetFullPath(path), 1, (_, n) => n + 1);
    }

    /// <summary>A save that was counted when it was asked for, on a thread of its own.</summary>
    /// <param name="wanted">Asked just before the file is replaced: nothing newer came meanwhile.</param>
    /// <param name="done">The file is in place; no other save of it comes in between.</param>
    public void SaveLate(string path, Func<bool> wanted, Action done) => Put(path, temp => WriteTo(temp, toDisk: true), wanted, done);

    private static void Put(string path, Action<string> write, Func<bool>? wanted = null, Action? done = null)
    {
        // Whole or not at all, through a temporary file of its own (this project stands alone, so not AHS.Core's AtomicFile).
        string temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            write(temp);
            // Windows does not replace a file while it is open, not even for reading: many short looks for a free moment.
            lock (TurnOf(path))
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (true)
                {
                    if (wanted?.Invoke() == false) return;
                    try { File.Move(temp, path, overwrite: true); break; }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException && clock.Elapsed < TimeSpan.FromSeconds(5)
                                              && !(File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0))
                    {
                        Thread.Sleep(Random.Shared.Next(1, 12));
                    }
                }
                done?.Invoke();
            }
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* left behind, never read */ }
        }
    }
}
