using System.Numerics;

namespace HSAssist.Core.Effects;

/// <summary>
/// One channel at four times its rate and back, for what makes new tones above half the rate: they are filtered away instead of
/// folding down. Flat to about 18 kHz and linear in phase; the sound comes back <see cref="Latency"/> frames later.
/// </summary>
internal sealed class Oversampler
{
    /// <summary>Of the way up and back together, frames.</summary>
    public const int Latency = 37;

    // Two filters that halve or double a rate, each centred on its tap 31 or 11: every second tap but that one is 0. The steep one works between
    // the rate and twice it, where little room is left; the short one above.
    private const int Middle1 = 31, Middle2 = 11;
    private static readonly float[] Steep = HalfBand(Middle1), Short = HalfBand(Middle2);

    private readonly Line _up1 = new(Steep.Length), _up2 = new(Short.Length);
    private readonly Line _even2 = new(Short.Length), _odd2 = new(Short.Length), _even1 = new(Steep.Length), _odd1 = new(Steep.Length);
    private float _late;

    /// <summary>The next frame as four.</summary>
    public void Up(float x, Span<float> four)
    {
        _up1.Push(x);
        _up2.Push(2 * _up1.Dot(Steep));
        (four[0], four[1]) = (2 * _up2.Dot(Short), _up2[Middle2 / 2]);
        _up2.Push(_up1[Middle1 / 2]);
        (four[2], four[3]) = (2 * _up2.Dot(Short), _up2[Middle2 / 2]);
    }

    /// <summary>The next four frames as one.</summary>
    public float Down(ReadOnlySpan<float> four)
    {
        float first = Halve(four[0], four[1]), second = Halve(four[2], four[3]);
        // One frame of the double rate late, so that the way up and back is a whole number of frames.
        _even1.Push(_late);
        float y = _even1.Dot(Steep) + 0.5f * _odd1[Middle1 / 2];
        _odd1.Push(first);
        _late = second;
        return y;
    }

    private float Halve(float even, float odd)
    {
        _even2.Push(even);
        float y = _even2.Dot(Short) + 0.5f * _odd2[Middle2 / 2];
        _odd2.Push(odd);
        return y;
    }

    public void Clear()
    {
        _up1.Clear(); _up2.Clear(); _even2.Clear(); _odd2.Clear(); _even1.Clear(); _odd1.Clear();
        _late = 0;
    }

    /// <summary>The taps that are not 0, without the middle one (a half): a windowed sinc with about 80 dB of rejection, exactly 1 at 0 Hz.</summary>
    private static float[] HalfBand(int middle)
    {
        const double beta = 7.5;
        double[] taps = [.. Enumerable.Range(0, middle + 1).Select(j =>
        {
            int away = 2 * j - middle;
            double x = away / (middle + 1.0);
            return Math.Sin(Math.PI * away / 2) / (Math.PI * away) * Bessel(beta * Math.Sqrt(1 - x * x)) / Bessel(beta);
        })];
        double sum = taps.Sum() * 2;
        return [.. taps.Select(x => (float)(x / sum))];
    }

    private static double Bessel(double x)
    {
        double sum = 1, term = 1;
        for (int k = 1; k < 40; k++) sum += term *= x / 2 / k * (x / 2 / k);
        return sum;
    }

    /// <summary>The last frames, the newest first, always in one piece: each is written twice, a length apart.</summary>
    private sealed class Line(int length)
    {
        private readonly float[] _x = new float[2 * length];
        private int _at;

        public void Push(float x)
        {
            _at = _at == 0 ? length - 1 : _at - 1;
            _x[_at] = _x[_at + length] = x;
        }

        public float this[int back] => _x[_at + back];

        public float Dot(float[] taps)
        {
            var x = _x.AsSpan(_at, taps.Length);
            var sum = Vector<float>.Zero;
            int i = 0;
            for (; i <= taps.Length - Vector<float>.Count; i += Vector<float>.Count) sum += new Vector<float>(taps, i) * new Vector<float>(x[i..]);
            float all = Vector.Sum(sum);
            for (; i < taps.Length; i++) all += taps[i] * x[i];
            return all;
        }

        public void Clear() => Array.Clear(_x);
    }
}
