using Avalonia.Threading;
using HSAssist.Core.Automation;
using HSAssist.Plugins;
using HSAssist.Server;

namespace HSAssist.Desktop.Timeline;

/// <summary>
/// Knobs turned in a plug-in's own window. On a track that shows its automation (A) the knob's parameter comes up on the
/// track (<see cref="KnobFocus"/>: one of those a gesture turns; the others only remember it), and while the song plays what the hand does is recorded into its curve, written once when it lets go (one undo).
/// On other tracks a hand on an automated knob overrides its curve, as it does everywhere in the app.
/// </summary>
public sealed class KnobMoves : IDisposable
{
    private sealed class Turn
    {
        public required string Label;
        /// <summary>The curve before the hand came (null: none).</summary>
        public DeviceCurve? Curve;
        public required AutomationTake Take;
        /// <summary>Whether the track shows its automation: else nothing is recorded.</summary>
        public bool Shown;
        /// <summary>The hand took the knob from its curve.</summary>
        public bool Overrides;
    }

    private readonly Studio _studio;
    private readonly TimelinePanel _timeline;
    private readonly Dictionary<(string Lane, string Key), Turn> _turns = [];
    private readonly KnobFocus _focus = new();
    private readonly DispatcherTimer _settle;

    public KnobMoves(Studio studio, TimelinePanel timeline)
    {
        (_studio, _timeline) = (studio, timeline);
        _settle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(KnobFocus.Wait) };
        _settle.Tick += (_, _) => { if (_focus.Settle(Environment.TickCount64) is { } pick) Show(pick); if (!_focus.Pending) _settle.Stop(); };
        studio.Plugins.KnobMoved += OnMoved;
        studio.Plugins.KnobsSet += OnSet;
    }

    public void Dispose()
    {
        _settle.Stop();
        _studio.Plugins.KnobMoved -= OnMoved;
        _studio.Plugins.KnobsSet -= OnSet;
    }

    // A click that set a few (an equaliser's band): the one that stands for them comes up; nothing is recorded or overridden.
    private void OnSet(string project, KnobsSet set) => Dispatcher.UIThread.Post(() => { if (_studio.Project?.OutDir == project) Set(set); });
    internal void Set(KnobsSet set) { if (set.Shown is { } move && _focus.Moved(move, Environment.TickCount64) is { } pick) Show(pick); }

    /// <summary>The lane goes to the control, at the value it has.</summary>
    private void Show(KnobFocus.Pick pick)
    {
        if (_studio.Project is not { } p || ChainEndpoints.Find(Chains.Read(p).Of(pick.Lane), pick.Move.Device) is not { } device || pick.Lane.StartsWith("group:", StringComparison.Ordinal)) return;
        _timeline.ShowKnob(pick.Lane, pick.Key, new($"{device.Name}: {pick.Move.Title}", pick.Move.Points.Count > 0 ? pick.Move.Points[^1].Value : pick.Move.From, pick.Move.Steps));
    }

    private void OnMoved(string project, KnobMove move) => Dispatcher.UIThread.Post(() => { if (_studio.Project?.OutDir == project) Moved(move); });

    /// <summary>What a knob did since the last of these for it (on the UI thread).</summary>
    public void Moved(KnobMove move)
    {
        if (_studio.Project is not { } p) return;
        string key = $"{move.Device}:{move.Parameter}";
        var at = (move.Lane, key);
        if (move.Began) Begin(p, move, key);
        if (_focus.Moved(move, Environment.TickCount64) is { } pick) Show(pick);
        if (_focus.Pending) _settle.Start();
        if (!_turns.TryGetValue(at, out var turn)) return;
        if (move.Points.Count > 0 && turn.Shown)
        {
            // Only what the mouse did: a plug-in may report values it moves by itself.
            foreach (var point in move.ByHand ? move.Points : [])
                if (point.Time is { } time) turn.Take.Add(time, point.Value, _studio.Loop);
            _timeline.FollowKnob(move.Lane, key, new(turn.Label, move.Points[^1].Value, move.Steps), turn.Take.Empty ? null : turn.Take.Into(turn.Curve?.Points ?? []));
        }
        if (!move.Ended) return;
        _turns.Remove(at);
        if (turn.Overrides) _studio.History.LetGo(move.Lane, move.Device);
        if (turn.Shown && !turn.Take.Empty) Record(p, move, key, turn);
    }

    private void Begin(ProjectSession p, KnobMove move, string key)
    {
        _turns.Remove((move.Lane, key));
        if (ChainEndpoints.Find(Chains.Read(p).Of(move.Lane), move.Device) is not { } device) return;
        // Turned along by the plug-in while a hand is on another knob (linked ones): not what is shown.
        if (!move.ByHand && _turns.Count > 0) return;
        var file = AutomationEndpoints.Read(p);
        var curve = file.Devices.GetValueOrDefault(move.Lane)?.GetValueOrDefault(key);
        string overrideKey = AutomationFile.DeviceKeyOf(move.Lane, key), label = $"{device.Name}: {move.Title}";
        bool plays = curve is not null && !file.Overridden.Contains(overrideKey), shown = _timeline.ShowsAutomation(move.Lane);
        if (shown && !move.Automatable) { _studio.Say($"{label} cannot be automated: the plug-in does not allow it.", info: true); return; }
        _turns[(move.Lane, key)] = new Turn { Label = label, Curve = curve, Take = new(move.From, move.Steps), Shown = shown, Overrides = !shown && plays && move.ByHand };
        if (shown)
        {
            if (plays && move.Points.All(x => x.Time is null)) _studio.Say($"{label} goes back to its curve when the song plays or the playhead moves. Turn it while playing to record.", info: true);
        }
        else if (plays && move.ByHand)
        {
            _studio.History.WithSettings(move.Lane, move.Device, () => AutomationEndpoints.SetOverride(p, overrideKey, true));
            _studio.Changed();
            _studio.Say($"{label}: automation overridden.", info: true);
        }
    }

    private void Record(ProjectSession p, KnobMove move, string key, Turn turn)
    {
        _studio.History.WithSettings(move.Lane, move.Device, () => AutomationEndpoints.Change(p, file =>
        {
            // The curve as it is now: it may have been edited meanwhile.
            var old = file.Devices.GetValueOrDefault(move.Lane)?.GetValueOrDefault(key);
            double step = move.Steps > 0 ? AutomationFile.StepFor(move.Steps) : Math.Min(old?.Step ?? AutomationFile.RecordedStep, AutomationFile.RecordedStep);
            file.SetDevice(move.Lane, key, new DeviceCurve(turn.Take.Into(old?.Points ?? []), step, old?.Label ?? turn.Label, old?.Default ?? move.From));
            file.SetOverride(AutomationFile.DeviceKeyOf(move.Lane, key), false);
            return true;
        }));
        _timeline.KnobRecorded(move.Lane, key);
        _studio.Changed();
        _studio.Say($"Recorded {turn.Label}.", info: true);
    }
}
