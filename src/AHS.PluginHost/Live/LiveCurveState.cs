using HSAssist.Core.Automation;
using HSAssist.Plugins;
using NAudio.Vst3;

namespace HSAssist.PluginHost.Live;

/// <summary>
/// An automated parameter as the audio thread plays it: the curve's value goes to the device whenever it changes, not only
/// as a hit starts, and while nothing plays it is the one at the playhead (<see cref="Rest"/>). While a hand is on the knob in
/// the plug-in's window (<see cref="Held"/>) the curve lets go of it.
/// </summary>
internal sealed class LiveCurveState
{
    /// <summary>A value that jumps for a hit goes out before the jump: the frames it does so in, and the value.</summary>
    internal readonly record struct Lead(long From, long To, double Value);

    private readonly AutomationCurve _curve;
    private readonly LiveCurve _made;
    private readonly int _rate;
    private readonly Lead[] _leads;

    /// <summary>The lane, group or Main the device is on.</summary>
    public string Owner { get; }
    public string Device { get; }
    public uint Id { get; }
    public Vst3Plugin? Plugin { get; init; }
    public NativeProcessor? Native { get; init; }
    /// <summary>The sound reaches this device so many frames late (the latency of the devices before it): so does its curve.</summary>
    public int Behind { get; init; }
    /// <summary>The device is turned off: only an open window of it is told.</summary>
    public bool Bypassed { get; init; }

    /// <param name="starts">When the sounds that meet the device start (frames, in order).</param>
    /// <param name="lead">How long before such a start a value that jumps there goes out, frames (a built-in needs none).</param>
    public LiveCurveState(string owner, LiveCurve curve, int rate, Func<long[]> starts, long lead)
    {
        (Owner, Device, Id, _rate, _made) = (owner, curve.Device, curve.Parameter, rate, curve);
        var holds = curve.Holds.ToHashSet();
        _curve = new([.. curve.Times.Select((t, i) => new AutomationPoint(t, curve.Values[i], holds.Contains(i)))], curve.Step);
        _leads = lead > 0 ? Leads(_curve, rate, starts, lead) : [];
    }

    /// <summary>
    /// Plug-ins glide to a new value (Serum over about half a second), so one that jumps right where a sound starts would be
    /// only part way there: it goes out <paramref name="lead"/> before that sound, but never before an earlier one has
    /// started (closer sounds than the lead would change the one before). A jump with time enough before the next sound,
    /// and a slide, go out as they are.
    /// </summary>
    internal static Lead[] Leads(AutomationCurve curve, int rate, Func<long[]> starts, long lead)
    {
        var jumps = curve.Jumps().Select(t => (long)Math.Round(t * rate)).Distinct().ToList();
        if (jumps.Count == 0) return [];
        long[] at = starts();
        var leads = new List<Lead>();
        foreach (long jump in jumps)
        {
            int next = Array.BinarySearch(at, jump);
            if (next < 0) next = ~next;
            else while (next > 0 && at[next - 1] == jump) next--;
            if (next == at.Length) break;
            long from = at[next] - lead;
            if (next > 0) from = Math.Max(from, at[next - 1] + 1);
            if (leads.Count > 0) from = Math.Max(from, leads[^1].To);
            if (from < jump) leads.Add(new(from, jump, curve.DeviceAt((jump + 0.5) / rate, 0)));
        }
        return [.. leads];
    }

    /// <summary>The value at a frame of the song.</summary>
    /// <param name="end">The loop's end: what jumps from there on is not heard, so nothing goes out ahead of it.</param>
    internal double At(long frame, long end = long.MaxValue)
    {
        int lo = 0, hi = _leads.Length;
        while (lo < hi) { int mid = (lo + hi) / 2; if (_leads[mid].To <= frame) lo = mid + 1; else hi = mid; }
        if (lo < _leads.Length && _leads[lo] is var lead && lead.From <= frame && lead.To < end) return lead.Value;
        // Half a frame on, so a jump counts from the very frame its hit starts on.
        return _curve.DeviceAt((frame + 0.5) / _rate, 0);
    }

    // The value sent last (NaN: none, send it whatever it is).
    private double _sent = double.NaN;
    private double _now = double.NaN;
    private int _held, _again;
    // The frame the value was last said for while stopped (-1: none since it played).
    private long _rest = -1;
    private LiveCurveState? _before;

    /// <summary>The value the device has from here (NaN: none sent yet): what its window should show.</summary>
    public double Now { get => Volatile.Read(ref _now); set => Volatile.Write(ref _now, value); }
    /// <summary>The value its window was last told to show (UI thread).</summary>
    public double Shown = double.NaN;
    /// <summary>A hand is on the knob: the curve waits.</summary>
    public bool Held { get => Volatile.Read(ref _held) != 0; set => Volatile.Write(ref _held, value ? 1 : 0); }

    /// <summary>On the audio thread, before the devices run: the value at a frame, if it is another one than the device has.</summary>
    public void Play(long frame, long end)
    {
        _rest = -1;
        if (Interlocked.Exchange(ref _again, 0) != 0) _sent = double.NaN;
        if (Held) { LetGo(); return; }
        Say(At(frame, end));
    }

    /// <summary>
    /// As <see cref="Play"/> while nothing plays: the value where the playhead stands, once for each place it is put. A knob
    /// turned by hand there keeps the hand's value until the playhead moves, the curve is edited or the song plays.
    /// </summary>
    public void Rest(long frame)
    {
        bool again = Interlocked.Exchange(ref _again, 0) != 0;
        if (Held) { LetGo(); _rest = frame; return; }
        if (frame == _rest && !again) return;
        _rest = frame;
        if (again) _sent = double.NaN;
        // No lead here: nothing is about to sound.
        Say(_curve.DeviceAt((frame + 0.5) / _rate, 0));
    }

    /// <summary>The knob is the hand's: the window is not put back to a value from before it.</summary>
    private void LetGo() => _sent = Now = double.NaN;

    private void Say(double value)
    {
        if (value == _sent) return;
        Now = value;
        // A plug-in that is off is not run: values would only pile up in front of it.
        if (Bypassed && Plugin is { Watched: false }) { _sent = double.NaN; return; }
        _sent = value;
        if (Native is { } native) native.Set(Id, value);
        else Plugin?.QueueProcessorParameter(Id, value);
    }

    /// <summary>
    /// The curve of the arrangement before, when it is the same on the same device: this one goes on from it, so an edit
    /// elsewhere does not turn a knob back that was turned by hand while stopped. UI thread, before the audio thread has this one.
    /// </summary>
    public void GoOnFrom(LiveCurveState old)
    {
        if (Owner != old.Owner || Device != old.Device || Id != old.Id || Bypassed != old.Bypassed || !ReferenceEquals(Plugin, old.Plugin) || !ReferenceEquals(Native, old.Native)) return;
        if (_made.Step != old._made.Step || !_made.Times.SequenceEqual(old._made.Times) || !_made.Values.SequenceEqual(old._made.Values) || !_made.Holds.SequenceEqual(old._made.Holds)) return;
        _before = old;
        Shown = old.Shown;
    }

    /// <summary>On the audio thread, as the new arrangement starts: where the curve before it had got to.</summary>
    public void TakeOver()
    {
        if (_before is not { } old) return;
        _before = null;
        old.TakeOver();
        _rest = old._rest;
        Now = old.Now;
    }

    /// <summary>The value goes out again although the curve stands still: the transport jumped, or the plug-in's knob was moved by something else.</summary>
    public void Again() => Volatile.Write(ref _again, 1);
}
