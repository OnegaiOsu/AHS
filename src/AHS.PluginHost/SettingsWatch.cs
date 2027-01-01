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
        /// <summary>The knobs that curves turn, so that its settings change with nothing done in the window, and where the curves have them now.</summary>
        IReadOnlyList<(uint Id, double Value)> Curves { get; }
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
    /// <summary>
    /// What was another from one reading to the next (null: more than values) while curves moved whose places in the settings are not known yet:
    /// theirs, or something that came late. With what it had before, and when.
    /// </summary>
    private sealed record Step(string Before, long At, IReadOnlySet<string>? Differ, HashSet<uint> Moved)
    {
        /// <summary>Something was done since, so that it should have been told.</summary>
        public bool Owed { get; set; }
    }
    private readonly List<Step> _open = [];
    /// <summary>Something came late: it is another in <see cref="_known"/>, which stays as it is until that is told.</summary>
    private bool _late;
    /// <summary>Not more of them than this are kept: some curves are never known, they moved for a moment only.</summary>
    internal const int MostOpen = 16;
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
    /// <summary>What it handed over last, and when, while it is looked whether something goes on changing by itself beside curves, what counts as that for this once, and how often it was asked.</summary>
    private (string Last, long At, HashSet<string> Itself, int Times)? _checking;
    /// <summary>That long from one to the next, ms, and so many times: what changed each time is its own doing, and a hand's change stays.</summary>
    internal const int Between = 400, Checks = 2;
    /// <summary>The reading after something came late, and when: what goes on changing did not.</summary>
    private (string Last, long At)? _after;
    /// <summary>How often places were another again after that, with nothing done in between. So often, and they change by themselves.</summary>
    private readonly Dictionary<string, int> _often = new(StringComparer.Ordinal);
    internal const int Often = 2;
    private readonly CurvePlaces _curves = new();
    /// <summary>When it was asked last and how long that took, and when <see cref="_known"/> was asked for.</summary>
    private long _askedAt, _took, _knownAt = long.MinValue / 2;
    /// <summary>To learn which places are the curves' it is asked this often at most while they move, ms.</summary>
    internal const int Study = 600;
    /// <summary>And this often once those are known: something else may begin to change by itself, or come late.</summary>
    internal const int Known = 3000;
    /// <summary>And less often after each so many times: some are never learned.</summary>
    internal const int Studies = 20;
    private int _studies;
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
        if (before && !AtEnd && !_asking)
        {
            if (_known is null) Begin();
            else if (!_done && plugin.Curves is { Count: > 0 } curves)
            {
                _curves.See(curves, plugin.Now);
                if (!_late && Moved().Count > 0) Follow();
                foreach (var step in _open) step.Owed = true;
            }
        }
        Mark();
        _handAt = _at;
    }

    /// <summary>The curves whose knobs may be elsewhere than in <see cref="_known"/>.</summary>
    private HashSet<uint> Moved() => _curves.MovedSince(_knownAt - Arrives);
    /// <summary>Something was done in the window before.</summary>
    private bool Handled => _handAt > long.MinValue / 2;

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
        _open.Clear();
        _often.Clear();
        (_late, _after, _checking) = (false, null, null);
        _curves.Forget();
        (_turned, _meanwhile, _left, _says, _saysValues) = (false, false, false, false, false);
        _at = plugin.Now;
        Touched(false);
    }

    /// <summary>Several times a second.</summary>
    public void Tick()
    {
        if (_asking) return;
        long now = plugin.Now;
        _curves.See(plugin.Curves, now);
        if (plugin.Busy)
        {
            // The time in a menu or a dialog is not counted: what is picked there may take a while to load.
            if (_done) { if (!plugin.Pressed) _since += now - _at; _at = _handAt = now; }
            return;
        }
        Hear();
        if (_known is null) { if (!AtEnd && now - _at >= Fresh && plugin.Settled(wait: false)) Begin(); return; }
        if (AtEnd) return;
        if (!_done)
        {
            // Before anything was done in the window nothing can come late.
            if (Handled && !_refused && !_curves.Blind && !StateStore.IsKept(_known) && plugin.Curves.Count > 0
                && now - _askedAt >= Math.Max(Study, _took * Patience) * (1 + _studies / Studies) && Moved() is { Count: > 0 } moved
                && (_late || !_curves.Knows(moved) || now - _askedAt >= Math.Max(Known, _took * Patience * Known / Study)))
            {
                _studies++;
                if (_late) After(); else Follow();
            }
            return;
        }
        if (_checking is not null) { Check(); return; }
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
        if (!_done && !AtEnd && surely && Handled && !_refused && !_curves.Blind && _known is { } known && !StateStore.IsKept(known) && (_late || _open.Count > 0 || plugin.Curves.Count > 0))
        {
            // Nothing more may be done in the window: what came late is told now.
            plugin.Settled(wait: true);
            if (!_late) Follow();
            if (_late && !_done) Mark();
        }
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
        _curves.Hand();
        _often.Clear();
        // What a hand does now is not to be taken for something it does by itself: looked at anew later.
        (_comparing, _checking) = (null, null);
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

    /// <summary>
    /// Curves have turned knobs and nothing was done since <see cref="_known"/>: what it has now takes its place. Not if something else is
    /// another too: that came late from what was done before, and is told with the next thing done.
    /// </summary>
    private void Follow()
    {
        var (before, at) = (_known!, _knownAt);
        string? now = Ask(surely: false);
        // Something was done while it was asked, or other settings were loaded: it may be in there.
        if (now is null || _known is null || _done) return;
        bool late = false;
        if (Handled && !StateStore.IsKept(now))
        {
            var moved = _curves.MovedSince(at - Arrives);
            var differ = PluginState.Places(before, now);
            _curves.Learn(differ, moved, _moving);
            bool theirs = differ is not null && _curves.Explain(differ, _moving);
            if (_curves.Blind) _open.Clear();
            else if (_curves.Knows(moved)) (_studies, late) = (0, !theirs);
            else if (!theirs)
            {
                if (_open.Count == MostOpen) _open.RemoveAt(0);
                _open.Add(new(before, at, differ, moved));
            }
        }
        if (!late) (_earlier, _known, _shownKnown, _knownAt) = (before, now, _shown, _askedAt);
        else
        {
            _open.Clear();
            _late = true;
        }
        Resolve();
        // From here on, or what came late would count as another twice.
        if (_late) _after = (now, _askedAt);
    }

    /// <summary>Where it is known by now what the curves turned: whether something else was another too.</summary>
    private void Resolve()
    {
        _open.RemoveAll(s => s.Differ is { } differ && _curves.Explain(differ, _moving));
        if (_open.Find(s => _curves.Knows(s.Moved)) is not { } late) return;
        _open.Clear();
        (_known, _knownAt, _earlier, _late) = (late.Before, late.At, null, true);
        if (late.Owed) Mark();
    }

    /// <summary>Something came late, it seems. Unless it goes on changing: then the plug-in moves it by itself, as where an effect's LFO stands.</summary>
    private void After()
    {
        string? now = Ask(surely: false);
        if (now is null || _known is null || _done || !_late || StateStore.IsKept(now)) return;
        if (_after is not { } after) { _after = (now, _askedAt); return; }
        var (last, at) = after;
        var differ = PluginState.Places(last, now);
        var moved = _curves.MovedSince(at - Arrives);
        _curves.Learn(differ, moved, _moving);
        if (differ is not null && _curves.Knows(moved) && !_curves.Explain(differ, _moving))
            foreach (string place in differ)
                if ((_often[place] = _often.GetValueOrDefault(place) + 1) >= Often && !_curves.Explain(new HashSet<string> { place }, _moving)) _moving.Add(place);
        _after = (now, _askedAt);
        if (PluginState.Places(_known, now) is not { } places || !_curves.Explain(places, _moving)) return;
        (_earlier, _known, _shownKnown, _knownAt) = (_known, now, _shown, _askedAt);
        (_late, _after) = (false, null);
    }

    /// <summary>What is another in these places changes by itself, or curves turned it.</summary>
    private bool Own(IReadOnlySet<string> places, HashSet<string> itself) => places.IsSubsetOf(itself) || Moved().Count > 0 && _curves.Explain(places, itself);

    /// <param name="compare">There is time to find out what it changes by itself. Otherwise that is told too: once too often, but nothing is lost.</param>
    private void Look(bool compare)
    {
        (_left, _comparing, _checking) = (false, null, null);
        if (Ask(_turned) is not { } now) { Again(); return; }
        // Very large ones are asked for once: they cannot be looked into for what moves by itself.
        if (!_turned && !StateStore.IsKept(now) && !PluginState.Same(_known!, now))
        {
            // It said nothing of a value. What is another in two answers one after the other, or was with nothing done, changes by itself.
            long asked = _askedAt;
            if (Ask(surely: false) is not { } next) { Again(); return; }
            // Curves move on between the two: what is theirs is learned elsewhere, and goes by itself for this once.
            HashSet<string> itself = _moving;
            if (PluginState.Places(now, next) is { Count: > 0 } moving)
                if (_curves.MovedSince(asked - Arrives).Count > 0) itself = [.. _moving.Union(moving)]; else _moving.UnionWith(moving);
            now = next;
            if (PluginState.Places(_known!, now) is { } places)
            {
                // Not known yet which places are the curves': those that were others with nothing done, for this once.
                // In all the readings: it may have been read again just before the click, with nothing new.
                if (Moved() is { Count: > 0 } moved && !_curves.Knows(moved))
                    itself = [.. itself, .. (_earlier is null ? null : PluginState.Places(_earlier, _known!)) ?? new HashSet<string>(), .. _open.SelectMany(s => s.Differ ?? new HashSet<string>())];
                if (Own(places, itself)) { Settle(now); return; }
                // While the song plays a plug-in moves things by itself, from some moment on.
                if (compare && plugin.Curves.Count > 0 && Moved().Count > 0) { _checking = (now, _askedAt, itself, 0); return; }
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
        bool itself = PluginState.Places(_known!, now) is { } others && Own(others, [.. places.Union(_moving)]);
        if (!itself) End(now);
        else if (enough) Settle(_known!);
        else _comparing = (now, plugin.Now, places);
    }

    private void Check()
    {
        var (last, at, itself, times) = _checking!.Value;
        if (plugin.Now - at < Between) return;
        string? now = Ask(surely: false);
        // Something was done while it was asked, or other settings were loaded.
        if (_checking is null) return;
        if (now is null) { Again(); return; }
        _curves.Learn(PluginState.Places(last, now), _curves.MovedSince(at - Arrives), _moving);
        if (PluginState.Places(_known!, now) is { } places && Own(places, itself)) Settle(now);
        else if (times + 1 < Checks) _checking = (now, _askedAt, itself, times + 1);
        else
        {
            _checking = null;
            if (_shown != _shownKnown && !PluginState.Same(stored, now)) _comparing = (now, plugin.Now, null); else End(now);
        }
    }

    /// <summary>Told, unless the app has it.</summary>
    private void End(string now)
    {
        if (PluginState.Same(_known!, now) || PluginState.Same(stored, now)) Settle(now); else Tell(now, byApp: false);
    }

    /// <summary>It did not hand them over: asked again after a while, and in any case at the end.</summary>
    private void Again()
    {
        (_comparing, _checking) = (null, null);
        _at = _since = plugin.Now;
        _wait = MostQuiet;
    }

    /// <summary>The app has what the plug-in has.</summary>
    private void Settle(string now)
    {
        bool more = _meanwhile;
        if (!ReferenceEquals(now, _known)) _knownAt = _askedAt;
        (_known, _earlier, _comparing, _shownKnown) = (now, null, null, _shown);
        (_turned, _meanwhile, _left, _late) = (more, false, false, false);
        (_after, _checking) = (null, null);
        _since = _at;
        Touched(more);
    }

    private void Tell(string now, bool byApp)
    {
        // Another kind of preset may have everything elsewhere.
        if (_known is { } known && !StateStore.IsKept(now) && _curves.Elsewhere(PluginState.Places(known, now))) _curves.Forget();
        _open.Clear();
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
        _curves.See(plugin.Curves, began);
        _asking = true;
        try { now = plugin.Read(); }
        catch (Exception e) when (e is not OutOfMemoryException) { why = e.Message; }
        finally { _asking = false; }
        _took = plugin.Now - began;
        _wait = (int)Math.Clamp(_took * Patience, Quiet, MostQuiet);
        // Without the processor's half: for some there never is one.
        bool given = why.Length == 0 && (!PluginState.IsEmpty(now) || PluginState.IsEmpty(_known ?? stored) && !(surely && PluginState.IsEmpty(now, whole: true)));
        if (!given && !_refused) plugin.Refused(why);
        _refused = !given;
        return given ? now : null;
    }
}
