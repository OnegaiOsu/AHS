namespace AHS.Core.Effects;

/// <summary>
/// How far a look-ahead limiter turns the sound down, sample by sample: every limiter of the app, in playback and in the export.
/// The gain is down to what a peak needs when the peak comes, having got there in even steps over the look-ahead, and then
/// recovers by the same share each moment, however far down it was. It answers for the sample <see cref="Ahead"/> before the one it
/// is given; before the first one there was silence. Nothing is allocated once it is made: it runs in the audio callback.
/// </summary>
public sealed class LimiterGain
{
    // The needs of the look-ahead that may still be the lowest: rising values with the sample they are of, the lowest first.
    private readonly float[] _need;
    private readonly long[] _needOf;
    private int _head, _count;
    private long _sample;
    // The lowest need of each of the last windows: their average is a ramp that is all the way down when the peak comes.
    private readonly float[] _lowest;
    private int _at, _under;
    private double _sum, _gain;

    // So that rounding never leaves a peak above the ceiling.
    private const double JustUnder = 1 - 2.4e-7;

    /// <param name="ahead">The look-ahead, samples.</param>
    public LimiterGain(int ahead)
    {
        Ahead = Math.Max(1, ahead);
        (_need, _needOf, _lowest) = (new float[Ahead + 1], new long[Ahead + 1], new float[Ahead + 1]);
        Reset();
    }

    public int Ahead { get; }

    /// <summary>A look-ahead in samples.</summary>
    public static int Samples(double ms, int rate) => Math.Max(1, (int)(ms / 1000 * rate));

    /// <summary>The share of what is missing to full level that comes back with each sample: all but a twentieth is back after this time.</summary>
    public static double Release(double ms, int rate) => 1 - Math.Exp(-3 / Math.Max(1, ms / 1000 * rate));

    /// <summary>The gain a peak needs to stay under a ceiling (1: none).</summary>
    public static float Need(float peak, float ceiling) => peak > ceiling ? ceiling / peak : 1;

    /// <summary>Forgets what came before.</summary>
    public void Reset()
    {
        (_head, _count, _at, _under) = (0, 0, 0, 0);
        Array.Fill(_lowest, 1f);
        (_sum, _gain) = (_lowest.Length, 1);
    }

    /// <summary>Takes the gain the newest sample needs and returns the one for the sample <see cref="Ahead"/> before it. 1 is exact: that sample stays as it is.</summary>
    public float Next(float need, double release)
    {
        int window = _need.Length;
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

        float lowest = _need[_head], gone = _lowest[_at];
        _lowest[_at] = lowest;
        if (++_at == window) _at = 0;
        if (gone < 1) _under--;
        if (lowest < 1) _under++;
        // Counted anew when nothing is held: rounding does not add up over hours.
        _sum = _under == 0 ? window : _sum + lowest - gone;

        _gain = Math.Min(_sum / window, _gain + (1 - _gain) * release);
        if (_under == 0 && _gain > 1 - 1e-5) _gain = 1;
        return _gain >= 1 ? 1 : (float)(_gain * JustUnder);
    }
}
