using System.Numerics;
using AHS.Core.Dsp;

namespace AHS.Core.Audio;

/// <summary>
/// Slows a stereo sound down, to half its speed at most, and keeps its pitch. Sound goes in at its own speed (<see cref="Write"/>) and
/// more of it comes out (<see cref="Read"/>). Hits and tones are taken apart first, because each needs something else (Driedger, Müller
/// and Ewert, "Improving Time-Scale Modification of Music Signals Using Harmonic-Percussive Separation", 2014): a hit keeps its attack
/// when very short pieces are laid over each other, which would make a tone rough, and a tone stays clean in a phase vocoder with long
/// pieces, which would smear a hit. Both keep every moment in its place: what is at t in the sound is at t / speed in what comes out.
/// Nothing is allocated once it is made: it runs in the audio callback, and the work of a long piece is spread over the callbacks before it.
/// </summary>
public sealed class TimeStretch
{
    /// <summary>The slowest it goes.</summary>
    public const double Slowest = 0.5;

    // Taking hits and tones apart: windows of 21 ms, four over each other.
    private readonly int _part, _partHop;
    private const int Beside = 6;                    // spectra on each side that say what lasts (a tone)
    private const int Around = 8;                    // bins on each side that say what is as loud all over (a hit)
    private const int Low = 3;                       // the first bin with hits in it: below about 130 Hz short pieces only roughen the sound
    private const int Spectra = 2 * Beside + 1;
    private readonly Fft _partFft;
    private readonly double[] _partWindow, _partRe, _partIm;
    private readonly double[][] _heldRe = new double[Spectra][], _heldIm = new double[Spectra][];
    private readonly float[][] _loud = new float[Spectra][], _broad = new float[Spectra][];
    private readonly float[] _lasting, _padded;
    private long _spectra;                           // taken so far

    // Hits: windows of 5 ms, two over each other. Tones: windows of 85 ms, four over each other.
    private readonly int _hit, _hitHop, _tone, _toneHop;
    private readonly float[] _hitWindow;
    private readonly double[] _toneWindow, _re, _im, _wasRe, _wasIm, _outRe, _outIm, _power;
    /// <summary>The spectra of the last pieces and the frames they are around: at half speed one of them is the one a <see cref="_toneHop"/> before.</summary>
    private const int Kept = 3;
    private readonly double[][] _keptRe = new double[Kept][], _keptIm = new double[Kept][];
    private readonly long[] _keptAt = new long[Kept];
    private readonly int[] _peaks;
    private readonly Fft _toneFft;
    private long _hits, _tones;                      // the next piece of each
    private bool _first;
    // A long piece is made in steps, each when so many frames at most are left until it is needed. What it is made of has to be in by the second one.
    private const int Steps = 4;
    private readonly int[] _stepAt;
    private readonly int _ahead;
    private int _step;                               // those done for the next piece

    // By the sound's own frames: what came in and the hits in it (the rest are its tones), as rings.
    private readonly float[] _inL, _inR, _hitL, _hitR;
    private readonly int _ring, _mask;               // a power of two, and that less one
    private long _written, _apart;                   // frames that came in, and those of them taken apart
    // By the frames that come out.
    private readonly float[] _outL, _outR;
    private readonly int _outMask;
    private long _read;

    public TimeStretch(int rate)
    {
        // The windows are lengths of time: twice the frames at twice the rate.
        int scale = rate > 128000 ? 4 : rate > 64000 ? 2 : 1;
        _part = 1024 * scale; _partHop = _part / 4;
        _hit = 256 * scale; _hitHop = _hit / 2;
        _tone = 4096 * scale; _toneHop = _tone / 4;
        _partFft = Fft.ForSize(_part);
        _toneFft = Fft.ForSize(_tone);
        _partWindow = [.. Hann(_part).Select(Math.Sqrt)];
        _hitWindow = [.. Hann(_hit).Select(v => (float)v)];
        _toneWindow = Hann(_tone);
        (_partRe, _partIm) = (new double[_part], new double[_part]);
        for (int i = 0; i < Spectra; i++)
        {
            (_heldRe[i], _heldIm[i]) = (new double[_part], new double[_part]);
            (_loud[i], _broad[i]) = (new float[_part / 2 + 1], new float[_part / 2 + 1]);
        }
        for (int i = 0; i < Kept; i++) (_keptRe[i], _keptIm[i]) = (new double[_tone], new double[_tone]);
        _lasting = new float[_part / 2 + 1];
        _padded = new float[_part / 2 + 1 + 2 * Around];
        _ahead = _toneHop / 2;
        _stepAt = [_toneHop * 3 / 4, _ahead, _toneHop * 3 / 8, _toneHop / 4];
        (_re, _im, _wasRe, _wasIm, _outRe, _outIm) = (new double[_tone], new double[_tone], new double[_tone], new double[_tone], new double[_tone], new double[_tone]);
        _power = new double[_tone / 2 + 1];
        _peaks = new int[_tone / 2 + 1];
        _ring = 16384 * scale;
        _mask = _ring - 1;
        (_inL, _inR, _hitL, _hitR) = (new float[_ring], new float[_ring], new float[_ring], new float[_ring]);
        int outRing = 8192 * scale;
        _outMask = outRing - 1;
        (_outL, _outR) = (new float[outRing], new float[outRing]);
        Start(1);
    }

    private static double[] Hann(int n) => [.. Enumerable.Range(0, n).Select(i => 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / n))];

    public double Speed { get; private set; } = 1;

    /// <summary>Long spectra worked out so far, there or back: most of the work (the tests).</summary>
    internal long Transforms { get; private set; }

    /// <summary>The frame of the sound that comes out next, counted from the first one put in.</summary>
    public double At => _read * Speed;

    /// <summary>Forgets everything and starts at a speed.</summary>
    public void Start(double speed)
    {
        Speed = Math.Clamp(speed, Slowest, 1);
        foreach (float[] ring in (ReadOnlySpan<float[]>)[_inL, _inR, _hitL, _hitR, _outL, _outR]) Array.Clear(ring);
        for (int i = 0; i < Spectra; i++) { Array.Clear(_heldRe[i]); Array.Clear(_heldIm[i]); Array.Clear(_loud[i]); Array.Clear(_broad[i]); }
        _spectra = _written = _apart = _read = _hits = 0;
        _tones = -1;                 // half of the first pieces lies before the start
        _first = true;
        _step = 0;
        Array.Fill(_keptAt, long.MinValue);
    }

    /// <summary>Whether enough went in for that many frames to come out.</summary>
    public bool Has(int frames)
    {
        long end = _read + frames;
        long tone = (end + _tone / 2 - 1) / _toneHop, hit = (end + _hit / 2 - 1) / _hitHop;
        return _apart >= Math.Max(Middle(tone * _toneHop) + _tone / 2, Middle(hit * _hitHop) + _hit / 2);
    }

    /// <summary>
    /// How many frames at most have to be in for so many to come out next. What <see cref="Has"/> asks for goes up in steps, by a long piece at
    /// a time: who puts sound in only as it is needed has to make it in bursts. This goes up evenly, and is as much more as a long piece needs
    /// to be made over a few callbacks.
    /// </summary>
    public long Wants(int frames) => (long)Math.Ceiling((_read + frames + _ahead + _tone / 2) * Speed) + _tone / 2 + _part + Beside * _partHop;

    /// <summary>The frame of the sound that is heard at a frame of what comes out.</summary>
    private long Middle(long outFrame) => (long)Math.Round(outFrame * Speed);

    /// <summary>Puts sound in, left and right in turn.</summary>
    public void Write(ReadOnlySpan<float> sound)
    {
        for (int i = 0; i + 1 < sound.Length; i += 2)
        {
            int at = (int)_written & _mask;
            _inL[at] = sound[i]; _inR[at] = sound[i + 1];
            _hitL[at] = _hitR[at] = 0;
            if ((++_written & (_partHop - 1)) == 0) TakeApart();
        }
    }

    // ---- Hits and tones ------------------------------------------------------------------

    /// <summary>
    /// The spectrum of the last window, and with it the one <see cref="Beside"/> windows before it can be split: what is loud there for
    /// a while is a tone, what is loud there in all the bins around at once is a hit. Left and right are one complex sound, so both
    /// are split alike and keep their places.
    /// </summary>
    private void TakeApart()
    {
        int now = (int)(_spectra % Spectra), bins = _part / 2;
        double[] re = _heldRe[now], im = _heldIm[now];
        long from = _written - _part;
        for (int i = 0; i < _part; i++)
        {
            long frame = from + i;
            int at = (int)frame & _mask;
            double w = frame < 0 ? 0 : _partWindow[i];
            re[i] = _inL[at] * w; im[i] = _inR[at] * w;
        }
        _partFft.Forward(re, im);
        float[] loud = _loud[now];
        for (int k = 0; k <= bins; k++)
        {
            int mirror = (_part - k) % _part;
            loud[k] = (float)Math.Sqrt(re[k] * re[k] + im[k] * im[k] + re[mirror] * re[mirror] + im[mirror] * im[mirror]);
        }
        Broad(loud, _broad[now]);
        long split = _spectra++ - Beside;
        if (split < 0) return;

        int middle = (int)(split % Spectra);
        double[] fromRe = _heldRe[middle], fromIm = _heldIm[middle];
        float[] broad = _broad[middle];
        Lasting();
        for (int k = 0; k <= bins; k++)
        {
            double tone = _lasting[k], hit = broad[k];
            // Nearly all or nothing: what is split in halves comes back quieter, as the halves no longer belong together.
            tone *= tone; tone *= tone; tone *= tone;
            hit *= hit; hit *= hit; hit *= hit;
            double share = hit > 0 && k >= Low ? hit / (hit + tone) : 0;
            int mirror = (_part - k) % _part;
            _partRe[k] = fromRe[k] * share; _partIm[k] = fromIm[k] * share;
            _partRe[mirror] = fromRe[mirror] * share; _partIm[mirror] = fromIm[mirror] * share;
        }
        _partFft.Inverse(_partRe, _partIm);
        long start = (split + 1) * _partHop - _part;
        for (int i = 0; i < _part; i++)
        {
            long frame = start + i;
            if (frame < 0) continue;
            int at = (int)frame & _mask;
            double w = _partWindow[i] * 0.5;         // four windows over each other add up to two
            _hitL[at] += (float)(_partRe[i] * w); _hitR[at] += (float)(_partIm[i] * w);
        }
        _apart = Math.Max(0, start + _partHop);
    }

    /// <summary>Each bin's median with the ones around it, mirrored at both ends.</summary>
    private void Broad(float[] loud, float[] broad)
    {
        const int window = 2 * Around + 1;
        int last = loud.Length - 1;
        for (int i = 0; i < Around; i++)
        {
            _padded[i] = loud[Around - i];
            _padded[last + 1 + Around + i] = loud[last - 1 - i];
        }
        loud.CopyTo(_padded, Around);
        Span<Vector<float>> values = stackalloc Vector<float>[window];
        for (int k = 0; ; k = Math.Min(k + Vector<float>.Count, last + 1 - Vector<float>.Count))
        {
            for (int i = 0; i < window; i++) values[i] = new(_padded, k + i);
            Median(values, OfAround).CopyTo(broad, k);
            if (k + Vector<float>.Count > last) return;
        }
    }

    /// <summary>Each bin's median over the spectra that are held.</summary>
    private void Lasting()
    {
        int last = _lasting.Length - 1;
        Span<Vector<float>> values = stackalloc Vector<float>[Spectra];
        for (int k = 0; ; k = Math.Min(k + Vector<float>.Count, last + 1 - Vector<float>.Count))
        {
            for (int i = 0; i < Spectra; i++) values[i] = new(_loud[i], k);
            Median(values, OfSpectra).CopyTo(_lasting, k);
            if (k + Vector<float>.Count > last) return;
        }
    }

    private static readonly (int Low, int High)[] OfAround = Network(2 * Around + 1), OfSpectra = Network(Spectra);

    /// <summary>The medians of a few bins at once: whatever the values are, the same pairs are put in order.</summary>
    private static Vector<float> Median(Span<Vector<float>> values, (int Low, int High)[] network)
    {
        foreach (var (low, high) in network)
        {
            var (a, b) = (values[low], values[high]);
            values[low] = Vector.Min(a, b);
            values[high] = Vector.Max(a, b);
        }
        return values[values.Length / 2];
    }

    /// <summary>Which pairs to put in order, one after the other, to have the median of so many in the middle (Batcher's merge exchange, without what the middle does not need).</summary>
    private static (int, int)[] Network(int count)
    {
        var pairs = new List<(int Low, int High)>();
        int top = (int)BitOperations.RoundUpToPowerOf2((uint)count) / 2;
        for (int p = top; p > 0; p /= 2)
            for (int q = top, r = 0, d = p; ; d = q - p, q /= 2, r = p)
            {
                for (int i = 0; i + d < count; i++) if ((i & p) == r) pairs.Add((i, i + d));
                if (q == p) break;
            }
        var needed = new HashSet<int> { count / 2 };
        for (int i = pairs.Count - 1; i >= 0; i--)
        {
            var (low, high) = pairs[i];
            if (needed.Contains(low) || needed.Contains(high)) { needed.Add(low); needed.Add(high); }
            else pairs.RemoveAt(i);
        }
        return [.. pairs];
    }

    // ---- Longer --------------------------------------------------------------------------

    /// <summary>The next frames, left and right in turn. <see cref="Has"/> says whether they are there; without that they are silent.</summary>
    public void Read(Span<float> sound)
    {
        while (sound.Length > 0)
        {
            int n = Math.Min(sound.Length / 2, _toneHop);
            if (n == 0) return;
            if (!Has(n)) { sound.Clear(); break; }
            long end = _read + n;
            while (Left < n) Lay();
            while (_hits * _hitHop - _hit / 2 < end) Hit(_hits++);
            for (int i = 0; i < n; i++)
            {
                int at = (int)_read++ & _outMask;
                sound[2 * i] = _outL[at]; sound[2 * i + 1] = _outR[at];
                _outL[at] = _outR[at] = 0;
            }
            sound = sound[(2 * n)..];
        }
        Ahead();
    }

    /// <summary>Frames that come out before the next long piece is needed.</summary>
    private long Left => _tones * _toneHop - _tone / 2 - _read;

    /// <summary>The steps of the next long piece that are due by now, if what they need is in. Before anything comes out: whole pieces, one after the other.</summary>
    private void Ahead()
    {
        while (_apart >= Middle(_tones * _toneHop) + _tone / 2 || _step == 0 && _apart >= Middle(_tones * _toneHop) - _toneHop + _tone / 2)
        {
            if (_step < Steps && Left <= _stepAt[_step]) Step();
            else if (_step == Steps && Left < 0) Lay();
            else return;
        }
    }

    /// <summary>A short piece of the hits, laid where it belongs as it is.</summary>
    private void Hit(long piece)
    {
        long to = piece * _hitHop - _hit / 2, from = Middle(piece * _hitHop) - _hit / 2;
        for (int i = 0; i < _hit; i++)
        {
            if (to + i < _read || from + i < 0) continue;
            int at = (int)(to + i) & _outMask, source = (int)(from + i) & _mask;
            _outL[at] += _hitL[source] * _hitWindow[i]; _outR[at] += _hitR[source] * _hitWindow[i];
        }
    }

    /// <summary>The spectrum of the tones around a frame of the sound.</summary>
    private void Spectrum(long middle, double[] re, double[] im)
    {
        long from = middle - _tone / 2;
        for (int i = 0; i < _tone; i++)
        {
            if (from + i < 0) { re[i] = im[i] = 0; continue; }
            int at = (int)(from + i) & _mask;
            re[i] = (_inL[at] - _hitL[at]) * _toneWindow[i]; im[i] = (_inR[at] - _hitR[at]) * _toneWindow[i];
        }
        _toneFft.Forward(re, im);
        Transforms++;
    }

    /// <summary>
    /// The next step of a long piece of the tones. Its waves go on from the piece before: each peak of the spectrum turns as far as the sound itself
    /// turned over the same time, and the bins around a peak turn with it (Laroche and Dolson's identity phase locking), left and right alike.
    /// </summary>
    private void Step()
    {
        long middle = Middle(_tones * _toneHop);
        int now = (int)((_tones + Kept) % Kept);
        switch (_step++)
        {
            case 0:
                if (!_first && Array.IndexOf(_keptAt, middle - _toneHop) < 0) Spectrum(middle - _toneHop, _wasRe, _wasIm);
                break;
            case 1:
                Spectrum(middle, _keptRe[now], _keptIm[now]);
                _keptAt[now] = middle;
                break;
            case 2:
                int was = Array.IndexOf(_keptAt, middle - _toneHop);
                if (was < 0) Turn(_keptRe[now], _keptIm[now], _wasRe, _wasIm); else Turn(_keptRe[now], _keptIm[now], _keptRe[was], _keptIm[was]);
                break;
            default:
                Array.Copy(_outRe, _re, _tone); Array.Copy(_outIm, _im, _tone);
                _toneFft.Inverse(_re, _im);
                Transforms++;
                break;
        }
    }

    /// <summary>The spectrum of a piece, turned.</summary>
    private void Turn(double[] re, double[] im, double[] wasRe, double[] wasIm)
    {
        int bins = _tone / 2;
        if (_first)
        {
            _first = false;
            Array.Copy(re, _outRe, _tone); Array.Copy(im, _outIm, _tone);
        }
        else
        {
            for (int k = 0; k <= bins; k++)
            {
                int mirror = (_tone - k) & (_tone - 1);
                _power[k] = re[k] * re[k] + im[k] * im[k] + re[mirror] * re[mirror] + im[mirror] * im[mirror];
            }
            int peaks = 0;
            for (int k = 1; k < bins; k++)
            {
                double p = _power[k];
                if (p > _power[k - 1] && p >= _power[k + 1] && (k < 2 || p > _power[k - 2]) && (k + 2 > bins || p >= _power[k + 2])) _peaks[peaks++] = k;
            }
            int from = 1;
            for (int i = 0; i < peaks; i++)
            {
                int peak = _peaks[i], to = bins;
                if (i + 1 < peaks)
                {
                    // To the lowest bin between this peak and the next.
                    to = peak + 1;
                    for (int k = peak + 2; k < _peaks[i + 1]; k++) if (_power[k] < _power[to]) to = k;
                }
                int m = _tone - peak;
                double turnRe = _outRe[peak] * wasRe[peak] + _outIm[peak] * wasIm[peak] + _outRe[m] * wasRe[m] + _outIm[m] * wasIm[m];
                double turnIm = _outIm[peak] * wasRe[peak] - _outRe[peak] * wasIm[peak] + _outRe[m] * wasIm[m] - _outIm[m] * wasRe[m];
                double size = Math.Sqrt(turnRe * turnRe + turnIm * turnIm);
                // Nothing there before: a note that begins has the phase it has.
                if (size > 1e-12) { turnRe /= size; turnIm /= size; } else { turnRe = 1; turnIm = 0; }
                for (int k = from; k < to; k++) Turn(re, im, k, turnRe, turnIm);
                from = to;
            }
            for (int k = from; k < bins; k++) Turn(re, im, k, 1, 0);
            Turn(re, im, 0, 1, 0); Turn(re, im, bins, 1, 0);
        }
    }

    /// <summary>The next long piece is laid where it belongs, once it is made: not before it is needed, so that pieces add up in the same order whenever they were made.</summary>
    private void Lay()
    {
        while (_step < Steps) Step();
        _step = 0;
        long start = _tones++ * _toneHop - _tone / 2;
        for (int i = 0; i < _tone; i++)
        {
            if (start + i < _read) continue;
            int at = (int)(start + i) & _outMask;
            double w = _toneWindow[i] / 1.5;         // four windows, twice each, over each other
            _outL[at] += (float)(_re[i] * w); _outR[at] += (float)(_im[i] * w);
        }
    }

    private void Turn(double[] re, double[] im, int k, double turnRe, double turnIm)
    {
        int m = (_tone - k) & (_tone - 1);
        double a = re[k], b = im[k];
        _outRe[k] = a * turnRe - b * turnIm; _outIm[k] = a * turnIm + b * turnRe;
        if (m == k) return;
        a = re[m]; b = im[m];
        _outRe[m] = a * turnRe + b * turnIm; _outIm[m] = b * turnRe - a * turnIm;
    }
}
