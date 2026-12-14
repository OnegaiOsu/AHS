using System.Text.Json;
using HSAssist.Core.Audio;

namespace HSAssist.Osu.Effects;

/// <summary>
/// Utility: gain, stereo width, mono and polarity, the plain tools a lane needs before or after its
/// plug-ins. Width 1 keeps the stereo image, 0 is mono, 2 doubles the side signal.
/// </summary>
public sealed record UtilitySettings(double GainDb = 0, double Width = 1, bool Mono = false, bool InvertLeft = false, bool InvertRight = false);

public sealed class Utility(UtilitySettings settings) : ISampleEffect
{
    public UtilitySettings Settings { get; } = settings;
    public string Name => "Utility";
    public string Key => FormattableString.Invariant($"utility|{Settings.GainDb}|{Settings.Width}|{Settings.Mono}|{Settings.InvertLeft}|{Settings.InvertRight}");
    public bool Neutral => Math.Abs(Settings.GainDb) < 1e-9 && Math.Abs(Settings.Width - 1) < 1e-9 && !Settings.Mono && !Settings.InvertLeft && !Settings.InvertRight;

    public AudioBuffer Process(AudioBuffer audio)
    {
        if (Neutral) return audio;
        float gain = (float)Math.Pow(10, Settings.GainDb / 20);
        if (audio.ChannelCount == 1)
        {
            float g = gain * (Settings.InvertLeft ? -1 : 1);
            return new AudioBuffer(audio.SampleRate, [audio.Channels[0].Select(x => x * g).ToArray()]);
        }
        var l = audio.Channels[0]; var r = audio.Channels[1];
        float width = Settings.Mono ? 0 : (float)Math.Clamp(Settings.Width, 0, 2);
        float signL = Settings.InvertLeft ? -1 : 1, signR = Settings.InvertRight ? -1 : 1;
        var outL = new float[l.Length]; var outR = new float[r.Length];
        for (int i = 0; i < l.Length; i++)
        {
            float a = l[i] * signL, b = r[i] * signR;
            float mid = (a + b) / 2, side = (a - b) / 2 * width;
            outL[i] = (mid + side) * gain;
            outR[i] = (mid - side) * gain;
        }
        return new AudioBuffer(audio.SampleRate, [outL, outR]);
    }
}

/// <summary>Limiter: a look-ahead peak limiter with a ceiling, so a loud sound never clips in osu!.</summary>
public sealed record LimiterSettings(double CeilingDb = -0.3, double ReleaseMs = 60, double LookaheadMs = 1.5);

public sealed class Limiter(LimiterSettings settings) : ISampleEffect
{
    public LimiterSettings Settings { get; } = settings;
    public string Name => "Limiter";
    public string Key => FormattableString.Invariant($"limiter|{Settings.CeilingDb}|{Settings.ReleaseMs}|{Settings.LookaheadMs}");
    public bool Neutral => false;
    /// <summary>The most the last <see cref="Process"/> turned the sound down, in dB (0: it did nothing).</summary>
    public double LastReductionDb { get; private set; }

    /// <summary>
    /// Gain per sample: the lowest gain any peak within the look-ahead needs, then released slowly.
    /// The look-ahead lets the gain fall before a peak instead of on it, so nothing exceeds the
    /// ceiling and the attack is not distorted. No delay is added: the sound starts where it did.
    /// </summary>
    public AudioBuffer Process(AudioBuffer audio)
    {
        float ceiling = (float)Math.Pow(10, Settings.CeilingDb / 20);
        int n = audio.Length, ahead = Math.Max(1, (int)(Settings.LookaheadMs / 1000 * audio.SampleRate));
        var need = new float[n];
        for (int i = 0; i < n; i++)
        {
            float peak = 0;
            foreach (var c in audio.Channels) peak = Math.Max(peak, Math.Abs(c[i]));
            need[i] = peak > ceiling ? ceiling / peak : 1;
        }
        // Each sample takes the smallest need in [i, i + ahead] (the gain is already down when a peak comes).
        var gain = new float[n];
        var window = new LinkedList<int>();
        for (int i = n - 1; i >= 0; i--)
        {
            while (window.Count > 0 && need[window.Last!.Value] >= need[i]) window.RemoveLast();
            window.AddLast(i);
            while (window.First!.Value > i + ahead) window.RemoveFirst();
            gain[i] = need[window.First.Value];
        }
        // Release: the gain rises back no faster than the release time allows.
        float step = 1f / Math.Max(1, (float)(Settings.ReleaseMs / 1000 * audio.SampleRate));
        float current = 1, lowest = 1;
        for (int i = 0; i < n; i++)
        {
            current = gain[i] < current ? gain[i] : Math.Min(gain[i], current + step);
            gain[i] = current;
            lowest = Math.Min(lowest, current);
        }
        LastReductionDb = lowest < 1 ? -20 * Math.Log10(lowest) : 0;
        if (lowest >= 1) return audio;
        var channels = audio.Channels.Select(c => { var o = new float[n]; for (int i = 0; i < n; i++) o[i] = c[i] * gain[i]; return o; }).ToArray();
        return new AudioBuffer(audio.SampleRate, channels);
    }
}

/// <summary>The built-in devices a lane's chain can hold, by the device path that names them.</summary>
public static class NativeDevices
{
    public const string UtilityPath = "native:utility";
    public const string LimiterPath = "native:limiter";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static bool IsNative(string path) => path.StartsWith("native:", StringComparison.Ordinal);

    /// <summary>The effect for a native device and its settings (JSON in the device's state; empty: defaults).</summary>
    public static ISampleEffect Create(string path, string state) => path switch
    {
        UtilityPath => new Utility(Parse(state, new UtilitySettings())),
        LimiterPath => new Limiter(Parse(state, new LimiterSettings())),
        _ => throw new ArgumentException($"No built-in device {path}."),
    };

    public static string DefaultState(string path) => path switch
    {
        UtilityPath => JsonSerializer.Serialize(new UtilitySettings(), Json),
        LimiterPath => JsonSerializer.Serialize(new LimiterSettings(), Json),
        _ => throw new ArgumentException($"No built-in device {path}."),
    };

    public static string NameOf(string path) => path == UtilityPath ? "Utility" : path == LimiterPath ? "Limiter" : path;

    /// <summary>
    /// A built-in device's automatable parameter: its id (as a plug-in parameter's, so curves are
    /// "deviceId:id"), and the range a curve's 0..1 spans (a switch: on from 0.5). The live engine
    /// (HSAssist.PluginHost NativeProcessor.Set) uses the same table.
    /// </summary>
    public sealed record NativeParameter(uint Id, string Title, double Min, double Max, string Units, bool Switch = false)
    {
        public double Value(double normalized) => Switch ? (normalized >= 0.5 ? 1 : 0) : Min + Math.Clamp(normalized, 0, 1) * (Max - Min);
        public double Normalized(double value) => Switch ? (value >= 0.5 ? 1 : 0) : Math.Clamp((value - Min) / (Max - Min), 0, 1);
    }

    public static IReadOnlyList<NativeParameter> Parameters(string path) => path switch
    {
        UtilityPath => [new(0, "Gain", -36, 12, "dB"), new(1, "Width", 0, 2, ""), new(2, "Mono", 0, 1, "", Switch: true)],
        LimiterPath => [new(0, "Ceiling", -24, 0, "dB"), new(1, "Release", 1, 1000, "ms")],     // look-ahead sets latency: not automated
        _ => [],
    };

    /// <summary>A parameter's value in a device's settings (JSON state).</summary>
    public static double ValueOf(string path, string state, uint id) => path switch
    {
        UtilityPath => Parse(state, new UtilitySettings()) is var u ? id switch { 0 => u.GainDb, 1 => u.Width, 2 => u.Mono ? 1 : 0, _ => 0 } : 0,
        LimiterPath => Parse(state, new LimiterSettings()) is var l ? id switch { 0 => l.CeilingDb, 1 => l.ReleaseMs, _ => 0 } : 0,
        _ => 0,
    };

    /// <summary>The device's settings with automated parameters (id to 0..1) applied: what a hit renders with.</summary>
    public static string WithParameters(string path, string state, IReadOnlyDictionary<uint, double> normalized)
    {
        if (normalized.Count == 0) return state;
        var table = Parameters(path).ToDictionary(x => x.Id);
        double V(uint id, double current) => normalized.TryGetValue(id, out double n) && table.TryGetValue(id, out var x) ? x.Value(n) : current;
        return path switch
        {
            UtilityPath => JsonSerializer.Serialize(Parse(state, new UtilitySettings()) is var u
                ? u with { GainDb = V(0, u.GainDb), Width = V(1, u.Width), Mono = V(2, u.Mono ? 1 : 0) >= 0.5 } : u, Json),
            LimiterPath => JsonSerializer.Serialize(Parse(state, new LimiterSettings()) is var l
                ? l with { CeilingDb = V(0, l.CeilingDb), ReleaseMs = V(1, l.ReleaseMs) } : l, Json),
            _ => state,
        };
    }

    private static T Parse<T>(string state, T fallback)
    {
        if (string.IsNullOrWhiteSpace(state)) return fallback;
        try { return JsonSerializer.Deserialize<T>(state, Json) ?? fallback; }
        catch (JsonException) { return fallback; }
    }
}
