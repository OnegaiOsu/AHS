using AHS.Plugins;

namespace AHS.PluginHost;

/// <summary>
/// When the settings of a plug-in with an open window are told to the app, which saves them: a moment after the last thing done in the
/// window, so a crash costs the last seconds and no more, and at once when another window comes to the front, the window closes or the
/// app asks. A window that is only looked at changes nothing, whatever its plug-in hands over: automation moves the knobs, and some
/// plug-ins write the same settings another way each time. On the host's UI thread, but for <see cref="Says"/>.
/// </summary>
/// <param name="stored">What the app has.</param>
internal sealed class SettingsWatch(SettingsWatch.IPlugin plugin, string stored)
{
    /// <summary>What it needs of the plug-in and its window.</summary>
    internal interface IPlugin
    {
        /// <summary>A running clock, ms.</summary>
        long Now { get; }
        /// <summary>The plug-in is in the middle of something (a button is down, a menu or a dialog is open): it is asked for nothing.</summary>
        bool Busy { get; }
        /// <summary>That is a button: a knob is being turned.</summary>
        bool Pressed { get; }
        /// <summary>Curves turn some of its knobs: its settings change with nothing done in the window.</summary>
        bool Automated { get; }
        /// <summary>Which knobs those are and where the curves have them now.</summary>
        string CurvesAt { get; }
        /// <summary>How many values it has reported by itself and got shown in its window; it may keep them in its settings.</summary>
        int ReportsShown { get; }
        /// <summary>Whether what was changed has reached its processor, and so its settings. Asked again until it has, or with <paramref name="wait"/> once.</summary>
        bool Settled(bool wait);
        /// <summary>Its settings now. Throws when it does not hand them over.</summary>
        string Read();
        /// <summary>Something was done in the window; false: what it changed was told, or it was nothing.</summary>
        void Touched(bool on);
        /// <summary>It has other settings.</summary>
        void Tell(string state, bool byApp);
        /// <summary>It does not hand them over (told once until it does).</summary>
        void Refused(string why);
    }

    /// <summary>They are asked for this long after the last thing done, ms.</summary>
    internal const int Quiet = 2000;
    /// <summary>And this long after the first when it goes on and on, in a pause of the hand's, ms.</summary>
    internal const int AtMost = 10_000, Pause = 500;
    /// <summary>One knob after the other without such a pause: this long after the first, as soon as no button is down, ms.</summary>
    internal const int Longest = 15_000;
    /// <summary>A plug-in that takes long to hand them over is asked less often: after so many times what it took, up to <see cref="MostQuiet"/>.</summary>
    internal const int Patience = 10, MostQuiet = 30_000;
    /// <summary>What it has after its window opened or settings were loaded is read this long after that, ms.</summary>
    internal const int Fresh = 300;
    /// <summary>What a plug-in says without a hand on it belongs to what was done up to this long before (a preset that takes a while to load), ms.</summary>
    internal const int Later = 60_000;

    /// <summary>Its settings are asked for only as the window closes, before an export and the like (<see cref="Now"/>).</summary>
    public bool AtEnd { get; init; }

    /// <summary>What it hands over while it has what the app has (null: not read yet).</summary>
    private string? _known;
    /// <summary>What that was before it was read again, with nothing done in between.</summary>
    private string? _earlier;
    /// <summary>The same for the settings it had at first: back at them, the project has what it had.</summary>
    private (string Known, string Stored)? _first;
    /// <summary>The places in its settings that change by themselves.</summary>
    private readonly HashSet<string> _moving = new(StringComparer.Ordinal);
    /// <summary>Not looked at yet: something was done, and it said that values are others now.</summary>
    private bool _done, _turned;
    private bool _left, _refused, _asking, _meanwhile;
    private long _at = plugin.Now, _since, _handAt = long.MinValue / 2;
    private int _wait = Quiet;
    private volatile bool _says, _saysValues;
    /// <summary>How many values had been shown as it was asked last, and as it was asked for <see cref="_known"/>.</summary>
    private int _shown, _shownKnown;
    /// <summary>What it handed over last while it is found out what it changes by itself, since when that is waited for, and the places that changed each time (null: asked once so far).</summary>
    private (string Last, long At, HashSet<string>? Moved)? _comparing;
    /// <summary>Where the curves were last seen, since when, and when <see cref="_known"/> was asked for.</summary>
    private string _curves = "";
    private long _curvesSince, _askedAt, _knownAt = long.MinValue / 2;
    /// <summary>A curve's value is in the settings by then, ms.</summary>
    internal const int Arrives = 500;
    /// <summary>It is waited this long for the next value it reports, ms.</summary>
    internal const int Reports = 500;

    /// <summary>Something is done in the window (a click, a key, the wheel).</summary>
    /// <param name="before">The plug-in does not know of it yet.</param>
    public void Done(bool before)
    {
        // What it has before this reaches it: the first time, and where curves have turned its knobs since.
        // Where they stand as they did then, what is another by now is no curve's.
        if (before && !AtEnd && !_asking && (_known is null || !_done && plugin.Automated && CurvesMoved())) Begin();
        Mark();
        _handAt = _at;
    }

    /// <summary>The curves' knobs may be elsewhere than in <see cref="_known"/>.</summary>
    private bool CurvesMoved()
    {
        string now = plugin.CurvesAt;
        if (now != _curves) (_curves, _curvesSince) = (now, plugin.Now);
        return _curvesSince > _knownAt - Arrives;
    }

    /// <summary>A hand turned a knob: the plug-in says so itself.</summary>
    public void Turned()
    {
        // Right after settings were loaded into it, it only says what they are.
        if (_known is null) return;
        Mark();
        _turned = true;
        _handAt = _at;
    }

    /// <summary>It says that something changed, and no hand turned it (from any thread).</summary>
    /// <param name="values">Knobs have other values: a preset, or a plug-in that does not say when a hand is on one.</param>
    public void Says(bool values)
    {
        if (values) _saysValues = true;
        _says = true;
    }

    /// <summary>Another window comes to the front.</summary>
    public void Left() => _left = _done;

    /// <summary>What the app has.</summary>
    public string Stored => stored;

    /// <summary>The app loaded these settings into it (an undo).</summary>
    public void Loaded(string state)
    {
        (stored, _known, _earlier, _comparing) = (state, null, null, null);
        (_turned, _meanwhile, _left, _says, _saysValues) = (false, false, false, false, false);
        _at = plugin.Now;
        Touched(false);
    }

    /// <summary>Several times a second.</summary>
    public void Tick()
    {
        if (_asking) return;
        long now = plugin.Now;
        CurvesMoved();
        if (plugin.Busy)
        {
            // The time in a menu or a dialog is not counted: what is picked there may take a while to load.
            if (_done) { if (!plugin.Pressed) _since += now - _at; _at = _handAt = now; }
            return;
        }
        Hear();
        if (_known is null) { if (!AtEnd && now - _at >= Fresh && plugin.Settled(wait: false)) Begin(); return; }
        if (!_done || AtEnd) return;
        if (_comparing is not null) { Compare(); return; }
        long over = now - _since - Math.Max(AtMost, _wait);
        // Between two turns there may be time for one look only: what was turned is waited for then.
        bool endless = over >= Longest - AtMost;
        if ((_left || now - _at >= _wait || over >= 0 && now - _handAt >= Pause || endless) && plugin.Settled(wait: endless)) Look(compare: !endless);
    }

    /// <summary>At once, if anything was done since the last time.</summary>
    /// <param name="surely">The app needs them (the window closes, an export): also from one that is asked only then.</param>
    public void Now(bool surely = true)
    {
        // In the middle of handing them over: they are told when it has.
        if (_asking || AtEnd && !surely) return;
        Hear();
        if (!_done) return;
        plugin.Settled(wait: true);
        Look(compare: false);
    }

    /// <summary>The app set a value on it: its settings are told, with whatever was done in the window.</summary>
    public void Set()
    {
        plugin.Settled(wait: true);
        if (Ask(surely: true) is not { } now) { Mark(); _turned = true; return; }
        Tell(now, byApp: true);
    }

    private void Mark()
    {
        _known ??= stored;
        // What a hand does now is not to be taken for something it does by itself: looked at anew later.
        _comparing = null;
        _at = plugin.Now;
        if (!_done) _since = _at;
        // It lets messages in while it hands its settings over: whether this is in them, nobody knows.
        _meanwhile |= _asking;
        Touched(true);
    }

    private void Touched(bool on)
    {
        if (_done == on) return;
        _done = on;
        plugin.Touched(on);
    }

    private void Hear()
    {
        if (!_says) return;
        _says = false;
        bool values = _saysValues;
        _saysValues = false;
        if (_known is null || plugin.Now - _handAt > Later) return;
        Mark();
        _turned |= values;
    }

    private void Begin()
    {
        if (Ask(surely: false) is not { } now) { _known ??= stored; return; }
        (_earlier, _known, _shownKnown) = (_known, now, _shown);
        _knownAt = _askedAt;
        _first ??= (now, stored);
    }

    /// <param name="compare">There is time to find out what it changes by itself. Otherwise that is told too: once too often, but nothing is lost.</param>
    private void Look(bool compare)
    {
        (_left, _comparing) = (false, null);
        if (Ask(_turned) is not { } now) { Again(); return; }
        // Very large ones are asked for once: they cannot be looked into for what moves by itself.
        if (!_turned && !StateStore.IsKept(now) && !PluginState.Same(_known!, now))
        {
            // It said nothing of a value. What is another in two answers one after the other, or was with nothing done, changes by itself.
            if (Ask(surely: false) is not { } next) { Again(); return; }
            Learn(now, next);
            if (_earlier is { } earlier) Learn(earlier, _known!);
            now = next;
            if (PluginState.Places(_known!, now) is { } places)
            {
                if (places.IsSubsetOf(_moving)) { Settle(now); return; }
                // It reports values, and they may be what is another: asked again when it has shown more of them.
                if (compare && _shown != _shownKnown && !PluginState.Same(stored, now)) { _comparing = (now, plugin.Now, null); return; }
            }
        }
        End(now);
    }

    /// <summary>
    /// What it reports moves on from one answer to the next, and what a hand did stays. Only what moved each time is left out, and only this once:
    /// it is still another than what the app has, so if it stops there it is told with the next thing done.
    /// </summary>
    private void Compare()
    {
        var (last, at, moved) = _comparing!.Value;
        if (plugin.ReportsShown == _shown)
        {
            if (plugin.Now - at >= Reports) End(last);
            return;
        }
        string? now = Ask(surely: false);
        // Something was done while it was asked, or other settings were loaded.
        if (_comparing is null) return;
        if (now is null) { Again(); return; }
        bool enough = moved is not null;
        HashSet<string> places = [.. PluginState.Places(last, now) ?? new HashSet<string>()];
        if (moved is not null) places.IntersectWith(moved);
        bool itself = PluginState.Places(_known!, now) is { } others && others.All(p => places.Contains(p) || _moving.Contains(p));
        if (!itself) End(now);
        else if (enough) Settle(_known!);
        else _comparing = (now, plugin.Now, places);
    }

    /// <summary>Told, unless the app has it.</summary>
    private void End(string now)
    {
        if (PluginState.Same(_known!, now) || PluginState.Same(stored, now)) Settle(now); else Tell(now, byApp: false);
    }

    private void Learn(string one, string two) { if (PluginState.Places(one, two) is { } places) _moving.UnionWith(places); }

    /// <summary>It did not hand them over: asked again after a while, and in any case at the end.</summary>
    private void Again()
    {
        _comparing = null;
        _at = _since = plugin.Now;
        _wait = MostQuiet;
    }

    /// <summary>The app has what the plug-in has.</summary>
    private void Settle(string now)
    {
        bool more = _meanwhile;
        if (!ReferenceEquals(now, _known)) _knownAt = _askedAt;
        (_known, _earlier, _comparing, _shownKnown) = (now, null, null, _shown);
        (_turned, _meanwhile, _left) = (more, false, false);
        _since = _at;
        Touched(more);
    }

    private void Tell(string now, bool byApp)
    {
        stored = _first is { } first && PluginState.Same(first.Known, now) ? first.Stored : now;
        plugin.Tell(stored, byApp);
        Settle(now);
    }

    /// <summary>Its settings, or null: it does not hand them over.</summary>
    /// <param name="surely">Something was changed, so there must be some.</param>
    private string? Ask(bool surely)
    {
        string now = "", why = "";
        long began = plugin.Now;
        _shown = plugin.ReportsShown;
        _askedAt = began;
        CurvesMoved();
        _asking = true;
        try { now = plugin.Read(); }
        catch (Exception e) when (e is not OutOfMemoryException) { why = e.Message; }
        finally { _asking = false; }
        _wait = (int)Math.Clamp((plugin.Now - began) * Patience, Quiet, MostQuiet);
        // Without the processor's half: for some there never is one.
        bool given = why.Length == 0 && (!PluginState.IsEmpty(now) || PluginState.IsEmpty(_known ?? stored) && !(surely && PluginState.IsEmpty(now, whole: true)));
        if (!given && !_refused) plugin.Refused(why);
        _refused = !given;
        return given ? now : null;
    }
}
