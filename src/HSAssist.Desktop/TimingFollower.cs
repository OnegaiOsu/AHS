using Avalonia.Threading;
using HSAssist.Core.Beats;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>
/// Keeps an eye on the map's timing for the open project: when it opens, when the app gets the focus back and before an export,
/// the difficulty is read again and compared. Nothing moves until the user says so; then it is one undo step, loop included.
/// </summary>
public sealed class TimingFollower
{
    private readonly Studio _studio;
    private readonly Timeline.Editing _editing;
    private readonly Action _applied;
    /// <summary>The loop as it stood on each side of an update (it is not in a file, so undo looks here).</summary>
    private readonly List<LoopMove> _loops = [];
    private sealed record LoopMove(TimingMap? Before, Timeline.Span LoopBefore, TimingMap After, Timeline.Span LoopAfter);
    private TimingMap? _timing;
    private int _asked;

    public TimingFollower(Studio studio, Timeline.Editing editing, Action applied)
    {
        _studio = studio;
        _editing = editing;
        _applied = applied;
        _timing = studio.Project?.Timing;
        studio.ProjectChanged += FollowUndo;
    }

    public void Stop() => _studio.ProjectChanged -= FollowUndo;

    /// <summary>The map and the project as last compared, and what an update would move.</summary>
    public TimingCheck State { get; private set; } = new(TimingState.Same);
    public TimingPlan? Plan { get; private set; }
    /// <summary>The hits an update could not place for certain, until they are dismissed.</summary>
    public IReadOnlyList<HitToCheck> ToCheck { get; private set; } = [];
    public event Action? Changed;

    /// <summary>Compares again, beside the window (the map is read from disk).</summary>
    public void Look()
    {
        if (_studio.Project is not { } p) return;
        int asked = ++_asked;
        _ = Task.Run(() =>
        {
            try
            {
                var state = TimingUpdate.Check(p);
                Dispatcher.UIThread.Post(() => { if (asked == _asked && _studio.Project == p) Show(p, state); });
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException or IOException) { App.Trace($"timing: {e.Message}"); }
        });
    }

    /// <summary>Compares now, for an export about to start.</summary>
    public TimingCheck LookNow()
    {
        if (_studio.Project is not { } p) return State;
        _asked++;
        var state = TimingUpdate.Check(p);
        Show(p, state);
        return state;
    }

    private void Show(ProjectSession p, TimingCheck state)
    {
        if (state.State == TimingState.Same && State.State == TimingState.Same) return;
        // Worked out here, between two edits: beside the window an edit could change the hits under it.
        (State, Plan) = (state, state is { State: TimingState.Changed, Next: { } next } ? TimingUpdate.Plan(p, next) : null);
        Changed?.Invoke();
    }

    /// <summary>Takes the map's red lines as they are now.</summary>
    public void Update()
    {
        if (LookNow() is { State: TimingState.Changed, Next: { } next }) Take(next);
        else _studio.Say("The timing is the map's already.", info: true);
    }

    /// <summary>Follows this difficulty from now on.</summary>
    public void Follow(string osuFile)
    {
        if (_studio.Project is not { } p) return;
        try { Take(TimingUpdate.From(p, osuFile)); }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { _studio.Say(e.Message); }
    }

    /// <summary>Another audio offset: the grid and the hits on it move against the song.</summary>
    public void Offset(double ms)
    {
        if (_studio.Project?.Timing is { } now) Take(now with { AudioOffsetMs = ms });
    }

    private void Take(TimingMap next)
    {
        if (_studio.Project is not { } p) return;
        if (_studio.IsRecording) { _studio.Say("Stop recording first, then update the timing.", info: true); return; }
        var before = p.Timing;
        var loop = _editing.Loop;
        bool on = _editing.LoopOn;
        try
        {
            TimingPlan? plan = null;
            string? backup = null;
            _studio.History.Join(() => (plan, backup) = TimingUpdate.Apply(p, next));
            if (plan is null) return;
            _timing = p.Timing;
            if (loop is { } l && !plan.Match.Same)
            {
                var moved = new Timeline.Span(Math.Max(0, plan.Match.Move(l.Start)), plan.Match.Move(l.End));
                _loops.Add(new(before, l, p.Timing!, moved));
                _editing.SetLoop(moved, on);
            }
            _studio.Midi.Reload();
            _editing.Select(null, null);
            _editing.PickedPoints = null;
            _studio.Changed();
            (State, Plan) = (new(TimingState.Same), null);
            ToCheck = plan.ToCheck;
            _editing.HitsToCheck = [.. ToCheck.Select(c => (c.Lane, c.Time))];
            _studio.Say(Said(plan), info: true, reveal: backup);
            Changed?.Invoke();
            _applied();
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException) { _studio.Say(e.Message); }
    }

    private static string Said(TimingPlan plan)
    {
        string text = plan.Moves ? $"Timing updated: {plan.Moving}, by {plan.LargestMs:0.#} ms at most." : "Timing updated: nothing had to move.";
        if (plan.LoopsToCheck.Count > 0) text += $" Check the looped MIDI clip{(plan.LoopsToCheck.Count == 1 ? "" : "s")} ({string.Join(", ", plan.LoopsToCheck)}): the tempo changes inside.";
        if (plan.Unfrozen.Count > 0) text += $" No longer frozen: {string.Join(", ", plan.Unfrozen)}.";
        return text;
    }

    /// <summary>The hits to check were looked at.</summary>
    public void Checked()
    {
        ToCheck = [];
        _editing.HitsToCheck = [];
        Changed?.Invoke();
    }

    /// <summary>An undo or redo put another timing back: the loop goes with it, and what was to check no longer is.</summary>
    private void FollowUndo()
    {
        var now = _studio.Project?.Timing;
        if (ReferenceEquals(now, _timing) || Same(now, _timing)) { _timing = now; return; }
        var was = _timing;
        _timing = now;
        // Only a loop that was not moved since.
        if (_loops.FindLast(l => Same(l.After, was) && Same(l.Before, now)) is { } back) { if (_editing.Loop == back.LoopAfter) _editing.SetLoop(back.LoopBefore, _editing.LoopOn); }
        else if (_loops.FindLast(l => Same(l.Before, was) && Same(l.After, now)) is { } again && _editing.Loop == again.LoopBefore) _editing.SetLoop(again.LoopAfter, _editing.LoopOn);
        if (ToCheck.Count > 0) Checked();
        Look();
    }

    private static bool Same(TimingMap? a, TimingMap? b) =>
        a is null || b is null ? a is null && b is null : a.AudioOffsetMs == b.AudioOffsetMs && a.OsuFile == b.OsuFile && TimingUpdate.SameLines(a.RedLines, b.RedLines);
}
