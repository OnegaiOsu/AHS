namespace HSAssist.Core.Effects;

/// <summary>
/// Bitcrusher: rounds the sound to fewer steps and holds each value for longer. The tones this folds down are what it is for, so
/// nothing is filtered. A sound after silence is always held from its first frame on: every hit comes out the same.
/// </summary>
public sealed class Bitcrusher : StreamEffect
{
    public const int Bits = 0, SampleRate = 1, Mix = 2;

    internal static readonly NativeParameter[] Controls =
    [
        new(Bits, "Bits", 1, 16, "bit") { Key = "bits", Default = 8 },
        new(SampleRate, "Sample rate", 500, 48000, "Hz") { Key = "rateHz", Default = 12000, Log = true, Off = 48000 },
        new(Mix, "Mix", 0, 100, "%") { Key = "mix", Default = 100 },
    ];

    private double _at = 1, _by = 1, _step;
    private float _left, _right;
    private Slide _mix;

    internal Bitcrusher(BuiltInEffect kind, int rate, double[] settings) : base(kind, rate, settings) { }

    public override bool Neutral => Goal(Mix) == 0;
    protected override int Memory => Rate / 10;

    protected override bool Turn(bool at)
    {
        _step = Math.Pow(2, 1 - Now[Bits]);
        _by = Now[SampleRate] >= Controls[SampleRate].Max ? 1 : Math.Min(1, Now[SampleRate] / Rate);
        _mix.To(Now[Mix] / 100, at);
        return false;
    }

    protected override void Run(Span<float> left, Span<float> right)
    {
        for (int i = 0; i < left.Length; i++)
        {
            float l = left[i], r = right[i];
            // Six sixths are a little less than 1 to a computer.
            if (_at >= 1 - 1e-9)
            {
                _at -= 1;
                _left = (float)(Math.Round(l / _step) * _step);
                _right = (float)(Math.Round(r / _step) * _step);
            }
            _at += _by;
            float mix = (float)_mix.Next();
            left[i] = l * (1 - mix) + _left * mix;
            right[i] = r * (1 - mix) + _right * mix;
        }
    }

    protected override void Clear() => (_at, _left, _right) = (1, 0, 0);
}
