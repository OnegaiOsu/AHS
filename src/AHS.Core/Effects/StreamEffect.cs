namespace HSAssist.Core.Effects;

/// <summary>
/// A built-in effect while it runs, in place on two channels, in pieces of any length: the same sound comes out however it is cut
/// up. Playback runs it in the audio callback, so once it is made nothing here allocates, locks or waits. It looks at its
/// controls every <see cref="Step"/> frames, and a control that is turned glides to its new value over a few milliseconds.
/// <para>
/// After enough silence it sleeps: nothing is left in it, and its controls are where they were put. The next sound starts it on
/// that very frame as if it were new, so a hit after silence sounds exactly as its file in the export does.
/// </para>
/// </summary>
public abstract class StreamEffect
{
    /// <summary>Frames between two looks at the controls.</summary>
    public const int Step = 16;
    /// <summary>How long a control takes for most of its way to a new value, twice, seconds.</summary>
    private const double GlideSeconds = 0.0015;
    /// <summary>Less than this going in is nothing (-160 dB), and less than this coming out (-140 dB).</summary>
    private const float NothingIn = 1e-8f, NothingOut = 1e-7f;

    private readonly double[] _automated, _goal, _place, _first, _second;
    private double[] _settings;
    private Given? _given;
    private readonly double _glide;
    private bool _asleep = true, _moving, _moved, _heard;
    private int _phase, _quiet;

    /// <summary>New settings on their way to the audio thread, and which controls keep the value their automation gave them.</summary>
    private sealed record Given(double[] Settings, ulong Automated);

    public BuiltInEffect Kind { get; }
    public int Rate { get; }

    protected StreamEffect(BuiltInEffect kind, int rate, double[] settings)
    {
        (Kind, Rate, _settings) = (kind, rate, settings);
        int n = kind.Parameters.Count;
        (_automated, _goal, _place, _first, _second, Now) = (new double[n], new double[n], new double[n], new double[n], new double[n], new double[n]);
        Array.Fill(_automated, double.NaN);
        Array.Fill(_goal, double.NaN);
        _glide = 1 - Math.Exp(-Step / (GlideSeconds * rate));
        Aim();
    }

    /// <summary>The controls' values at this step, by id (a choice: which one).</summary>
    protected double[] Now { get; }

    /// <summary>How many frames later the sound comes out.</summary>
    public virtual int Latency => 0;

    /// <summary>It gives back exactly what it gets, as its controls are set.</summary>
    public virtual bool Neutral => false;

    /// <summary>What <see cref="Neutral"/> goes by: where a control was put.</summary>
    protected double Goal(int id) => _goal[id];

    /// <summary>Once it was silent for so many frames, in and out, nothing is left in it.</summary>
    protected abstract int Memory { get; }

    /// <summary>The controls are at new values. <paramref name="at"/>: at once, as nothing sounds; else by the end of this step.</summary>
    /// <returns>It is not there yet: it wants to be asked again at the next step.</returns>
    protected abstract bool Turn(bool at);

    /// <summary>The next frames of a step.</summary>
    protected abstract void Run(Span<float> left, Span<float> right);

    /// <summary>Forgets every sound.</summary>
    protected abstract void Clear();

    /// <summary>An automated control's new value (0..1 of its range), from the next frame on. For the thread that runs it.</summary>
    public void Set(uint id, double normalized)
    {
        if (id >= _automated.Length || double.IsNaN(normalized)) return;
        _automated[id] = Kind.Parameters[(int)id].Value(normalized);
        Aim();
    }

    /// <summary>
    /// New settings, from any thread: it goes on with what sounds in it. A control that is <paramref name="automated"/> keeps its
    /// automation's value; one that is not any more goes back to its setting.
    /// </summary>
    public void Take(string state, IReadOnlySet<uint>? automated)
    {
        ulong kept = 0;
        foreach (uint id in automated ?? new HashSet<uint>()) if (id < 64) kept |= 1UL << (int)id;
        Volatile.Write(ref _given, new(Kind.Settings(state), kept));
    }

    private void Aim()
    {
        for (int i = 0; i < _goal.Length; i++)
        {
            double goal = double.IsNaN(_automated[i]) ? _settings[i] : _automated[i];
            if (goal == _goal[i] && Now[i] == goal) continue;
            _goal[i] = goal;
            _place[i] = Kind.Parameters[i].Normalized(goal);
            _moving = true;
        }
    }

    /// <summary>Every control where it was put, at once.</summary>
    private void Arrive()
    {
        for (int i = 0; i < _goal.Length; i++) { _first[i] = _second[i] = _place[i]; Now[i] = _goal[i]; }
        _moving = false;
        _moved = Turn(at: true);
    }

    /// <summary>The controls a step further: through two filters, so that they neither start nor end with a corner.</summary>
    private void Move()
    {
        bool still = true;
        for (int i = 0; i < _goal.Length; i++)
        {
            if (Now[i] == _goal[i]) continue;
            var x = Kind.Parameters[i];
            _first[i] += (_place[i] - _first[i]) * _glide;
            _second[i] += (_first[i] - _second[i]) * _glide;
            if (x.Steps > 0 || Math.Abs(_place[i] - _second[i]) < 1e-5 && Math.Abs(_place[i] - _first[i]) < 1e-5) { _first[i] = _second[i] = _place[i]; Now[i] = _goal[i]; }
            else { Now[i] = x.Value(_second[i]); still = false; }
        }
        _moving = !still;
    }

    public void Process(Span<float> left, Span<float> right)
    {
        if (Interlocked.Exchange(ref _given, null) is { } given)
        {
            _settings = given.Settings;
            for (int i = 0; i < _automated.Length; i++) if ((given.Automated >> i & 1) == 0) _automated[i] = double.NaN;
            Aim();
        }
        for (int i = 0; i < left.Length;)
        {
            if (_asleep)
            {
                for (; i < left.Length && Nothing(left[i], NothingIn) && Nothing(right[i], NothingIn); i++) left[i] = right[i] = 0;
                if (i == left.Length) return;
                _asleep = _heard = false;
                _phase = _quiet = 0;
                Arrive();
            }
            if (_phase == 0 && (_moving || _moved))
            {
                // Once more after the last move: what glides through a step stands still from there on.
                _moved = _moving;
                if (_moving) Move();
                _moved |= Turn(at: false);
            }
            int n = Math.Min(left.Length - i, Step - _phase);
            Span<float> l = left.Slice(i, n), r = right.Slice(i, n);
            bool nothing = Nothing(l, NothingIn) && Nothing(r, NothingIn);
            Run(l, r);
            if (!Finite(l) || !Finite(r))
            {
                // A plug-in before it gave out something that is no number: that would stay in it for good.
                l.Clear();
                r.Clear();
                Clear();
                _asleep = true;
                i += n;
                continue;
            }
            _heard |= !nothing || !Nothing(l, NothingOut) || !Nothing(r, NothingOut);
            i += n;
            _phase = (_phase + n) % Step;
            if (_phase != 0) continue;
            // By whole steps, or it would depend on how the sound is cut up.
            _quiet = _heard ? 0 : _quiet + Step;
            _heard = false;
            if (_quiet < Memory) continue;
            Clear();
            _asleep = true;
        }
    }

    private static bool Finite(ReadOnlySpan<float> samples)
    {
        float all = 0;
        foreach (float x in samples) all += x - x;
        return all == 0;
    }

    private static bool Nothing(float x, float level) => x < level && x > -level;

    private static bool Nothing(ReadOnlySpan<float> samples, float level)
    {
        foreach (float x in samples) if (!Nothing(x, level)) return false;
        return true;
    }
}

/// <summary>A number that goes straight to its next value over a step.</summary>
internal struct Slide
{
    public double Now;
    private double _by, _to;

    public void Jump(double to) => (Now, _to, _by) = (to, to, 0);
    /// <summary>At the start of a step: there by its end.</summary>
    public void Go(double to)
    {
        Now = _to;
        _by = (to - Now) / StreamEffect.Step;
        _to = to;
    }
    public void To(double to, bool at) { if (at) Jump(to); else Go(to); }
    public readonly bool Still => _by == 0;
    public double Next()
    {
        double now = Now;
        Now += _by;
        return now;
    }
}
