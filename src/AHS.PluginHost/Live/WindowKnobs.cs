using AHS.Plugins;
using NAudio.Vst3;

namespace AHS.PluginHost.Live;

/// <summary>
/// The knobs of a live plug-in's own window, both ways: automation turns them as it plays, and a hand on one is told to the
/// app (<see cref="KnobMove"/>) while its curve lets go. Runs on the host's UI thread (<see cref="Tick"/>, about 30 times a
/// second); a plug-in may report its edits from any thread.
/// </summary>
internal sealed class WindowKnobs(string lane, string device, WindowKnobs.IWindow window)
{
    /// <summary>What it needs of the plug-in and the playback.</summary>
    internal interface IWindow
    {
        /// <summary>A parameter's name, steps and value now; null: there is none, or it is not one to turn (read-only, bypass).</summary>
        (string Title, int Steps, bool Automatable, double Value)? Knob(uint id);
        /// <summary>The window shows a value (the sound is not touched).</summary>
        void Show(uint id, double value);
        /// <summary>The song time heard now, or null while stopped.</summary>
        double? Heard { get; }
        /// <summary>The curves playing on the device.</summary>
        IReadOnlyList<LiveCurveState> Curves { get; }
        /// <summary>A running clock, ms.</summary>
        long Now { get; }
        void Send(KnobMove move);
        /// <summary>Several knobs were set at once: none of them was turned.</summary>
        void Send(KnobsSet set);
    }

    /// <summary>
    /// More knobs than this moving at once with no hand left on them are a preset loading; so are fewer with a switch among them
    /// (an equaliser's band being added: used, frequency and gain in one click). A drag still holds its knobs.
    /// </summary>
    internal const int Together = 4;
    /// <summary>More than this at once is no drag either.</summary>
    internal const int MostHeld = 16;
    /// <summary>A plug-in that says only the new values, not when the mouse is down: the move is over after this long, ms.</summary>
    internal const int Quiet = 300;
    /// <summary>After the hand is off, the curve waits at most so long for the arrangement with what was recorded, ms.</summary>
    internal const int Grace = 1000;

    private sealed class Hand
    {
        public bool ByHand, Began, Off, Ignored;
        public (string Title, int Steps, bool Automatable, double Value)? Knob;
        public double From = double.NaN;
        public long Last;
        /// <summary>Which came first.</summary>
        public readonly long Order = Interlocked.Increment(ref _order);
        private static long _order;
        public List<KnobPoint> Points = [];
    }

    private readonly object _lock = new();
    private readonly Dictionary<uint, Hand> _hands = [];
    private readonly Dictionary<uint, (LiveCurveState Curve, long At)> _letGo = [];
    /// <summary>The value each knob was left at, for a move that comes without saying where it started.</summary>
    private readonly Dictionary<uint, double> _left = [];
    /// <summary>The knobs a hand turned, until a curve moves them again.</summary>
    private readonly HashSet<uint> _turned = [];
    private readonly int _thread = Environment.CurrentManagedThreadId;
    private bool _showing;
    private bool OnUi => Environment.CurrentManagedThreadId == _thread;

    /// <summary>The plug-in says the mouse took hold of a knob, or let go of it.</summary>
    public void Held(uint id, bool held)
    {
        if (_showing && OnUi) return;
        var knob = held && OnUi ? window.Knob(id) : null;
        lock (_lock)
        {
            bool known = _hands.TryGetValue(id, out var hand);
            if (!held) { if (known) hand!.Off = true; return; }
            // Taken again before the end of the last move was told: one move.
            if (!known) _hands[id] = hand = new() { Knob = knob, From = knob?.Value ?? CurveNow(id), Last = window.Now };
            hand!.Off = false;
            hand.ByHand = true;
        }
    }

    /// <summary>The plug-in says a knob has a new value.</summary>
    public void Moved(uint id, double value)
    {
        if (_showing && OnUi) return;
        var point = new KnobPoint(window.Heard, Math.Clamp(value, 0, 1));
        lock (_lock)
        {
            if (!_hands.TryGetValue(id, out var hand)) _hands[id] = hand = new() { From = CurveNow(id) };
            hand.Last = window.Now;
            if (hand is { ByHand: true, Ignored: false })
            {
                _turned.Add(id);
                foreach (var c in window.Curves) if (c.Id == id) c.Held = true;      // at once, or the two pull at the knob
            }
            // The mouse moves faster than the song's time does: the last value of each moment.
            if (hand.Points.Count > 0 && hand.Points[^1].Time == point.Time) hand.Points[^1] = point; else hand.Points.Add(point);
        }
    }

    /// <summary>Where the knob's curve has it (NaN: no curve, or it has said nothing yet), before a hand takes it.</summary>
    private double CurveNow(uint id)
    {
        foreach (var c in window.Curves) if (c.Id == id) return c.Now;
        return double.NaN;
    }

    // The plug-in is asked and told outside the lock: it may be waiting in Moved on a thread of its own.
    public void Tick()
    {
        var curves = window.Curves;
        long now = window.Now;
        double? heard = window.Heard;
        List<KnobMove> moves = [];
        KnobsSet? together = null;
        uint[] unknown;
        lock (_lock)
        {
            // Without the mouse, a knob that a curve moves is only answering it.
            foreach (var id in _hands.Where(h => !h.Value.ByHand && curves.Any(c => c.Id == h.Key)).Select(h => h.Key).ToList()) _hands.Remove(id);
            unknown = [.. _hands.Where(h => h.Value.Knob is null).Select(h => h.Key)];
        }
        var knobs = unknown.ToDictionary(id => id, window.Knob);
        lock (_lock)
        {
            foreach (var (id, knob) in knobs)
                if (_hands.TryGetValue(id, out var hand)) { hand.Knob = knob; hand.Ignored |= knob is null; }
            var starting = _hands.Where(h => !h.Value.Began && !h.Value.Ignored && h.Value.Points.Count > 0).ToList();
            var free = starting.Where(h => h.Value.Off || !h.Value.ByHand).ToList();
            bool set = free.Count > Together || free.Count > 1 && free.Any(h => h.Value.Knob is { Steps: > 0 });
            if (set || starting.Count > MostHeld)
            {
                // A click that sets a few, not a preset: the first that slides stands for them.
                var first = free.Count <= Together && starting.Count <= MostHeld ? free.OrderBy(h => h.Value.Order).FirstOrDefault(h => h.Value is { ByHand: true, Knob: { Steps: 0, Automatable: true } }) : default;
                together = new(lane, device, first.Value is { Knob: { } shown } few
                    ? new(lane, device, first.Key, shown.Title, shown.Steps, shown.Automatable, true, true, true, double.IsNaN(few.From) ? few.Points[0].Value : few.From, [few.Points[^1]]) : null);
                foreach (var (id, hand) in starting.Count > MostHeld ? starting : free)
                {
                    hand.Ignored = true;
                    // The plug-in is at the new values now: the curve says its own again.
                    foreach (var c in curves.Where(c => c.Id == id)) { c.Again(); c.Shown = double.NaN; }
                }
            }
            foreach (var (id, hand) in _hands.ToList())
            {
                bool over = hand.Off || !hand.ByHand && now - hand.Last >= Quiet;
                if (hand.Ignored || !hand.Began && hand.Points.Count == 0)
                {
                    hand.Points = [];
                    if (over) _hands.Remove(id);
                    continue;
                }
                if (hand.Points.Count > 0 || over)
                {
                    var points = hand.Points;
                    if (double.IsNaN(hand.From)) hand.From = _left.TryGetValue(id, out double before) ? before : points[0].Value;
                    double last = points.Count > 0 ? points[^1].Value : _left.GetValueOrDefault(id, hand.From);
                    // It was held at its last value until here.
                    if (over && heard is { } end && (points.Count == 0 || points[^1].Time is { } t && t < end)) points.Add(new(end, last));
                    var (title, steps, automatable, _) = hand.Knob!.Value;
                    moves.Add(new(lane, device, id, title, steps, automatable, !hand.Began, over, hand.ByHand, hand.From, points));
                    _left[id] = last;
                    hand.Points = [];
                    hand.Began = true;
                }
                if (!over) continue;
                _hands.Remove(id);
                if (curves.FirstOrDefault(c => c.Id == id) is { } waiting) _letGo[id] = (waiting, now);
            }
        }
        foreach (var curve in curves)
        {
            bool hold;
            lock (_lock) hold = _hands.TryGetValue(curve.Id, out var on) && on is { Began: true, ByHand: true };
            if (!hold && _letGo.TryGetValue(curve.Id, out var waits))
            {
                if (ReferenceEquals(waits.Curve, curve) && now - waits.At < Grace) hold = true; else _letGo.Remove(curve.Id);
            }
            if (curve.Held != hold) { curve.Held = hold; curve.Shown = double.NaN; }
            double value = curve.Now;
            if (hold || double.IsNaN(value) || value == curve.Shown) continue;
            _showing = true;
            try { window.Show(curve.Id, value); }
            finally { _showing = false; }
            curve.Shown = value;
            lock (_lock) _turned.Remove(curve.Id);
        }
        foreach (var move in moves) window.Send(move);
        if (together is not null) window.Send(together);
    }

    /// <summary>A knob's curve is deleted, and it goes back to this value. False: a hand turned it since the curve moved it last, or has it now, and it stays.</summary>
    public bool Returns(uint id, double value)
    {
        lock (_lock)
        {
            if (_turned.Contains(id) || _hands.TryGetValue(id, out var hand) && hand is { ByHand: true, Ignored: false }) return false;
            _left[id] = value;
            return true;
        }
    }

    /// <summary>The window closes: whatever is held is let go.</summary>
    public void Close()
    {
        lock (_lock) foreach (var hand in _hands.Values) hand.Off = true;
        Tick();
        _letGo.Clear();
        foreach (var curve in window.Curves) curve.Held = false;
    }
}

/// <summary>The knobs of an open editor window, on the live engine's own instance of its plug-in.</summary>
internal sealed class EditorKnobs : WindowKnobs.IWindow, IDisposable
{
    private readonly LiveEngine _engine;
    private readonly LoadedPlugin _loaded;
    private readonly string _lane, _device;
    private readonly Action<KnobMove> _send;
    private readonly Action<KnobsSet>? _sendSet;
    private readonly WindowKnobs _knobs;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 33 };

    private Vst3Plugin Plugin => _loaded.Plugin;

    public EditorKnobs(LiveEngine engine, LoadedPlugin loaded, string lane, string device, Action<KnobMove> send, Action<KnobsSet>? sendSet = null)
    {
        (_engine, _loaded, _lane, _device, _send, _sendSet) = (engine, loaded, lane, device, send, sendSet);
        _knobs = new(lane, device, this);
        Plugin.ControlHeld += _knobs.Held;
        Plugin.ControlMoved += _knobs.Moved;
        _timer.Tick += Tick;
        _timer.Start();
        // What it reported while it had no window.
        Tick(() => Plugin.ShowReported());
    }

    private void Tick(object? sender, EventArgs e) => Tick(() =>
    {
        _engine.Settle(Plugin);
        _knobs.Tick();
        Plugin.ShowReported();
    });

    private void Tick(Action follow)
    {
        using var following = Trail.Record.In(HostStep.Knobs, _loaded.Number);
        try { follow(); }
        catch (Exception x) when (x is not OutOfMemoryException) { HostLog.Line($"following the knobs of {_lane}/{_device} failed: {x.Message}"); }
    }

    public (string Title, int Steps, bool Automatable, double Value)? Knob(uint id) =>
        Plugin.Parameters.TryGetById(id, out var p) && p is { IsReadOnly: false, IsBypass: false, IsProgramChange: false } ? (p.Title ?? "", p.StepCount, p.CanAutomate, p.NormalizedValue) : null;
    public void Show(uint id, double value) => Plugin.ShowParameter(id, value);
    public double? Heard => _engine.Heard;
    public IReadOnlyList<LiveCurveState> Curves => _engine.CurvesOf(_lane, _device);
    public long Now => Environment.TickCount64;
    public void Send(KnobMove move) => _send(move);
    public void Send(KnobsSet set) => _sendSet?.Invoke(set);

    public bool Returns(uint id, double value) => _knobs.Returns(id, value);

    /// <summary>Before the plug-in's view goes.</summary>
    public void Dispose()
    {
        _timer.Dispose();
        Plugin.ControlHeld -= _knobs.Held;
        Plugin.ControlMoved -= _knobs.Moved;
        try { _knobs.Close(); }
        catch (Exception x) when (x is not OutOfMemoryException) { HostLog.Line($"letting go of the knobs of {_lane}/{_device} failed: {x.Message}"); }
    }
}
