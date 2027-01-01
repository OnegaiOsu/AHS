namespace AHS.Tests.Audio;

/// <summary>
/// <see cref="AHS.Core.Audio.TimeStretch"/> written the plain way: a long piece is worked out whole when it is needed. What comes out is what the real one has to give too, sample by sample.
/// </summary>
internal sealed class PlainStretch
{
    /// <summary>The slowest it goes.</summary>
    public const double Slowest = 0.5;

    // Taking hits and tones apart: windows of 21 ms, four over each other.
    private readonly int _part, _partHop;
    private const int Beside = 6;                    // spectra on each side that say what lasts (a tone)
    private const int Around = 8;                    // bins on each side that say what is as loud all over (a hit)
    private const int Low = 3;                       // the first bin with hits in it: below about 130 Hz short pieces only roughen the sound
    private const int Spectra = 2 * Beside + 1;
    private readonly PlainFft _partFft;
    private readonly double[] _partWindow, _partRe, _partIm;
    private readonly double[][] _heldRe = new double[Spectra][], _heldIm = new double[Spectra][];
    private readonly float[][] _loud = new float[Spectra][], _broad = new float[Spectra][];
    private long _spectra;                           // taken so far

    // Hits: windows of 5 ms, two over each other. Tones: windows of 85 ms, four over each other.
    private readonly int _hit, _hitHop, _tone, _toneHop;
    private readonly float[] _hitWindow;
    private readonly double[] _toneWindow, _re, _im, _wasRe, _wasIm, _outRe, _outIm, _power;
    private readonly int[] _peaks;
    private readonly PlainFft _toneFft;
    private long _hits, _tones;                      // the next piece of each
    private bool _first;

    // By the sound's own frames: what came in and the hits in it (the rest are its tones), as rings.
    private readonly float[] _inL, _inR, _hitL, _hitR;
    private readonly int _ring;
    private long _written, _apart;                   // frames that came in, and those of them taken apart
    // By the frames that come out.
    private readonly float[] _outL, _outR;
    private readonly int _outRing;
    private long _read;

    public PlainStretch(int rate)
    {
        // The windows are lengths of time: twice the frames at twice the rate.
        int scale = rate > 128000 ? 4 : rate > 64000 ? 2 : 1;
        _part = 1024 * scale; _partHop = _part / 4;
        _hit = 256 * scale; _hitHop = _hit / 2;
        _tone = 4096 * scale; _toneHop = _tone / 4;
        _partFft = PlainFft.ForSize(_part);
        _toneFft = PlainFft.ForSize(_tone);
        _partWindow = [.. Hann(_part).Select(Math.Sqrt)];
        _hitWindow = [.. Hann(_hit).Select(v => (float)v)];
        _toneWindow = Hann(_tone);
        (_partRe, _partIm) = (new double[_part], new double[_part]);
        for (int i = 0; i < Spectra; i++)
        {
            (_heldRe[i], _heldIm[i]) = (new double[_part], new double[_part]);
            (_loud[i], _broad[i]) = (new float[_part / 2 + 1], new float[_part / 2 + 1]);
        }
        (_re, _im, _wasRe, _wasIm, _outRe, _outIm) = (new double[_tone], new double[_tone], new double[_tone], new double[_tone], new double[_tone], new double[_tone]);
        _power = new double[_tone / 2 + 1];
        _peaks = new int[_tone / 2 + 1];
        _ring = 16384 * scale;
        (_inL, _inR, _hitL, _hitR) = (new float[_ring], new float[_ring], new float[_ring], new float[_ring]);
        _outRing = 8192 * scale;
        (_outL, _outR) = (new float[_outRing], new float[_outRing]);
        Start(1);
    }

    private static double[] Hann(int n) => [.. Enumerable.Range(0, n).Select(i => 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / n))];

    public double Speed { get; private set; } = 1;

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
    /// a time: who puts sound in only as it is needed has to make it in bursts. This is never less and goes up evenly.
    /// </summary>
    public long Wants(int frames) => (long)Math.Ceiling((_read + frames + _tone / 2) * Speed) + _tone / 2 + _part + Beside * _partHop;

    /// <summary>The frame of the sound that is heard at a frame of what comes out.</summary>
    private long Middle(long outFrame) => (long)Math.Round(outFrame * Speed);

    /// <summary>Puts sound in, left and right in turn.</summary>
    public void Write(ReadOnlySpan<float> sound)
    {
        for (int i = 0; i + 1 < sound.Length; i += 2)
        {
            int at = (int)(_written % _ring);
            _inL[at] = sound[i]; _inR[at] = sound[i + 1];
            _hitL[at] = _hitR[at] = 0;
            if (++_written % _partHop == 0) TakeApart();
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
            int at = (int)((frame + _ring) % _ring);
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
        Span<float> over = stackalloc float[Spectra];
        for (int k = 0; k <= bins; k++)
        {
            for (int i = 0; i < Spectra; i++) over[i] = _loud[i][k];
            double tone = Median(over), hit = broad[k];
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
            int at = (int)(frame % _ring);
            double w = _partWindow[i] * 0.5;         // four windows over each other add up to two
            _hitL[at] += (float)(_partRe[i] * w); _hitR[at] += (float)(_partIm[i] * w);
        }
        _apart = Math.Max(0, start + _partHop);
    }

    /// <summary>Each bin's median with the ones around it.</summary>
    private static void Broad(float[] loud, float[] broad)
    {
        const int window = 2 * Around + 1;
        Span<float> sorted = stackalloc float[window];
        int last = loud.Length - 1;
        for (int i = 0; i < window; i++) sorted[i] = loud[Math.Clamp(Math.Abs(i - Around), 0, last)];
        sorted.Sort();
        for (int k = 0; ; k++)
        {
            broad[k] = sorted[Around];
            if (k == last) return;
            // The one that leaves makes room for the one that comes, in order.
            float gone = loud[Math.Abs(k - Around)], next = k + Around + 1 is var up && up <= last ? loud[up] : loud[2 * last - up];
            int at = 0;
            while (sorted[at] != gone && at < window - 1) at++;
            while (at < window - 1 && sorted[at + 1] < next) { sorted[at] = sorted[at + 1]; at++; }
            while (at > 0 && sorted[at - 1] > next) { sorted[at] = sorted[at - 1]; at--; }
            sorted[at] = next;
        }
    }

    private static float Median(Span<float> values)
    {
        for (int i = 1; i < values.Length; i++)
        {
            float v = values[i];
            int at = i;
            for (; at > 0 && values[at - 1] > v; at--) values[at] = values[at - 1];
            values[at] = v;
        }
        return values[values.Length / 2];
    }

    // ---- Longer --------------------------------------------------------------------------

    /// <summary>The next frames, left and right in turn. <see cref="Has"/> says whether they are there; without that they are silent.</summary>
    public void Read(Span<float> sound)
    {
        while (sound.Length > 0)
        {
            int n = Math.Min(sound.Length / 2, _toneHop);
            if (n == 0 || !Has(n)) { sound.Clear(); return; }
            long end = _read + n;
            while (_tones * _toneHop - _tone / 2 < end) Tone(_tones++);
            while (_hits * _hitHop - _hit / 2 < end) Hit(_hits++);
            for (int i = 0; i < n; i++)
            {
                int at = (int)(_read++ % _outRing);
                sound[2 * i] = _outL[at]; sound[2 * i + 1] = _outR[at];
                _outL[at] = _outR[at] = 0;
            }
            sound = sound[(2 * n)..];
        }
    }

    /// <summary>A short piece of the hits, laid where it belongs as it is.</summary>
    private void Hit(long piece)
    {
        long to = piece * _hitHop - _hit / 2, from = Middle(piece * _hitHop) - _hit / 2;
        for (int i = 0; i < _hit; i++)
        {
            if (to + i < _read || from + i < 0) continue;
            int at = (int)((to + i) % _outRing), source = (int)((from + i) % _ring);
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
            int at = (int)((from + i) % _ring);
            re[i] = (_inL[at] - _hitL[at]) * _toneWindow[i]; im[i] = (_inR[at] - _hitR[at]) * _toneWindow[i];
        }
        _toneFft.Forward(re, im);
    }

    /// <summary>
    /// A long piece of the tones. Its waves go on from the piece before: each peak of the spectrum turns as far as the sound itself
    /// turned over the same time, and the bins around a peak turn with it (Laroche and Dolson's identity phase locking), left and right alike.
    /// </summary>
    private void Tone(long piece)
    {
        long middle = Middle(piece * _toneHop);
        Spectrum(middle, _re, _im);
        int bins = _tone / 2;
        if (_first)
        {
            _first = false;
            Array.Copy(_re, _outRe, _tone); Array.Copy(_im, _outIm, _tone);
        }
        else
        {
            Spectrum(middle - _toneHop, _wasRe, _wasIm);
            for (int k = 0; k <= bins; k++)
            {
                int mirror = (_tone - k) % _tone;
                _power[k] = _re[k] * _re[k] + _im[k] * _im[k] + _re[mirror] * _re[mirror] + _im[mirror] * _im[mirror];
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
                double turnRe = _outRe[peak] * _wasRe[peak] + _outIm[peak] * _wasIm[peak] + _outRe[m] * _wasRe[m] + _outIm[m] * _wasIm[m];
                double turnIm = _outIm[peak] * _wasRe[peak] - _outRe[peak] * _wasIm[peak] + _outRe[m] * _wasIm[m] - _outIm[m] * _wasRe[m];
                double size = Math.Sqrt(turnRe * turnRe + turnIm * turnIm);
                // Nothing there before: a note that begins has the phase it has.
                if (size > 1e-12) { turnRe /= size; turnIm /= size; } else { turnRe = 1; turnIm = 0; }
                for (int k = from; k < to; k++) Turn(k, turnRe, turnIm);
                from = to;
            }
            for (int k = from; k < bins; k++) Turn(k, 1, 0);
            Turn(0, 1, 0); Turn(bins, 1, 0);
        }
        Array.Copy(_outRe, _re, _tone); Array.Copy(_outIm, _im, _tone);
        _toneFft.Inverse(_re, _im);
        long start = piece * _toneHop - _tone / 2;
        for (int i = 0; i < _tone; i++)
        {
            if (start + i < _read) continue;
            int at = (int)((start + i) % _outRing);
            double w = _toneWindow[i] / 1.5;         // four windows, twice each, over each other
            _outL[at] += (float)(_re[i] * w); _outR[at] += (float)(_im[i] * w);
        }
    }

    private void Turn(int k, double re, double im)
    {
        int m = (_tone - k) % _tone;
        double a = _re[k], b = _im[k];
        _outRe[k] = a * re - b * im; _outIm[k] = a * im + b * re;
        if (m == k) return;
        a = _re[m]; b = _im[m];
        _outRe[m] = a * re + b * im; _outIm[m] = b * re - a * im;
    }
}

/// <summary><see cref="AHS.Core.Dsp.Fft"/>, one butterfly after the other.</summary>
internal sealed class PlainFft
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, PlainFft> Plans = new();

    private readonly int[] _bitReverse;
    private readonly double[] _cos;
    private readonly double[] _sin;

    private PlainFft(int size)
    {
        Size = size;
        int bits = System.Numerics.BitOperations.Log2((uint)size);
        _bitReverse = new int[size];
        for (int i = 0; i < size; i++)
        {
            int r = 0;
            for (int b = 0; b < bits; b++)
                r |= ((i >> b) & 1) << (bits - 1 - b);
            _bitReverse[i] = r;
        }
        _cos = new double[size / 2];
        _sin = new double[size / 2];
        for (int i = 0; i < size / 2; i++)
        {
            double angle = -2 * Math.PI * i / size;
            _cos[i] = Math.Cos(angle);
            _sin[i] = Math.Sin(angle);
        }
    }

    public int Size { get; }

    public static PlainFft ForSize(int size)
    {
        if (size < 2 || (size & (size - 1)) != 0)
            throw new ArgumentException($"FFT size must be a power of two, got {size}.", nameof(size));
        return Plans.GetOrAdd(size, s => new PlainFft(s));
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
        for (int half = 1; half < Size; half <<= 1)
        {
            int twiddleStride = Size / (half * 2);
            for (int start = 0; start < Size; start += half * 2)
            {
                for (int k = 0; k < half; k++)
                {
                    double wr = _cos[k * twiddleStride];
                    double wi = sign * _sin[k * twiddleStride];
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
