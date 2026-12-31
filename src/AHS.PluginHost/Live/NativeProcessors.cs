using System.Text.Json;
using AHS.Core.Effects;

namespace AHS.PluginHost.Live;

/// <summary>
/// The built-in devices for live playback, streaming in place on a lane's buffers. The effects are the export's own code
/// (<see cref="BuiltInEffect"/>). Utility and Limiter match the export's (AHS.Osu.Effects): the same settings JSON and the
/// same arithmetic; the limiter looks ahead by delaying the sound, so it reports that delay as its latency.
/// </summary>
internal abstract class NativeProcessor
{
    public virtual int Latency => 0;

    /// <summary>The most this device turned the level down since the last call, dB (a limiter's gain reduction); 0 for the others.</summary>
    public virtual float TakeReductionDb() => 0;
    public abstract void Process(float[] l, float[] r, int n);

    /// <summary>Forgets the sound inside it (the transport jumped): what was in a look-ahead must not play at the new place.</summary>
    public virtual void Reset() { }

    /// <summary>Other settings while it sounds; a parameter that is <paramref name="automated"/> keeps its value. False: it cannot, and is made anew with them.</summary>
    public virtual bool Take(string state, IReadOnlySet<uint>? automated) => false;

    /// <summary>
    /// An automated parameter (0..1 over the range of AHS.Osu NativeDevices.Parameters:
    /// Utility 0 gain -36..12 dB, 1 width 0..2, 2 mono; Limiter 0 ceiling -24..0 dB, 1 release 1..1000 ms).
    /// </summary>
    public virtual void Set(uint id, double normalized) { }

    protected static double Range(double normalized, double min, double max) => min + Math.Clamp(normalized, 0, 1) * (max - min);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static NativeProcessor? Create(string path, string state, int rate) => path switch
    {
        "native:utility" => new UtilityProcessor(Parse(state, new UtilitySettings())),
        "native:limiter" => new LimiterProcessor(Parse(state, new LimiterSettings()), rate),
        _ => BuiltInEffect.Of(path) is { } effect ? new EffectProcessor(effect.Create(state, rate)) : null,
    };

    private static T Parse<T>(string state, T fallback)
    {
        if (string.IsNullOrWhiteSpace(state)) return fallback;
        try { return JsonSerializer.Deserialize<T>(state, Json) ?? fallback; }
        catch (JsonException) { return fallback; }
    }

    internal sealed record UtilitySettings(double GainDb = 0, double Width = 1, bool Mono = false, bool InvertLeft = false, bool InvertRight = false);
    internal sealed record LimiterSettings(double CeilingDb = -0.3, double ReleaseMs = 60, double LookaheadMs = 1.5);
}

/// <summary>One of the built-in effects (EQ, reverb ...). It rings on when the transport jumps or stops, as a plug-in does.</summary>
internal sealed class EffectProcessor(StreamEffect effect) : NativeProcessor
{
    public override int Latency => effect.Latency;
    public override void Process(float[] l, float[] r, int n) => effect.Process(l.AsSpan(0, n), r.AsSpan(0, n));
    public override void Set(uint id, double normalized) => effect.Set(id, normalized);

    public override bool Take(string state, IReadOnlySet<uint>? automated)
    {
        effect.Take(state, automated);
        return true;
    }
}

internal sealed class UtilityProcessor(NativeProcessor.UtilitySettings s) : NativeProcessor
{
    private float _gain = (float)Math.Pow(10, s.GainDb / 20);
    // The gain now, glided to the set one over a few milliseconds: an automated value jumped at the block's start (a click).
    private float _gainNow = (float)Math.Pow(10, s.GainDb / 20);
    private const float Glide = 0.01f;
    private double _widthSetting = Math.Clamp(s.Width, 0, 2);
    private bool _mono = s.Mono;
    private float _width = s.Mono ? 0 : (float)Math.Clamp(s.Width, 0, 2), _widthNow = s.Mono ? 0 : (float)Math.Clamp(s.Width, 0, 2);
    private readonly float _signL = s.InvertLeft ? -1 : 1, _signR = s.InvertRight ? -1 : 1;

    public override void Set(uint id, double normalized)
    {
        switch (id)
        {
            case 0: _gain = (float)Math.Pow(10, Range(normalized, -36, 12) / 20); break;
            case 1: _widthSetting = Range(normalized, 0, 2); break;
            case 2: _mono = normalized >= 0.5; break;
        }
        _width = _mono ? 0 : (float)_widthSetting;
    }

    public override void Process(float[] l, float[] r, int n)
    {
        for (int i = 0; i < n; i++)
        {
            float a = l[i] * _signL, b = r[i] * _signR;
            if (_widthNow != _width)
            {
                _widthNow += (_width - _widthNow) * Glide;
                if (Math.Abs(_width - _widthNow) < 1e-5f) _widthNow = _width;
            }
            float mid = (a + b) / 2, side = (a - b) / 2 * _widthNow;
            if (_gainNow != _gain)
            {
                _gainNow += (_gain - _gainNow) * Glide;
                if (Math.Abs(_gain - _gainNow) < 1e-5f) _gainNow = _gain;
            }
            l[i] = (mid + side) * _gainNow;
            r[i] = (mid - side) * _gainNow;
        }
    }
}

/// <summary>
/// Look-ahead peak limiter: the sound is delayed by the look-ahead, over which the gain comes down before a peak, and then
/// recovers (<see cref="LimiterGain"/>). Nothing passes the ceiling.
/// </summary>
internal sealed class LimiterProcessor : NativeProcessor
{
    private readonly int _rate, _ahead;
    private readonly LimiterGain _gains;
    private readonly float[] _dl, _dr;
    private float _ceiling;
    private double _release;
    private int _at;
    private float _lowest = 1;

    public LimiterProcessor(LimiterSettings s, int rate)
    {
        _rate = rate;
        _ceiling = (float)Math.Pow(10, s.CeilingDb / 20);
        _release = LimiterGain.Release(s.ReleaseMs, rate);
        _ahead = LimiterGain.Samples(s.LookaheadMs, rate);
        _gains = new(_ahead);
        _dl = new float[_ahead]; _dr = new float[_ahead];
    }

    public override void Set(uint id, double normalized)
    {
        if (id == 0) _ceiling = (float)Math.Pow(10, Range(normalized, -24, 0) / 20);
        else if (id == 1) _release = LimiterGain.Release(Range(normalized, 1, 1000), _rate);
    }

    public override void Reset()
    {
        Array.Clear(_dl); Array.Clear(_dr);
        _gains.Reset();
    }

    public override int Latency => _ahead;

    public override float TakeReductionDb()
    {
        float low = Interlocked.Exchange(ref _lowest, 1f);
        return low >= 1 ? 0 : (float)(-20 * Math.Log10(Math.Max(low, 1e-6f)));
    }

    public override void Process(float[] l, float[] r, int n)
    {
        float turned = 1;
        for (int i = 0; i < n; i++)
        {
            float gain = _gains.Next(LimiterGain.Need(Math.Max(Math.Abs(l[i]), Math.Abs(r[i])), _ceiling), _release);
            if (gain < turned) turned = gain;
            float outL = _dl[_at], outR = _dr[_at];
            _dl[_at] = l[i]; _dr[_at] = r[i];
            if (++_at == _ahead) _at = 0;
            l[i] = outL * gain;
            r[i] = outR * gain;
        }
        // The status reads and resets the lowest gain from its own thread: only ever lowered here, never written over a reset.
        LiveMixer.Lower(ref _lowest, turned);
    }
}
