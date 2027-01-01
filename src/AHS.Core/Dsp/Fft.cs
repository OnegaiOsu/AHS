using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;

namespace AHS.Core.Dsp;

/// <summary>
/// In-place iterative radix-2 complex FFT in double precision.
/// Plans (twiddles and bit-reversal tables) are cached per size and are thread-safe to share.
/// </summary>
public sealed class Fft
{
    private static readonly ConcurrentDictionary<int, Fft> Plans = new();

    private readonly int[] _bitReverse;
    // The twiddles of each stage one after the other: those of the stage with butterflies `half` wide begin at `half`.
    private readonly double[] _cos;
    private readonly double[] _sin;

    private Fft(int size)
    {
        Size = size;
        int bits = BitOperations.Log2((uint)size);
        _bitReverse = new int[size];
        for (int i = 0; i < size; i++)
        {
            int r = 0;
            for (int b = 0; b < bits; b++)
                r |= ((i >> b) & 1) << (bits - 1 - b);
            _bitReverse[i] = r;
        }
        _cos = new double[size];
        _sin = new double[size];
        for (int half = 1; half < size; half <<= 1)
            for (int k = 0; k < half; k++)
            {
                double angle = -2 * Math.PI * (k * (size / (half * 2))) / size;
                _cos[half + k] = Math.Cos(angle);
                _sin[half + k] = Math.Sin(angle);
            }
    }

    public int Size { get; }

    public static Fft ForSize(int size)
    {
        if (size < 2 || (size & (size - 1)) != 0)
            throw new ArgumentException($"FFT size must be a power of two, got {size}.", nameof(size));
        return Plans.GetOrAdd(size, s => new Fft(s));
    }

    /// <summary>Forward transform, X[k] = sum x[n] e^{-2 pi i k n / N}, no scaling.</summary>
    public void Forward(Span<double> re, Span<double> im) => Transform(re, im, inverse: false);

    /// <summary>Inverse transform including the 1/N scaling, so Inverse(Forward(x)) == x.</summary>
    public void Inverse(Span<double> re, Span<double> im)
    {
        Transform(re, im, inverse: true);
        double scale = 1.0 / Size;
        for (int i = 0; i < Size; i++)
        {
            re[i] *= scale;
            im[i] *= scale;
        }
    }

    private void Transform(Span<double> re, Span<double> im, bool inverse)
    {
        if (re.Length != Size || im.Length != Size)
            throw new ArgumentException("Buffer length does not match the FFT size.");

        for (int i = 0; i < Size; i++)
        {
            int j = _bitReverse[i];
            if (j > i)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        double sign = inverse ? -1 : 1;
        var signs = new Vector<double>(sign);
        int wide = Vector<double>.Count;
        ref double r = ref MemoryMarshal.GetReference(re), m = ref MemoryMarshal.GetReference(im);
        for (int half = 1; half < Size; half <<= 1)
        {
            ref double cos = ref _cos[half], sin = ref _sin[half];
            for (int start = 0; start < Size; start += half * 2)
            {
                // Several butterflies at once, each worked out as below: the results are the same to the last bit.
                int k = 0;
                for (; k + wide <= half; k += wide)
                {
                    nuint at = (nuint)k, a = (nuint)(start + k), b = a + (nuint)half;
                    var wr = Vector.LoadUnsafe(ref cos, at);
                    var wi = signs * Vector.LoadUnsafe(ref sin, at);
                    var reB = Vector.LoadUnsafe(ref r, b);
                    var imB = Vector.LoadUnsafe(ref m, b);
                    var reA = Vector.LoadUnsafe(ref r, a);
                    var imA = Vector.LoadUnsafe(ref m, a);
                    var tr = reB * wr - imB * wi;
                    var ti = reB * wi + imB * wr;
                    (reA - tr).StoreUnsafe(ref r, b);
                    (imA - ti).StoreUnsafe(ref m, b);
                    (reA + tr).StoreUnsafe(ref r, a);
                    (imA + ti).StoreUnsafe(ref m, a);
                }
                for (; k < half; k++)
                {
                    double wr = _cos[half + k];
                    double wi = sign * _sin[half + k];
                    int a = start + k, b = a + half;
                    double tr = re[b] * wr - im[b] * wi;
                    double ti = re[b] * wi + im[b] * wr;
                    re[b] = re[a] - tr;
                    im[b] = im[a] - ti;
                    re[a] += tr;
                    im[a] += ti;
                }
            }
        }
    }
}
