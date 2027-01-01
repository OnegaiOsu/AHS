namespace AHS.Server.Playback;

/// <summary>What is heard now.</summary>
internal enum Heard { Nothing, Song, Sample }

/// <summary>What the plug-in host has of the open project.</summary>
internal enum Held
{
    /// <summary>None of it: not loaded yet, or gone with another host, another rate or a render.</summary>
    Nothing,
    /// <summary>It is on its way there.</summary>
    Loading,
    /// <summary>It could not be loaded: tried again when something changed, or after a while.</summary>
    Failed,
    /// <summary>It has it.</summary>
    Loaded,
    /// <summary>The output runs at another rate by itself (the driver's changed): what was loaded is gone, and the song with it.</summary>
    Moved,
    /// <summary>A render has the host: nothing plays or loads until it is done.</summary>
    Render,
}

/// <summary>What follows when the host went down while the song played.</summary>
internal enum Return
{
    None,
    /// <summary>It is started and loaded again, and the song goes on where it was.</summary>
    Coming,
    /// <summary>It went down again as it was loaded. Once more would end the same way, unless the plug-in that did it is left out: which one it was is told in a moment.</summary>
    Fell,
    /// <summary>Playback stopped.</summary>
    GivenUp,
}

/// <summary>
/// What playback is doing: what is heard, what the host has been given, and what follows when it goes down. It is known and changed
/// here only, under a lock that is held for a moment and never over a call, so Stop never waits. The calls to the host are
/// <see cref="NativeEngine"/>'s; it loads and starts under a lock of its own, so one load ends before the next begins.
/// </summary>
/// <param name="clock">The time (the tests).</param>
internal sealed class PlayState(Func<DateTime>? clock = null)
{
    /// <summary>A plug-in that takes the host down every time stops playback after so many, not in a loop forever.</summary>
    public const int MostReturns = 3;
    /// <summary>After playing on for so long, another crash is a first one.</summary>
    public static readonly TimeSpan InARow = TimeSpan.FromSeconds(60);
    /// <summary>So long it is waited for word of which plug-in took the host down.</summary>
    public static readonly TimeSpan WhyTakes = TimeSpan.FromSeconds(10);
    /// <summary>What could not be loaded is tried again after this, also when nothing changed.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(3);
    /// <summary>A crash is said to have been so much later than the load it ended, at most.</summary>
    private static readonly TimeSpan ToldLate = TimeSpan.FromSeconds(3);

    private readonly object _lock = new();
    private readonly Func<DateTime> _now = clock ?? (() => DateTime.UtcNow);

    // ---- What is heard ------------------------------------------------------------------------------

    private Heard _heard;
    private string? _tag;
    /// <summary>The host the song was started in. While another one runs, the song has not ended: it is still to be started there.</summary>
    private int _playsIn;
    /// <summary>Counts Stops (a Play still loading when one comes does not start) and every change of what is heard (a status asked before it is old).</summary>
    private int _stops, _changes;
    private int _tickets;
    private double _position, _playhead;
    /// <summary>Since when nothing is heard (null: something is, or the output was opened for it).</summary>
    private DateTime? _quietSince;

    /// <summary>The song plays, or is about to again after a crash.</summary>
    public bool Playing { get { lock (_lock) return _heard == Heard.Song; } }
    public (Heard What, string? Tag) Now { get { lock (_lock) return (_heard, _tag); } }
    /// <summary>Where the song was last seen.</summary>
    public double Position { get { lock (_lock) return _position; } }
    /// <summary>Where the playhead stands while nothing plays, seconds.</summary>
    public double Playhead { get { lock (_lock) return _playhead; } set { lock (_lock) _playhead = value; } }
    public int Stops { get { lock (_lock) return _stops; } }
    public int Changes { get { lock (_lock) return _changes; } }

    /// <summary>Nothing has been heard for so long (null: something is, or is about to be).</summary>
    public TimeSpan? QuietFor { get { lock (_lock) return _heard == Heard.Nothing && _quietSince is { } since ? _now() - since : null; } }

    /// <summary>The next place in the order Play and Stop are pressed in.</summary>
    public NativeEngine.Ticket Ask() { lock (_lock) return new(_stops, ++_tickets); }
    /// <summary>A Stop or a newer Play came after it.</summary>
    public bool Outdated(NativeEngine.Ticket t) { lock (_lock) return _stops != t.Stops || _tickets != t.Number; }

    /// <summary>The song was started in this host. False: Stop came meanwhile, and it is to be stopped there again.</summary>
    /// <param name="stops"><see cref="Stops"/> when it was asked for.</param>
    public bool Started(double from, int host, int stops)
    {
        lock (_lock)
        {
            _changes++;
            if (_stops != stops) return false;
            (_heard, _tag, _playsIn, _position, _quietSince) = (Heard.Song, null, host, from, null);
            if (_return == Return.Coming) (_return, _backAt) = (Return.None, _now());
            return true;
        }
    }

    /// <summary>A sample is heard in place of the song.</summary>
    public void StartedSample(string tag, int stops)
    {
        lock (_lock)
        {
            End();
            if (_stops == stops) (_heard, _tag) = (Heard.Sample, tag);
        }
    }

    /// <summary>Stop: from here on, no Play asked for before starts.</summary>
    public void Stop()
    {
        lock (_lock)
        {
            _stops++;
            End();
        }
    }

    /// <summary>The output was opened for something that did not start, or has nothing more to play.</summary>
    public void Quiet() { lock (_lock) if (_heard != Heard.Song) _quietSince = _now(); }

    /// <summary>Nothing is heard, and nothing is waited for that would go on.</summary>
    private void End()
    {
        _changes++;
        (_heard, _tag, _quietSince) = (Heard.Nothing, null, _now());
        if (_return != Return.GivenUp) _return = Return.None;
    }

    /// <summary>What the host says it is doing.</summary>
    /// <param name="host">Which one it is.</param>
    /// <param name="changes"><see cref="Changes"/> when it was asked: of what was heard before that it says nothing.</param>
    public void Answered(bool playing, bool previewing, double position, int rate, int host, int changes)
    {
        lock (_lock)
        {
            if (_held == Held.Render || changes != _changes) return;
            if (playing) _position = position;
            bool moved = rate > 0 && _rate > 0 && rate != _rate;
            if (moved) _held = Held.Moved;
            // By itself: only the host the song was started in can say so, and not of a song that went with the old rate.
            if (_heard == Heard.Song && !playing && !moved && host == _playsIn || _heard == Heard.Sample && !previewing) End();
        }
    }

    // ---- What the host has ----------------------------------------------------------------------------

    private Held _held;
    /// <summary>What that was made of, and what of the mix is in it.</summary>
    private string _made = "", _mix = "";
    private int _host, _rate;
    private bool _open, _onlyWindows;
    /// <summary>When the last load began and ended, whether the host went down over it, and whether a plug-in was left out since it began.</summary>
    private DateTime _loadFrom, _loadEnd;
    private bool _fell, _without;

    public Held Held { get { lock (_lock) return _held; } }
    public bool Rendering => Held == Held.Render;
    /// <summary>The host the output was opened in (its number).</summary>
    public int Host { get { lock (_lock) return _host; } }
    /// <summary>The song plays, and was started in another host than this one.</summary>
    public bool PlaysElsewhere(int host) { lock (_lock) return _heard == Heard.Song && _playsIn != host; }
    /// <summary>The rate the output was opened at (0: it never was).</summary>
    public int Rate { get { lock (_lock) return _rate; } }
    /// <summary>The output is open: it has been, and was not let go since.</summary>
    public bool OutputOpen { get { lock (_lock) return _open; } }
    /// <summary>What of the mix is in what the host has (empty: it has none of ours).</summary>
    public string Mix { get { lock (_lock) return _mix; } }
    /// <summary>An export has the memory: of the plug-ins, only those with an open window are loaded. The next Play, note or window loads the others again, and so does the end of the export.</summary>
    public bool OnlyWindows { get { lock (_lock) return _onlyWindows; } set { lock (_lock) _onlyWindows = value; } }

    /// <summary>The host has what is made of this.</summary>
    public bool Has(string made) { lock (_lock) return _held == Held.Loaded && _made == made; }
    /// <summary>It could not be loaded a moment ago.</summary>
    public bool JustFailed(string made) { lock (_lock) return _held == Held.Failed && _made == made && _now() - _loadEnd < RetryAfter; }

    /// <summary>The output is being opened for something to be heard: it is not let go meanwhile.</summary>
    public void Opening() { lock (_lock) _quietSince = null; }

    /// <summary>The output is open. False: what the host had is gone, as it is another host or runs at another rate.</summary>
    public bool Opened(int rate, int host)
    {
        lock (_lock)
        {
            bool same = _held != Held.Moved && rate == _rate && host == _host;
            (_rate, _host, _open) = (rate, host, true);
            if (same) return true;
            _changes++;                 // a status from before is about the other one
            Forget();
            return false;
        }
    }

    /// <summary>The output was let go: other programs can use it.</summary>
    public void Released() { lock (_lock) _open = false; }

    private void Forget() => (_held, _made, _mix) = (Held.Nothing, "", "");

    /// <summary>An arrangement is built and sent.</summary>
    public void Loading()
    {
        lock (_lock)
        {
            Forget();
            (_held, _loadFrom, _fell, _without) = (Held.Loading, _now(), false, false);
        }
    }

    /// <summary>The host has it.</summary>
    /// <param name="made">What it was made of, as that was before it was built: an edit during the load is one after it.</param>
    public void HasLoaded(string made, string mix)
    {
        lock (_lock)
        {
            _loadEnd = _now();
            // It runs at another rate since: what was sent is of no use.
            if (_held == Held.Loading) (_held, _made, _mix) = (Held.Loaded, made, mix);
        }
    }

    /// <summary>The host does not have it.</summary>
    /// <param name="fell">It went down over it.</param>
    public void HasNotLoaded(string made, bool fell)
    {
        lock (_lock)
        {
            _loadEnd = _now();
            _fell = fell;
            if (_held == Held.Loading) (_held, _made) = (Held.Failed, made);
            if (fell && _return == Return.Coming && !_without) _return = Return.Fell;
        }
    }

    /// <summary>The load that failed can be done again at once: a plug-in was left out since it began. Asked once for each.</summary>
    public bool GoesWithout() { lock (_lock) { bool so = _without; _without = false; return so; } }

    /// <summary>A render has the host, from here until <see cref="Rendered"/>.</summary>
    public void Render() { lock (_lock) _held = Held.Render; }

    /// <summary>
    /// Done or not, the render's arrangement may be in the host. The output may have been let go for it, or not (the host had an engine of its
    /// own for it, or it was stopped before it began): it counts as open until it is let go, which does nothing to one that is closed.
    /// </summary>
    public void Rendered()
    {
        lock (_lock)
        {
            Forget();
            _quietSince = _now();
        }
    }

    // ---- After a crash ------------------------------------------------------------------------------------

    private Return _return;
    /// <summary>How many times in a row it was started again, and when the song went on after the last one.</summary>
    private int _returns;
    private DateTime _backAt;

    /// <summary>It went down as the plug-ins were loaded after a crash, and playback has not given up yet.</summary>
    public bool FellAgain { get { lock (_lock) return _return == Return.Fell; } }
    /// <summary>So many times in a row the host went down until playback stopped (0: it goes on, or was started again since).</summary>
    public int GaveUpAfter { get { lock (_lock) return _return == Return.GivenUp ? _returns + 1 : 0; } }

    /// <summary>Play was pressed: nothing that went wrong before counts.</summary>
    public void Afresh() { lock (_lock) (_return, _returns, _without) = (Return.None, 0, false); }

    /// <summary>The host is gone while the song plays: whether to start it again now. If not, it is waited for word of the cause, or playback has stopped.</summary>
    public bool ComesBack()
    {
        lock (_lock)
        {
            if (_return == Return.Fell)
            {
                if (_now() - _loadEnd >= WhyTakes) GiveUp();
                return false;
            }
            if (_return == Return.None && _now() - _backAt > InARow) _returns = 0;
            if (_returns >= MostReturns) { GiveUp(); return false; }
            _return = Return.Coming;
            _returns++;
            return true;
        }
    }

    private void GiveUp()
    {
        End();
        _return = Return.GivenUp;
    }

    /// <summary>The last load was under way when the host went down, and did not end well.</summary>
    public bool WasLoading(DateTime crashed)
    {
        lock (_lock) return crashed >= _loadFrom && (_held == Held.Loading || _fell && crashed <= _loadEnd + ToldLate);
    }

    /// <summary>The next load goes without a plug-in that was in the last one: it is another load, worth a try.</summary>
    public void LeftOne()
    {
        lock (_lock)
        {
            _without = true;
            if (_return == Return.Fell) _return = Return.Coming;
        }
    }

    /// <summary>All that is known of a crash has been told. If it is the one that is waited for, and no plug-in was left out over it, playback stops.</summary>
    public void Told(DateTime crashed)
    {
        lock (_lock) if (_return == Return.Fell && crashed >= _loadFrom) GiveUp();
    }
}
