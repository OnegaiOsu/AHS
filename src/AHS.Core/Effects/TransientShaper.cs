namespace HSAssist.Core.Effects;

/// <summary>
/// Transient shaper: turns the start of a hit up or down, and what follows it. It goes by how the level moves, in dB, not by how
/// high it is: a quiet hit is shaped as a loud one, also right after a loud one.
/// </summary>
public sealed class TransientShaper : StreamEffect
{
    public const int Attack = 0, Sustain = 1, Output = 2;

    internal static readonly NativeParameter[] Controls =
    [
        new(Attack, "Attack", -100, 100, "%") { Key = "attack" },
        new(Sustain, "Sustain", -100, 100, "%") { Key = "sustain" },
        new(Output, "Output", -24, 12, "dB") { Key = "outputDb" },
    ];

    /// <summary>What the controls do at 100 %, dB.</summary>
    private const double MostAttack = 15, MostSustain = 24;
    /// <summary>The most a level is taken to be above or below another, dB; so little above is only the sound's own unrest.</summary>
    private const double Most = 24, Least = 1.5;
    /// <summary>A rise of 6 dB begins a new hit.</summary>
    private const float NewHit = 2;

    // The sound's peaks, held over half a period of 40 Hz (a kick's own waves are no movement of its level) and then falling fast;
    // the same rising slowly, which leaves the start of a hit; and falling slowly, which leaves what follows it.
    private float _peak, _slow, _long;
    private int _held;
    private readonly int _hold;
    private readonly float _fall, _rise, _last;
    // The gain of each part, dB: at a hit's start it goes to its value in a third of a millisecond, after that in ten.
    private readonly double _fast, _calm;
    private double _start, _rest;
    private Slide _attack, _sustain, _output;

    internal TransientShaper(BuiltInEffect kind, int rate, double[] settings) : base(kind, rate, settings)
    {
        _hold = (int)(0.0125 * rate);
        _fall = (float)Math.Exp(-1 / (0.015 * rate));
        _rise = (float)(1 - Math.Exp(-1 / (0.02 * rate)));
        _last = (float)Math.Exp(-1 / (0.3 * rate));
        _fast = 1 - Math.Exp(-1 / (0.0003 * rate));
        _calm = 1 - Math.Exp(-1 / (0.01 * rate));
    }

    public override bool Neutral => Goal(Attack) == 0 && Goal(Sustain) == 0 && Goal(Output) == 0;
    protected override int Memory => Rate / 4;

    protected override bool Turn(bool at)
    {
        _attack.To(Now[Attack] / 100 * MostAttack / (Most - Least), at);
        _sustain.To(Now[Sustain] / 100 * MostSustain / Most, at);
        _output.To(Now[Output], at);
        return false;
    }

    protected override void Run(Span<float> left, Span<float> right)
    {
        for (int i = 0; i < left.Length; i++)
        {
            float x = Math.Max(Math.Abs(left[i]), Math.Abs(right[i]));
            bool higher = x >= _peak;
            if (higher) (_peak, _held) = (x, _hold);
            else if (_held > 0) _held--;
            else _peak = Math.Max(x, _peak * _fall);
            _slow = Math.Min(_peak, _slow + (_peak - _slow) * _rise);
            bool begins = _peak > NewHit * _slow;
            // A new hit starts from its own level, not from what a louder one before it left.
            _long = higher && begins ? _peak : Math.Max(_peak, _long * _last);
            double attack = _attack.Next(), sustain = _sustain.Next(), db = _output.Next();
            double rise = attack != 0 || begins && _rest > 0 ? Above(_peak, _slow) : 0;
            // The sound before was turned up: the hit that ends it is not, as far as it rises above it.
            if (begins && _rest > 0) _rest = Math.Min(_rest, Math.Max(0, sustain * Most - rise));
            Near(ref _start, attack * Math.Max(0, rise - Least), _fast);
            Near(ref _rest, sustain == 0 ? 0 : sustain * Above(_long, _peak), begins ? _fast : _calm);
            db += _start + _rest;
            if (db == 0) continue;
            float gain = (float)Math.Pow(10, db / 20);
            left[i] *= gain;
            right[i] *= gain;
        }
    }

    private static void Near(ref double gain, double to, double by)
    {
        gain += (to - gain) * by;
        if (Math.Abs(to - gain) < 1e-4) gain = to;
    }

    /// <summary>How far one level is above another, dB.</summary>
    private static double Above(float high, float low) => high <= low ? 0 : Math.Min(Most, 20 * Math.Log10(high / (low + 1e-12f)));

    protected override void Clear() => (_peak, _slow, _long, _held, _start, _rest) = (0, 0, 0, 0, 0, 0);
}
