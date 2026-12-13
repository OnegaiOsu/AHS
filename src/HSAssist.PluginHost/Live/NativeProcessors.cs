using System.Text.Json;

namespace HSAssist.PluginHost.Live;

/// <summary>
/// The built-in devices (Utility, Limiter) for live playback, streaming in place on a lane's buffers.
/// They match the export's (HSAssist.Osu.Effects): the same settings JSON and the same arithmetic;
/// the limiter looks ahead by delaying the sound, so it reports that delay as its latency.
/// </summary>
internal abstract class NativeProcessor
{
    public virtual int Latency => 0;
    public abstract void Process(float[] l, float[] r, int n);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static NativeProcessor? Create(string path, string state, int rate) => path switch
    {
        "native:utility" => new UtilityProcessor(Parse(state, new UtilitySettings())),
        "native:limiter" => new LimiterProcessor(Parse(state, new LimiterSettings()), rate),
        _ => null,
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

internal sealed class UtilityProcessor(NativeProcessor.UtilitySettings s) : NativeProcessor
{
    private readonly float _gain = (float)Math.Pow(10, s.GainDb / 20);
    private readonly float _width = s.Mono ? 0 : (float)Math.Clamp(s.Width, 0, 2);
    private readonly float _signL = s.InvertLeft ? -1 : 1, _signR = s.InvertRight ? -1 : 1;

    public override void Process(float[] l, float[] r, int n)
    {
        for (int i = 0; i < n; i++)
        {
            float a = l[i] * _signL, b = r[i] * _signR;
            float mid = (a + b) / 2, side = (a - b) / 2 * _width;
            l[i] = (mid + side) * _gain;
            r[i] = (mid - side) * _gain;
        }
    }
}

/// <summary>
/// Look-ahead peak limiter: the sound is delayed by the look-ahead, the gain is the lowest any peak in
/// that window needs, and it rises back no faster than the release. Nothing passes the ceiling.
/// </summary>
internal sealed class LimiterProcessor : NativeProcessor
{
    private readonly float _ceiling, _release;
    private readonly int _ahead;
    private readonly float[] _dl, _dr, _need;
    private int _at, _needAt;
    private float _gain = 1;

    public LimiterProcessor(LimiterSettings s, int rate)
    {
        _ceiling = (float)Math.Pow(10, s.CeilingDb / 20);
        _ahead = Math.Max(1, (int)(s.LookaheadMs / 1000 * rate));
        _release = 1f / Math.Max(1, (float)(s.ReleaseMs / 1000 * rate));
        // The needs cover the delayed sample going out as well as the look-ahead coming in: one more.
        _dl = new float[_ahead]; _dr = new float[_ahead]; _need = new float[_ahead + 1];
        Array.Fill(_need, 1f);
    }

    public override int Latency => _ahead;

    public override void Process(float[] l, float[] r, int n)
    {
        for (int i = 0; i < n; i++)
        {
            float peak = Math.Max(Math.Abs(l[i]), Math.Abs(r[i]));
            _need[_needAt] = peak > _ceiling ? _ceiling / peak : 1;
            _needAt = (_needAt + 1) % _need.Length;
            float lowest = 1;
            for (int k = 0; k < _need.Length; k++) lowest = Math.Min(lowest, _need[k]);
            _gain = lowest < _gain ? lowest : Math.Min(lowest, _gain + _release);
            float outL = _dl[_at], outR = _dr[_at];
            _dl[_at] = l[i]; _dr[_at] = r[i];
            _at = (_at + 1) % _ahead;
            l[i] = outL * _gain;
            r[i] = outR * _gain;
        }
    }
}
