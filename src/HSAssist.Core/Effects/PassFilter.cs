namespace HSAssist.Core.Effects;

/// <summary>Filter: a low, high or band pass of 12 dB an octave, with resonance. A band pass keeps its peak at 0 dB.</summary>
public sealed class PassFilter : StreamEffect
{
    public const int Type = 0, Cutoff = 1, Resonance = 2;
    private const double Flat = 0.70710678118654752, Sharpest = 12;

    internal static readonly NativeParameter[] Controls =
    [
        NativeParameter.Of(Type, "Type", "type", "Low pass", "Band pass", "High pass"),
        new(Cutoff, "Cutoff", 20, 20000, "Hz") { Key = "cutoffHz", Default = 4000, Log = true },
        new(Resonance, "Resonance", 0, 100, "%") { Key = "resonance", Default = 10 },
    ];

    private readonly double[] _left = new double[Step], _right = new double[Step];
    private StateVariable _filter;
    // How much of each type is heard: another one fades in.
    private readonly double[] _types = new double[3];
    private readonly double _fade;

    internal PassFilter(BuiltInEffect kind, int rate, double[] settings) : base(kind, rate, settings) => _fade = Step / (0.005 * rate);

    protected override int Memory => Rate / 5;

    private static Shape ShapeOf(double hz, double resonance, int rate, double low, double band, double high)
    {
        double k = 1 / (Flat * Math.Pow(Sharpest / Flat, resonance / 100));
        return new(Shape.Turn(hz, rate), k, high, band * k, low);
    }

    /// <summary>How much louder a tone comes out at these settings, dB.</summary>
    public static double GainDb(IReadOnlyList<double> settings, double hz, int rate)
    {
        int type = (int)settings[Type];
        return 20 * Math.Log10(Math.Max(1e-9, ShapeOf(settings[Cutoff], settings[Resonance], rate, type == 0 ? 1 : 0, type == 1 ? 1 : 0, type == 2 ? 1 : 0).Gain(hz, rate)));
    }

    protected override bool Turn(bool at)
    {
        bool fading = false;
        for (int i = 0; i < 3; i++)
        {
            double to = (int)Now[Type] == i ? 1 : 0;
            if (_types[i] == to) continue;
            _types[i] = at ? to : _types[i] + Math.Clamp(to - _types[i], -_fade, _fade);
            fading = !at;
        }
        _filter.Turn(ShapeOf(Now[Cutoff], Now[Resonance], Rate, _types[0], _types[1], _types[2]), at);
        return fading;
    }

    protected override void Run(Span<float> left, Span<float> right)
    {
        int n = left.Length;
        Span<double> l = _left.AsSpan(0, n), r = _right.AsSpan(0, n);
        for (int i = 0; i < n; i++) (l[i], r[i]) = (left[i], right[i]);
        _filter.Run(l, r);
        for (int i = 0; i < n; i++) (left[i], right[i]) = ((float)l[i], (float)r[i]);
    }

    protected override void Clear() => _filter.Clear();
}
