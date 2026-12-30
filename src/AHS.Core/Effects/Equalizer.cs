namespace HSAssist.Core.Effects;

/// <summary>EQ: a low cut (12 dB an octave), a low shelf, a bell and a high shelf. The bell and the high shelf keep their shape up to the top.</summary>
public sealed class Equalizer : StreamEffect
{
    public const int LowCut = 0, LowGain = 1, LowHz = 2, MidGain = 3, MidHz = 4, MidWidth = 5, HighGain = 6, HighHz = 7;
    private const double Flat = 0.70710678118654752;

    internal static readonly NativeParameter[] Controls =
    [
        new(LowCut, "Low cut", 10, 2000, "Hz") { Key = "lowCutHz", Default = 10, Log = true, Off = 10 },
        new(LowGain, "Low gain", -15, 15, "dB") { Key = "lowDb" },
        new(LowHz, "Low frequency", 30, 600, "Hz") { Key = "lowHz", Default = 100, Log = true },
        new(MidGain, "Mid gain", -15, 15, "dB") { Key = "midDb" },
        new(MidHz, "Mid frequency", 100, 12000, "Hz") { Key = "midHz", Default = 1000, Log = true },
        new(MidWidth, "Mid width", 0.2, 4, "oct") { Key = "midWidth", Default = 1.5, Log = true },
        new(HighGain, "High gain", -15, 15, "dB") { Key = "highDb" },
        new(HighHz, "High frequency", 1000, 16000, "Hz") { Key = "highHz", Default = 8000, Log = true },
    ];

    private readonly double[] _left = new double[Step], _right = new double[Step];
    private StateVariable _cut, _low, _mid, _high;

    internal Equalizer(BuiltInEffect kind, int rate, double[] settings) : base(kind, rate, settings) { }

    public override bool Neutral => Goal(LowCut) <= Controls[LowCut].Min && Goal(LowGain) == 0 && Goal(MidGain) == 0 && Goal(HighGain) == 0;
    protected override int Memory => Rate / 5;

    /// <summary>The four filters at these settings.</summary>
    internal static (Shape Cut, Shape Low, Shape Mid, Shape High) Shapes(IReadOnlyList<double> x, int rate) =>
        (x[LowCut] <= Controls[LowCut].Min ? Shape.None : Shape.HighPass(x[LowCut], Flat, rate),
         Shelf(x[LowGain], x[LowHz], rate, high: false), Bell(x[MidGain], x[MidHz], x[MidWidth], rate), Shelf(x[HighGain], x[HighHz], rate, high: true));

    /// <summary>A gain for one side of the spectrum, half of it at <paramref name="hz"/>, as steep as a second-order one is without a bump.</summary>
    private static Shape Shelf(double db, double hz, int rate, bool high)
    {
        if (db == 0) return Shape.None;
        // A cut is the boost turned round.
        double a = Math.Pow(10, Math.Abs(db) / 40), root = Math.Sqrt(a);
        double Power(double f)
        {
            double x = f / hz, side = Math.Pow(root / Flat * x, 2);
            return high ? a * a * (Math.Pow(1 - a * x * x, 2) + side) / (Math.Pow(a - x * x, 2) + side)
                        : a * a * (Math.Pow(a - x * x, 2) + side) / (Math.Pow(1 - a * x * x, 2) + side);
        }
        double match = Math.Min(hz, 0.2 * rate);
        return Shape.Matched(high ? hz * root : hz / root, 1 / (2 * Flat), match, (Power(0), Power(match), Power(rate / 2.0)), rate, inverse: db < 0);
    }

    /// <summary>A gain around a frequency; <paramref name="octaves"/> wide where half of it (in dB) is left.</summary>
    private static Shape Bell(double db, double hz, double octaves, int rate)
    {
        if (db == 0) return Shape.None;
        double a = Math.Pow(10, Math.Abs(db) / 40), q = 1 / (2 * Math.Sinh(Math.Log(2) / 2 * octaves));
        double Power(double f)
        {
            double x = f / hz, away = Math.Pow(1 - x * x, 2);
            return (away + Math.Pow(a / q * x, 2)) / (away + Math.Pow(x / (a * q), 2));
        }
        return Shape.Matched(hz, 1 / (2 * a * q), hz, (1, Power(hz), Power(rate / 2.0)), rate, inverse: db < 0);
    }

    /// <summary>How much louder a tone comes out at these settings, dB.</summary>
    public static double GainDb(IReadOnlyList<double> settings, double hz, int rate)
    {
        var (cut, low, mid, high) = Shapes(settings, rate);
        return 20 * Math.Log10(Math.Max(1e-9, cut.Gain(hz, rate) * low.Gain(hz, rate) * mid.Gain(hz, rate) * high.Gain(hz, rate)));
    }

    protected override bool Turn(bool at)
    {
        var (cut, low, mid, high) = Shapes(Now, Rate);
        _cut.Turn(cut, at); _low.Turn(low, at); _mid.Turn(mid, at); _high.Turn(high, at);
        return false;
    }

    protected override void Run(Span<float> left, Span<float> right)
    {
        if (_cut.Idle && _low.Idle && _mid.Idle && _high.Idle) return;
        int n = left.Length;
        Span<double> l = _left.AsSpan(0, n), r = _right.AsSpan(0, n);
        for (int i = 0; i < n; i++) (l[i], r[i]) = (left[i], right[i]);
        _cut.Run(l, r); _low.Run(l, r); _mid.Run(l, r); _high.Run(l, r);
        for (int i = 0; i < n; i++) (left[i], right[i]) = ((float)l[i], (float)r[i]);
    }

    protected override void Clear() { _cut.Clear(); _low.Clear(); _mid.Clear(); _high.Clear(); }
}
