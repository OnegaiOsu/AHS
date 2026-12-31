using System.Text.Json;
using AHS.Core.Audio;
using AHS.Core.Effects;

namespace AHS.Osu.Effects;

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

    public AudioBuffer Process(AudioBuffer audio) => Neutral ? audio : Process(audio, [(0, Settings)]);

    /// <summary>How fast a gain or width that changes during a sound glides to its new value, per sample (the live engine's).</summary>
    private const float Glide = 0.01f;

    /// <summary>With settings that change during the sound (automation): each from its frame on, the first from 0.</summary>
    public static AudioBuffer Process(AudioBuffer audio, IReadOnlyList<(int Frame, UtilitySettings Settings)> changes)
    {
        static float GainOf(UtilitySettings s) => (float)Math.Pow(10, s.GainDb / 20);
        static float WidthOf(UtilitySettings s) => s.Mono ? 0 : (float)Math.Clamp(s.Width, 0, 2);
        var first = changes[0].Settings;
        float signL = first.InvertLeft ? -1 : 1, signR = first.InvertRight ? -1 : 1;
        float gain = GainOf(first), width = WidthOf(first), gainTo = gain, widthTo = width;
        bool mono = audio.ChannelCount == 1;
        var l = audio.Channels[0]; var r = mono ? l : audio.Channels[1];
        var outL = new float[l.Length]; var outR = mono ? outL : new float[r.Length];
        for (int i = 0, next = 1; i < l.Length; i++)
        {
            for (; next < changes.Count && changes[next].Frame <= i; next++) (gainTo, widthTo) = (GainOf(changes[next].Settings), WidthOf(changes[next].Settings));
            if (gain != gainTo) gain = Math.Abs(gainTo - gain) < 1e-5f ? gainTo : gain + (gainTo - gain) * Glide;
            if (width != widthTo) width = Math.Abs(widthTo - width) < 1e-5f ? widthTo : width + (widthTo - width) * Glide;
            if (mono) { outL[i] = l[i] * gain * signL; continue; }
            float a = l[i] * signL, b = r[i] * signR;
            float mid = (a + b) / 2, side = (a - b) / 2 * width;
            outL[i] = (mid + side) * gain;
            outR[i] = (mid - side) * gain;
        }
        return new AudioBuffer(audio.SampleRate, mono ? [outL] : [outL, outR]);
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
    /// The gain comes down over the look-ahead, before a peak, and recovers slowly (<see cref="LimiterGain"/>), so nothing exceeds
    /// the ceiling and neither is heard as a click. No delay is added: the sound starts where it did. One that stays under the
    /// ceiling is returned as it is.
    /// </summary>
    public AudioBuffer Process(AudioBuffer audio) => Process(audio, [(0, Settings)]);

    /// <summary>With settings that change during the sound (automation): each from its frame on, the first from 0. The look-ahead is the first one's.</summary>
    public AudioBuffer Process(AudioBuffer audio, IReadOnlyList<(int Frame, LimiterSettings Settings)> changes)
    {
        static float CeilingOf(LimiterSettings s) => (float)Math.Pow(10, s.CeilingDb / 20);
        double ReleaseOf(LimiterSettings s) => LimiterGain.Release(s.ReleaseMs, audio.SampleRate);
        int n = audio.Length;
        LastReductionDb = 0;
        float ceiling = CeilingOf(changes[0].Settings);
        int next = 1;
        float Need(int i)
        {
            for (; next < changes.Count && changes[next].Frame <= i; next++) ceiling = CeilingOf(changes[next].Settings);
            float peak = 0;
            foreach (var c in audio.Channels) peak = Math.Max(peak, Math.Abs(c[i]));
            return LimiterGain.Need(peak, ceiling);
        }
        int first = 0;
        while (first < n && Need(first) >= 1) first++;
        if (first == n) return audio;

        // Again from the start: the settings change on the way.
        (ceiling, next) = (CeilingOf(changes[0].Settings), 1);
        var gains = new LimiterGain(LimiterGain.Samples(Settings.LookaheadMs, audio.SampleRate));
        double release = ReleaseOf(changes[0].Settings);
        float lowest = 1;
        var channels = audio.Channels.Select(_ => new float[n]).ToArray();
        for (int i = 0, at = -gains.Ahead, moved = 1; at < n; i++, at++)
        {
            for (; moved < changes.Count && changes[moved].Frame <= at; moved++) release = ReleaseOf(changes[moved].Settings);
            float gain = gains.Next(i < n ? Need(i) : 1, release);
            if (at < 0) continue;
            lowest = Math.Min(lowest, gain);
            for (int c = 0; c < channels.Length; c++) channels[c][at] = audio.Channels[c][at] * gain;
        }
        LastReductionDb = -20 * Math.Log10(lowest);
        return new AudioBuffer(audio.SampleRate, channels);
    }
}

/// <summary>The built-in devices a lane's chain can hold, by the device path that names them: Utility and Limiter, and the effects (<see cref="BuiltInEffect"/>).</summary>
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
        _ => new StreamedEffect(Effect(path), state),
    };

    private static BuiltInEffect Effect(string path) => BuiltInEffect.Of(path) ?? throw new ArgumentException($"No built-in device {path}.");

    public static string DefaultState(string path) => path switch
    {
        UtilityPath => JsonSerializer.Serialize(new UtilitySettings(), Json),
        LimiterPath => JsonSerializer.Serialize(new LimiterSettings(), Json),
        _ => Effect(path).DefaultState,
    };

    public static string NameOf(string path) => path == UtilityPath ? "Utility" : path == LimiterPath ? "Limiter" : BuiltInEffect.Of(path)?.Name ?? path;

    /// <summary>A device's automatable controls. The live engine (AHS.PluginHost NativeProcessor) has the same.</summary>
    public static IReadOnlyList<NativeParameter> Parameters(string path) => path switch
    {
        UtilityPath => [new(0, "Gain", -36, 12, "dB"), new(1, "Width", 0, 2, "") { Default = 1 }, new(2, "Mono", 0, 1, "", Switch: true)],
        LimiterPath => [new(0, "Ceiling", -24, 0, "dB") { Default = -0.3 }, new(1, "Release", 1, 1000, "ms") { Default = 60 }],     // look-ahead sets latency: not automated
        _ => BuiltInEffect.Of(path)?.Parameters ?? [],
    };

    /// <summary>A parameter's value in a device's settings (JSON state).</summary>
    public static double ValueOf(string path, string state, uint id) => path switch
    {
        UtilityPath => Parse(state, new UtilitySettings()) is var u ? id switch { 0 => u.GainDb, 1 => u.Width, 2 => u.Mono ? 1 : 0, _ => 0 } : 0,
        LimiterPath => Parse(state, new LimiterSettings()) is var l ? id switch { 0 => l.CeilingDb, 1 => l.ReleaseMs, _ => 0 } : 0,
        _ => BuiltInEffect.Of(path)?.Settings(state) is { } values && id < values.Length ? values[id] : 0,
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
            _ => BuiltInEffect.Of(path) is { } effect ? effect.State([.. effect.Settings(state).Select((now, id) => V((uint)id, now))]) : state,
        };
    }

    /// <summary>
    /// A sound through a device whose automated parameters move while it plays: <paramref name="start"/> are their values
    /// (0..1) as it starts, <paramref name="moves"/> the ones after that, each from a time (seconds) on.
    /// </summary>
    /// <param name="tail">How long it may ring on (null: as <see cref="Tail"/> has it).</param>
    /// <param name="cut">Told when it still rang as that was up.</param>
    /// <param name="broken">Told when it gave broken sound (<see cref="BrokenSound"/>): that is silent.</param>
    public static AudioBuffer Process(string path, string state, IReadOnlyDictionary<uint, double> start,
                                      IReadOnlyList<(double Seconds, uint Id, double Value)> moves, AudioBuffer audio, Tail? tail = null, Action? cut = null, Action? broken = null)
    {
        var output = Processed(path, state, start, moves, audio, tail, cut);
        if (BrokenSound.Silenced(output.Channels) is not { } silenced) return output;
        broken?.Invoke();
        return new AudioBuffer(output.SampleRate, silenced);
    }

    private static AudioBuffer Processed(string path, string state, IReadOnlyDictionary<uint, double> start,
                                         IReadOnlyList<(double Seconds, uint Id, double Value)> moves, AudioBuffer audio, Tail? tail, Action? cut)
    {
        if (BuiltInEffect.Of(path) is { } kind)
        {
            var effect = new StreamedEffect(kind, state, tail);
            var output = effect.Process(audio, start, [.. moves.Select(m => (Frame: (int)(m.Seconds * audio.SampleRate), m.Id, m.Value)).OrderBy(m => m.Frame)]);
            if (effect.Cut) cut?.Invoke();
            return output;
        }
        if (moves.Count == 0) return Create(path, WithParameters(path, state, start)).Process(audio);
        var now = new Dictionary<uint, double>(start);
        var changes = new List<(int Frame, string State)> { (0, WithParameters(path, state, now)) };
        foreach (var moment in moves.GroupBy(m => (int)(m.Seconds * audio.SampleRate)).OrderBy(g => g.Key))
        {
            foreach (var move in moment) now[move.Id] = move.Value;
            changes.Add((moment.Key, WithParameters(path, state, now)));
        }
        return path switch
        {
            UtilityPath => Utility.Process(audio, [.. changes.Select(c => (c.Frame, Parse(c.State, new UtilitySettings())))]),
            LimiterPath => new Limiter(Parse(state, new LimiterSettings())).Process(audio, [.. changes.Select(c => (c.Frame, Parse(c.State, new LimiterSettings())))]),
            _ => throw new ArgumentException($"No built-in device {path}."),
        };
    }

    private static T Parse<T>(string state, T fallback)
    {
        if (string.IsNullOrWhiteSpace(state)) return fallback;
        try { return JsonSerializer.Deserialize<T>(state, Json) ?? fallback; }
        catch (JsonException) { return fallback; }
    }
}
