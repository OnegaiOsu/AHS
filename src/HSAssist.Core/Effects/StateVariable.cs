namespace HSAssist.Core.Effects;

/// <summary>
/// The shape of a second-order filter as a state-variable one runs it: where it turns (<paramref name="G"/>), how much it is damped
/// (<paramref name="K"/>), and how much of its high, band and low output it adds up.
/// </summary>
internal readonly record struct Shape(double G, double K, double High, double Band, double Low)
{
    /// <summary>Lets everything through as it is.</summary>
    public static readonly Shape None = new(1, 1, 1, 1, 1);

    public static double Turn(double hz, int rate) => Math.Tan(Math.PI * Math.Min(hz, 0.49 * rate) / rate);

    public static Shape HighPass(double hz, double q, int rate) => new(Turn(hz, rate), 1 / q, 1, 0, 0);

    /// <summary>
    /// The shape of an analog filter with its poles at <paramref name="hz"/>, without the squeeze towards half the rate that the usual
    /// formulas have. Its poles are the analog ones, and it is as loud at 0 Hz, at <paramref name="match"/> and at half the rate
    /// (Vicanek, "Matched Second Order Digital Filters", 2016).
    /// </summary>
    /// <param name="power">How loud the analog filter is at those three, squared.</param>
    /// <param name="inverse">The filter that takes this one back.</param>
    public static Shape Matched(double hz, double damping, double match, (double Bottom, double Match, double Top) power, int rate, bool inverse)
    {
        double w = 2 * Math.PI * hz / rate, e = Math.Exp(-damping * w);
        double a1 = -2 * e * (damping <= 1 ? Math.Cos(Math.Sqrt(1 - damping * damping) * w) : Math.Cosh(Math.Sqrt(damping * damping - 1) * w)), a2 = e * e;
        double p1 = Math.Pow(Math.Sin(Math.PI * match / rate), 2), p0 = 1 - p1, p2 = 4 * p0 * p1;
        double low = (1 + a1 + a2) * Math.Sqrt(power.Bottom), high = (1 - a1 + a2) * Math.Sqrt(power.Top);
        double there = power.Match * (Math.Pow(1 + a1 + a2, 2) * p0 + Math.Pow(1 - a1 + a2, 2) * p1 - 4 * a2 * p2);
        double b2 = (there - low * low * p0 - high * high * p1) / p2, half = (low + high) / 2;
        double top = (half + Math.Sqrt(Math.Max(0, half * half + b2))) / 2;
        double one = (low - high) / 2, two = -b2 / (4 * top);
        return inverse ? Of(1 / top, a1 / top, a2 / top, one / top, two / top) : Of(top, one, two, a1, a2);
    }

    /// <summary>(b0 + b1 z⁻¹ + b2 z⁻²) / (1 + a1 z⁻¹ + a2 z⁻²) as a state-variable filter.</summary>
    private static Shape Of(double b0, double b1, double b2, double a1, double a2)
    {
        double sum = 1 + a1 + a2, g = Math.Sqrt(sum / (1 - a1 + a2)), scale = 4 / sum;
        return new(g, g * scale * (1 - a2) / 2, (b0 - b1 + b2) * scale * g * g / 4, g * scale * (b0 - b2) / 2, (b0 + b1 + b2) * scale / 4);
    }

    /// <summary>How loud a tone comes out (1: as it went in).</summary>
    public double Gain(double hz, int rate)
    {
        double x = Math.Tan(Math.PI * Math.Min(hz, 0.4999 * rate) / rate) / G;
        return Math.Sqrt((Math.Pow(Low - High * x * x, 2) + Math.Pow(Band * x, 2)) / (Math.Pow(1 - x * x, 2) + Math.Pow(K * x, 2)));
    }
}

/// <summary>
/// A second-order filter for two channels as Zavalishin's trapezoidal state-variable filter: its state is the signal's own, so it
/// stays stable and quiet while its shape moves, however fast. From one step to the next every number in it goes straight to its new value.
/// </summary>
internal struct StateVariable
{
    private Slide _a1, _a2, _a3, _m0, _m1, _m2;
    private double _l1, _l2, _r1, _r2;

    /// <summary>Everything goes through as it is, and nothing moves.</summary>
    public bool Idle { get; private set; }

    public void Turn(in Shape s, bool at)
    {
        // One that lets everything through fades in or out as it is: only how much of it is heard moves.
        if (s != Shape.None)
        {
            double a1 = 1 / (1 + s.G * (s.G + s.K)), a2 = s.G * a1;
            _a1.To(a1, at || Idle); _a2.To(a2, at || Idle); _a3.To(s.G * a2, at || Idle);
        }
        _m0.To(s.High, at); _m1.To(s.Band - s.High * s.K, at); _m2.To(s.Low - s.High, at);
        bool idle = _m0 is { Still: true, Now: 1 } && _m1 is { Still: true, Now: 0 } && _m2 is { Still: true, Now: 0 };
        if (idle && !Idle) Clear();
        Idle = idle;
    }

    public void Clear() => _l1 = _l2 = _r1 = _r2 = 0;

    public void Run(Span<double> left, Span<double> right)
    {
        if (Idle) return;
        double l1 = _l1, l2 = _l2, r1 = _r1, r2 = _r2;
        for (int i = 0; i < left.Length; i++)
        {
            double a1 = _a1.Next(), a2 = _a2.Next(), a3 = _a3.Next(), m0 = _m0.Next(), m1 = _m1.Next(), m2 = _m2.Next();
            double x = left[i], v3 = x - l2, v1 = a1 * l1 + a2 * v3, v2 = l2 + a2 * l1 + a3 * v3;
            l1 = 2 * v1 - l1; l2 = 2 * v2 - l2;
            left[i] = m0 * x + m1 * v1 + m2 * v2;
            x = right[i]; v3 = x - r2; v1 = a1 * r1 + a2 * v3; v2 = r2 + a2 * r1 + a3 * v3;
            r1 = 2 * v1 - r1; r2 = 2 * v2 - r2;
            right[i] = m0 * x + m1 * v1 + m2 * v2;
        }
        (_l1, _l2, _r1, _r2) = (l1, l2, r1, r2);
    }
}
