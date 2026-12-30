using System.Text.Json;
using HSAssist.Core.Effects;

namespace HSAssist.PluginHost.Live;

/// <summary>
/// The built-in devices for live playback, streaming in place on a lane's buffers. The effects are the export's own code
/// (<see cref="BuiltInEffect"/>). Utility and Limiter match the export's (HSAssist.Osu.Effects): the same settings JSON and the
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
    /// An automated parameter (0..1 over the range of HSAssist.Osu NativeDevices.Parameters:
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
/// Look-ahead peak limiter: the sound is delayed by the look-ahead, the gain is the lowest any peak in
/// that window needs, and it rises back no faster than the release. Nothing passes the ceiling.
/// </summary>
internal sealed class LimiterProcessor : NativeProcessor
{
    private float _ceiling, _release;
    private readonly int _rate;

    public override void Set(uint id, double normalized)
    {
        if (id == 0) _ceiling = (float)Math.Pow(10, Range(normalized, -24, 0) / 20);
        else if (id == 1) _release = 1f / Math.Max(1, (float)(Range(normalized, 1, 1000) / 1000 * _rate));
    }
    private readonly int _ahead;
    private readonly float[] _dl, _dr;
    // The gain each sample in the window needs, as a queue that only holds candidates for the lowest: rising values
    // with the sample they came from, so the lowest is always the first (scanning the window for every sample cost
    // hundreds of steps each at a long look-ahead).
    private readonly float[] _need;
    private readonly long[] _needOf;
    private int _head, _count, _at;
    private long _sample;
    private float _gain = 1;
    private float _lowest = 1;

    public LimiterProcessor(LimiterSettings s, int rate)
    {
        _rate = rate;
        _ceiling = (float)Math.Pow(10, s.CeilingDb / 20);
        _ahead = Math.Max(1, (int)(s.LookaheadMs / 1000 * rate));
        _release = 1f / Math.Max(1, (float)(s.ReleaseMs / 1000 * rate));
        // The needs cover the delayed sample going out as well as the look-ahead coming in: one more.
        _dl = new float[_ahead]; _dr = new float[_ahead]; _need = new float[_ahead + 1]; _needOf = new long[_ahead + 1];
    }

    public override void Reset()
    {
        Array.Clear(_dl); Array.Clear(_dr);
        _head = _count = 0;
        _gain = 1;
    }

    public override int Latency => _ahead;

    public override float TakeReductionDb()
    {
        float low = Interlocked.Exchange(ref _lowest, 1f);
        return low >= 1 ? 0 : (float)(-20 * Math.Log10(Math.Max(low, 1e-6f)));
    }

    public override void Process(float[] l, float[] r, int n)
    {
        int window = _need.Length;
        float turned = 1;
        for (int i = 0; i < n; i++)
        {
            float peak = Math.Max(Math.Abs(l[i]), Math.Abs(r[i]));
            float need = peak > _ceiling ? _ceiling / peak : 1;
            // Out goes what left the window, then every waiting value that this one is not above.
            if (_count > 0 && _needOf[_head] <= _sample - window) { if (++_head == window) _head = 0; _count--; }
            while (_count > 0)
            {
                int back = _head + _count - 1;
                if (back >= window) back -= window;
                if (_need[back] < need) break;
                _count--;
            }
            int put = _head + _count;
            if (put >= window) put -= window;
            _need[put] = need; _needOf[put] = _sample++;
            _count++;
            float lowest = _need[_head];
            _gain = lowest < _gain ? lowest : Math.Min(lowest, _gain + _release);
            if (_gain < turned) turned = _gain;
            float outL = _dl[_at], outR = _dr[_at];
            _dl[_at] = l[i]; _dr[_at] = r[i];
            if (++_at == _ahead) _at = 0;
            l[i] = outL * _gain;
            r[i] = outR * _gain;
        }
        // The status reads and resets the lowest gain from its own thread: only ever lowered here, never written over a reset.
        LiveMixer.Lower(ref _lowest, turned);
    }
}
