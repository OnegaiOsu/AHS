using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace HSAssist.Core.Effects;

/// <summary>
/// Short reverb: sixteen delays that feed each other (a feedback delay network, Jot 1991) behind three stages that break a hit up into
/// thousands of echoes first, so that no single one and no pitch stands out. Left and right come out of it unlike each other but never
/// against each other: the tail is wide, and whole in mono. The dry sound stays as loud as it was up to 50 % mix.
/// </summary>
public sealed class Reverb : StreamEffect
{
    public const int Size = 0, Decay = 1, Damping = 2, PreDelay = 3, Mix = 4;

    internal static readonly NativeParameter[] Controls =
    [
        new(Size, "Size", 0, 100, "%") { Key = "size", Default = 40 },
        new(Decay, "Decay", 100, 2000, "ms") { Key = "decayMs", Default = 600, Log = true },
        new(Damping, "Damping", 0, 100, "%") { Key = "damping", Default = 40 },
        new(PreDelay, "Pre-delay", 0, 100, "ms") { Key = "preDelayMs" },
        new(Mix, "Mix", 0, 100, "%") { Key = "mix", Default = 20 },
    ];

    /// <summary>How long a tail takes to be so many dB down, seconds.</summary>
    internal static double Rings(double[] settings, double db) => settings[Mix] <= 0 ? 0 : (settings[PreDelay] + settings[Decay] * db / 60) / 1000;

    private const int Lines = 16, Stages = 3;
    /// <summary>The smallest room's delays against the largest's.</summary>
    private const double Smallest = 0.35;
    /// <summary>The largest room's delays, ms. These and the echoes below were searched for: no tone of the tail stands out more than in noise.</summary>
    private static readonly double[] LineMs = [24.0, 25.8, 37.6, 39.7, 47.8, 64.6, 80.7, 80.0, 22.4, 28.8, 33.7, 39.0, 52.7, 61.0, 71.1, 99.0];
    /// <summary>How far each stage spreads a hit in the largest room, ms, and where in that its sixteen echoes are.</summary>
    private static readonly double[] StageMs = [7.3, 15.1, 27.7];
    private static readonly double[][] Echoes =
    [
        [0.61, 0.86, 0.93, 0.13, 0.35, 0.70, 0.67, 0.95, 0.54, 0.46, 0.24, 0.10, 0.25, 0.01, 0.40, 0.81],
        [0.36, 0.30, 0.74, 0.01, 0.81, 0.83, 0.89, 0.67, 0.41, 0.13, 0.10, 0.58, 1.00, 0.20, 0.52, 0.47],
        [0.61, 0.95, 0.50, 0.13, 0.51, 0.92, 0.72, 0.65, 0.39, 0.78, 0.08, 0.36, 0.87, 0.22, 0.30, 0.04],
    ];
    /// <summary>How loud the stages' own echoes are against the lines': the reverb then dies away evenly from its first moment.</summary>
    private const double First = 0.6;
    /// <summary>What is turned over between the stages (bits), so that they do not undo each other.</summary>
    private static readonly int[] Flips = [0b1001_1010_0110_1100, 0b0101_1100_1010_0011, 0b1100_0101_1001_0110];

    // Rings of sixteen samples side by side: one for each stage, the lines' last. The pre-delay's holds two.
    private readonly float[][] _rings;
    private readonly float[] _wait;
    private readonly int _mask;
    private int _at;
    /// <summary>Frames since it began to sound: what is older in the rings is from before, and nothing now.</summary>
    private int _age;
    private readonly int _longest;
    /// <summary>The delays in frames, sixteen for each stage and the lines, the pre-delay's last; and those they fade out from.</summary>
    private int[] _to = new int[(Stages + 1) * Lines + 1], _from = new int[(Stages + 1) * Lines + 1];
    private readonly float _fadeBy;
    private float _fade = 1;
    private double _size = -1, _preDelay = -1;

    // Each line's gain and damping filter, on their way to new ones.
    private readonly float[] _gain = new float[Lines], _pole = new float[Lines], _gainBy = new float[Lines], _poleBy = new float[Lines], _low = new float[Lines];
    private readonly double[] _gainTo = new double[Lines], _poleTo = new double[Lines];
    private bool _still;
    private Slide _dry, _wet, _first;
    private float _cutL, _cutR;
    private readonly float _cut;

    internal Reverb(BuiltInEffect kind, int rate, double[] settings) : base(kind, rate, settings)
    {
        _longest = (int)(0.101 * rate) + 2;
        int length = 1;
        while (length <= _longest) length *= 2;
        _mask = length - 1;
        _rings = [.. Enumerable.Range(0, Stages + 1).Select(_ => new float[length * Lines])];
        _wait = new float[length * 2];
        _fadeBy = (float)(1 / (0.03 * rate));
        _cut = (float)(1 - Math.Exp(-2 * Math.PI * 60 / rate));
    }

    public override bool Neutral => Goal(Mix) == 0;
    protected override int Memory => (int)(0.4 * Rate);

    protected override bool Turn(bool at)
    {
        if (at) (_age, _fade) = (0, 1);
        bool waits = Now[Size] != _size || Now[PreDelay] != _preDelay;
        if (waits && _fade >= 1)
        {
            // Another room fades in over this one: delays that slide would bend its pitch.
            (_size, _preDelay) = (Now[Size], Now[PreDelay]);
            (_from, _to) = (_to, _from);
            Place();
            _fade = at ? 1 : 0;
            waits = false;
        }
        double seconds = Now[Decay] / 1000, mean = 0;
        // Air and walls take the highs out sooner: as much sooner in every line and at every decay.
        double corner = 20000 * Math.Pow(0.05, Now[Damping] / 100);
        for (int i = 0; i < Lines; i++)
        {
            double delay = _to[Stages * Lines + i] / (double)Rate;
            mean += delay / Lines;
            Aim(_gain, _gainBy, _gainTo, i, Math.Pow(10, -3 * delay / seconds), at);
            Aim(_pole, _poleBy, _poleTo, i, Math.Exp(-2 * Math.PI * corner * Math.Sqrt(seconds * 0.05 / delay) / Rate), at);
        }
        _still = !_gainBy.AsSpan().ContainsAnyExcept(0) && !_poleBy.AsSpan().ContainsAnyExcept(0);
        double mix = Now[Mix] / 100;
        // However long it rings, the reverb has the energy of the sound that goes in.
        double first = First * Math.Pow(10, -3 * StageMs.Sum() / 2000 * Scale / seconds), again = Math.Pow(10, -6 * mean / seconds);
        double level = 1 / Math.Sqrt(2 * (first * first + again / (1 - again)));
        _first.To(first, at);
        _dry.To(Math.Min(1, 2 - 2 * mix), at);
        _wet.To(Math.Min(1, 2 * mix) * level, at);
        // Another room has other gains: they stand still from the next step on.
        return waits || !_still;
    }

    private static void Aim(float[] now, float[] by, double[] goal, int i, double to, bool at)
    {
        now[i] = (float)(at ? to : goal[i]);
        by[i] = at ? 0 : (float)((to - goal[i]) / Step);
        goal[i] = to;
    }

    private double Scale => Smallest + (1 - Smallest) * _size / 100;

    private void Place()
    {
        double scale = Scale;
        int Frames(double ms) => Math.Clamp((int)Math.Round(ms / 1000 * Rate), 1, _longest);
        for (int s = 0; s < Stages; s++) for (int i = 0; i < Lines; i++) _to[s * Lines + i] = Frames(StageMs[s] * scale * Echoes[s][i]);
        for (int i = 0; i < Lines; i++) _to[Stages * Lines + i] = Frames(LineMs[i] * scale);
        _to[^1] = (int)Math.Round(_preDelay / 1000 * Rate);
    }

    protected override void Run(Span<float> left, Span<float> right)
    {
        Span<float> buffer = stackalloc float[Lines];
        ref float echoes = ref MemoryMarshal.GetReference(buffer);
        ref float low = ref MemoryMarshal.GetArrayDataReference(_low);
        ref float gain = ref MemoryMarshal.GetArrayDataReference(_gain), pole = ref MemoryMarshal.GetArrayDataReference(_pole);
        for (int f = 0; f < left.Length; f++)
        {
            float dryL = left[f], dryR = right[f];
            _cutL += (dryL - _cutL) * _cut;
            _cutR += (dryR - _cutR) * _cut;
            _wait[2 * _at] = dryL - _cutL;
            _wait[2 * _at + 1] = dryR - _cutR;
            float inL = Waited(0), inR = Waited(1);
            // Left into every second line, right into the others: what is only in one of them, or against the other, is not lost.
            const float share = 0.35355339f;
            var x0 = Vector256.Create(inL, inR, -inL, inR, inL, -inR, inL, inR) * share;
            var x1 = Vector256.Create(inL, -inR, inL, inR, -inL, inR, inL, inR) * share;
            for (int s = 0; s < Stages; s++)
            {
                Put(_rings[s], x0, x1);
                Take(s, ref echoes);
                x0 = Vector256.LoadUnsafe(ref echoes) * Signs(Flips[s]);
                x1 = Vector256.LoadUnsafe(ref echoes, 8) * Signs(Flips[s] >> 8);
                Spread(ref x0, ref x1);
            }
            Take(Stages, ref echoes);
            var p0 = Vector256.LoadUnsafe(ref pole); var p1 = Vector256.LoadUnsafe(ref pole, 8);
            var g0 = Vector256.LoadUnsafe(ref gain); var g1 = Vector256.LoadUnsafe(ref gain, 8);
            var y0 = Vector256.LoadUnsafe(ref echoes); var y1 = Vector256.LoadUnsafe(ref echoes, 8);
            y0 += (Vector256.LoadUnsafe(ref low) - y0) * p0;
            y1 += (Vector256.LoadUnsafe(ref low, 8) - y1) * p1;
            y0.StoreUnsafe(ref low);
            y1.StoreUnsafe(ref low, 8);
            y0 *= g0; y1 *= g1;
            if (!_still)
            {
                (g0 + Vector256.LoadUnsafe(ref _gainBy[0])).StoreUnsafe(ref gain);
                (g1 + Vector256.LoadUnsafe(ref _gainBy[0], 8)).StoreUnsafe(ref gain, 8);
                (p0 + Vector256.LoadUnsafe(ref _poleBy[0])).StoreUnsafe(ref pole);
                (p1 + Vector256.LoadUnsafe(ref _poleBy[0], 8)).StoreUnsafe(ref pole, 8);
            }
            // What both sides have in common, and what one has more than the other: from half of the lines each.
            float first = (float)_first.Next(), both = Vector256.Sum(x0 * first + y0), apart = Vector256.Sum(x1 * first + y1);
            Spread(ref y0, ref y1);
            Put(_rings[Stages], x0 + y0, x1 + y1);
            double dry = _dry.Next(), wet = _wet.Next();
            left[f] = (float)(dryL * dry + (both + apart) * wet);
            right[f] = (float)(dryR * dry + (both - apart) * wet);
            _at = (_at + 1) & _mask;
            if (_age <= _longest) _age++;
            if (_fade < 1) _fade = Math.Min(1, _fade + _fadeBy);
        }
    }

    private float Waited(int side)
    {
        float now = _to[^1] > _age ? 0 : _wait[2 * ((_at - _to[^1]) & _mask) + side];
        if (_fade >= 1) return now;
        float old = _from[^1] > _age ? 0 : _wait[2 * ((_at - _from[^1]) & _mask) + side];
        return old + (now - old) * _fade;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Put(float[] ring, Vector256<float> a, Vector256<float> b)
    {
        ref float here = ref ring[_at * Lines];
        a.StoreUnsafe(ref here);
        b.StoreUnsafe(ref here, 8);
    }

    /// <summary>The sixteen echoes of a stage (or of the lines) that come out now.</summary>
    private void Take(int stage, ref float echoes)
    {
        var ring = _rings[stage];
        var to = _to.AsSpan(stage * Lines, Lines);
        if (_age > _longest && _fade >= 1)
        {
            for (int i = 0; i < Lines; i++) Unsafe.Add(ref echoes, i) = ring[((_at - to[i]) & _mask) * Lines + i];
            return;
        }
        var from = _from.AsSpan(stage * Lines, Lines);
        for (int i = 0; i < Lines; i++)
        {
            float now = to[i] > _age ? 0 : ring[((_at - to[i]) & _mask) * Lines + i];
            if (_fade < 1)
            {
                float old = from[i] > _age ? 0 : ring[((_at - from[i]) & _mask) * Lines + i];
                now = old + (now - old) * _fade;
            }
            Unsafe.Add(ref echoes, i) = now;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Signs(int bits)
    {
        var at = Vector256.Create(1, 2, 4, 8, 16, 32, 64, 128);
        return Vector256.ConditionalSelect(Vector256.Equals(Vector256.Create(bits) & at, at).AsSingle(), Vector256.Create(-1f), Vector256.Create(1f));
    }

    /// <summary>Every one of the sixteen goes into all of them, as loud together as before (a Hadamard matrix).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Spread(ref Vector256<float> a, ref Vector256<float> b)
    {
        (a, b) = (a + b, a - b);
        a = Within(a) * 0.25f;
        b = Within(b) * 0.25f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Within(Vector256<float> x)
    {
        x = Vector256.Shuffle(x, Vector256.Create(4, 5, 6, 7, 0, 1, 2, 3)) + x * Vector256.Create(1f, 1, 1, 1, -1, -1, -1, -1);
        x = Vector256.Shuffle(x, Vector256.Create(2, 3, 0, 1, 6, 7, 4, 5)) + x * Vector256.Create(1f, 1, -1, -1, 1, 1, -1, -1);
        return Vector256.Shuffle(x, Vector256.Create(1, 0, 3, 2, 5, 4, 7, 6)) + x * Vector256.Create(1f, -1, 1, -1, 1, -1, 1, -1);
    }

    protected override void Clear()
    {
        Array.Clear(_low);
        (_cutL, _cutR, _age) = (0, 0, 0);
    }
}
