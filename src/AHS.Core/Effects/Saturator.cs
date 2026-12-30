namespace HSAssist.Core.Effects;

/// <summary>
/// Saturator: a gain into a curve that ends at full scale, rounded (soft) or with a corner (hard). It runs at four times the rate,
/// and each frame is the mean of the curve between two samples (Parker et al., "Reducing the Aliasing of Nonlinear Waveshaping Using
/// Continuous-Time Convolution", 2016): what the curve adds above the audible range does not fold down.
/// </summary>
public sealed class Saturator : StreamEffect
{
    public const int Drive = 0, Curve = 1, Mix = 2, Output = 3;

    internal static readonly NativeParameter[] Controls =
    [
        new(Drive, "Drive", 0, 36, "dB") { Key = "driveDb", Default = 6 },
        NativeParameter.Of(Curve, "Curve", "curve", "Soft", "Hard"),
        new(Mix, "Mix", 0, 100, "%") { Key = "mix", Default = 100 },
        new(Output, "Output", -24, 12, "dB") { Key = "outputDb", Default = -4 },
    ];

    private readonly Channel _left = new(), _right = new();
    private readonly double[] _in = new double[Step], _mix = new double[Step], _out = new double[Step];
    private readonly double _fade;
    private Slide _drive, _wet, _output;
    private double _hard;

    internal Saturator(BuiltInEffect kind, int rate, double[] settings) : base(kind, rate, settings) => _fade = Step / (0.005 * rate);

    public override int Latency => Oversampler.Latency;
    public override bool Neutral => Goal(Mix) == 0 && Goal(Output) == 0;
    protected override int Memory => Rate / 20;

    protected override bool Turn(bool at)
    {
        _drive.To(Math.Pow(10, Now[Drive] / 20), at);
        _wet.To(Now[Mix] / 100, at);
        _output.To(Math.Pow(10, Now[Output] / 20), at);
        double hard = Now[Curve];
        if (_hard == hard) return false;
        _hard = at ? hard : _hard + Math.Clamp(hard - _hard, -_fade, _fade);
        return !at;
    }

    protected override void Run(Span<float> left, Span<float> right)
    {
        int n = left.Length;
        for (int i = 0; i < n; i++) (_in[i], _mix[i], _out[i]) = (_drive.Next(), _wet.Next(), _output.Next());
        _left.Run(left, _in, _mix, _out, _hard);
        _right.Run(right, _in, _mix, _out, _hard);
    }

    protected override void Clear() { _left.Clear(); _right.Clear(); }

    private sealed class Channel
    {
        private readonly Oversampler _over = new();
        private readonly float[] _dry = new float[Oversampler.Latency], _four = new float[4];
        private int _at;
        private double _before;

        public void Run(Span<float> x, double[] drive, double[] mix, double[] output, double hard)
        {
            var four = _four.AsSpan();
            for (int i = 0; i < x.Length; i++)
            {
                _over.Up((float)(x[i] * drive[i]), four);
                for (int k = 0; k < 4; k++)
                {
                    double now = four[k];
                    double y = hard == 0 ? Soft(_before, now) : hard == 1 ? Hard(_before, now) : (1 - hard) * Soft(_before, now) + hard * Hard(_before, now);
                    _before = now;
                    four[k] = (float)y;
                }
                double wet = _over.Down(four), dry = _dry[_at];
                _dry[_at] = x[i];
                if (++_at == _dry.Length) _at = 0;
                x[i] = (float)((dry + (wet - dry) * mix[i]) * output[i]);
            }
        }

        /// <summary>The mean of x / √(1 + x²) from one sample to the next.</summary>
        private static double Soft(double a, double b) => (a + b) / (Math.Sqrt(1 + a * a) + Math.Sqrt(1 + b * b));

        /// <summary>The mean of x held in -1..1 from one sample to the next.</summary>
        private static double Hard(double a, double b)
        {
            if (Math.Abs(a) <= 1 && Math.Abs(b) <= 1) return (a + b) / 2;
            return Math.Abs(b - a) < 1e-6 ? Math.Clamp((a + b) / 2, -1, 1) : (Area(b) - Area(a)) / (b - a);
        }

        private static double Area(double x) => Math.Abs(x) <= 1 ? x * x / 2 : Math.Abs(x) - 0.5;

        public void Clear()
        {
            _over.Clear();
            Array.Clear(_dry);
            _before = 0;
        }
    }
}
