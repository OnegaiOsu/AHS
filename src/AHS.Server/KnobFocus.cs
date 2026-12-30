using HSAssist.Plugins;

namespace HSAssist.Server;

/// <summary>
/// Which control a track's automation goes to when a hand turns something in a plug-in's window or in its unfolded card. One
/// gesture may take several at once (an equaliser's dot moves its frequency and gain): the first that slides is the one, and it
/// stays until the hand has been off for a moment; a switch only when nothing that slides comes with it. Values a plug-in
/// changes without a hand on them never count. No UI: told what happened and the time, it says what to show.
/// </summary>
public sealed class KnobFocus
{
    /// <summary>Holds that follow each other this closely are one gesture, ms.</summary>
    public const int Linger = 150;
    /// <summary>A switch waits this long for something that slides, ms.</summary>
    public const int Wait = 80;

    /// <summary>A control to show: its lane, its key ("device:parameter"), and the move that took hold of it.</summary>
    public sealed record Pick(string Lane, string Key, KnobMove Move);

    private readonly HashSet<(string Lane, string Key)> _held = [];
    private bool _chosen;
    private (Pick Pick, long Since)? _switch;
    private long _last = long.MinValue / 2;

    /// <summary>A switch is waiting: ask <see cref="Settle"/> after <see cref="Wait"/>.</summary>
    public bool Pending => _switch is not null;

    /// <summary>What a knob did. Returns the control to go to now, if this decides it.</summary>
    public Pick? Moved(KnobMove move, long now)
    {
        if (!move.ByHand) return null;
        var at = (move.Lane, Key: $"{move.Device}:{move.Parameter}");
        Pick? show = null;
        if (move.Began)
        {
            if (_held.Count == 0 && now - _last > Linger) { _chosen = false; _switch = null; }
            _held.Add(at);
            if (!_chosen && move.Automatable)
            {
                var pick = new Pick(move.Lane, at.Key, move);
                if (move.Steps == 0) { show = pick; _chosen = true; _switch = null; }
                else _switch ??= (pick, now);
            }
        }
        if (move.Ended) _held.Remove(at);
        _last = now;
        return show;
    }

    /// <summary>The switch that waited, once nothing that slides came.</summary>
    public Pick? Settle(long now)
    {
        if (_switch is not { } waiting || now - waiting.Since < Wait) return null;
        _switch = null;
        _chosen = true;
        return waiting.Pick;
    }
}
