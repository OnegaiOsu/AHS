using HSAssist.Core.Beats;
using HSAssist.Server;

namespace HSAssist.Desktop.Timeline;

/// <summary>A time range in song seconds.</summary>
public readonly record struct Span(double Start, double End)
{
    public double Length => End - Start;
    public bool Contains(double t) => t >= Start && t < End;
}

/// <summary>
/// The arrangement's editing state, as in Live: the time selection (over some lanes, or all), the
/// clipboard, the loop brace and switch, mutes and solos, and the grid (division, triplets, snap).
/// Edits go to the project as one undo step each; <see cref="Changed"/> asks for a redraw.
/// </summary>
public sealed class Editing(Studio studio, TimelineView view)
{
    /// <summary>The time selection, or null.</summary>
    public Span? Selection { get; private set; }
    /// <summary>The lanes the selection covers; null: every lane.</summary>
    public IReadOnlyList<string>? SelectionLanes { get; private set; }
    /// <summary>While a selection is dragged: how far (seconds), and whether it copies (Ctrl).</summary>
    public (double Offset, bool Copy)? Dragging { get; set; }
    /// <summary>While drawing (B): the lane and the times hits would go.</summary>
    public (string Lane, double[] Times)? Drawing { get; set; }
    /// <summary>While a hit is dragged: its lane, its time and where it would land.</summary>
    public (string Lane, double From, double To)? MovingHit { get; set; }

    public Span? Loop { get; private set; }
    public bool LoopOn { get; private set; }
    public HashSet<string> Muted { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Soloed { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The lane last clicked (paste target, Ctrl+D with no selection, the detail view and the browser's target).</summary>
    public string? SelectedLane
    {
        get => _selectedLane;
        set
        {
            if (_selectedLane == value && _picked.Count == 0) return;
            _picked.Clear();
            if (_selectedLane != value) PickedPoints = null;
            _selectedLane = value;
            LaneSelected?.Invoke();
        }
    }
    private string? _selectedLane;
    private readonly HashSet<string> _picked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The tracks and groups selected together (Ctrl or Shift+click on heads), the selected one among them; with none picked, that one.</summary>
    public IReadOnlyCollection<string> SelectedTracks => _picked.Count > 0 ? _picked : _selectedLane is { } one && one != HSAssist.Server.Playback.MainTrack.Id ? [one] : [];

    public bool IsSelected(string track) => _picked.Contains(track) || string.Equals(_selectedLane, track, StringComparison.OrdinalIgnoreCase);

    /// <summary>After an undo or redo: tracks that are gone are no longer selected.</summary>
    public void KeepSelected(Func<string, bool> exists)
    {
        _picked.RemoveWhere(t => !exists(t));
        if (_selectedLane is { } lane && !exists(lane)) SelectedLane = _picked.FirstOrDefault();
    }

    /// <summary>Ctrl+click on a head: the track joins the selection, or leaves it.</summary>
    public void PickAlso(string track)
    {
        var picks = new HashSet<string>(SelectedTracks, StringComparer.OrdinalIgnoreCase);
        if (!picks.Remove(track)) { picks.Add(track); Pick(picks, track); }
        else Pick(picks, picks.Contains(_selectedLane ?? "") ? _selectedLane : picks.FirstOrDefault());
    }

    /// <summary>Shift+click on a head: every track from the selected one to this, in the order they are shown.</summary>
    public void PickTo(string track, IReadOnlyList<string> shown)
    {
        int Row(string? key) => key is null ? -1 : shown.ToList().FindIndex(x => x.Equals(key, StringComparison.OrdinalIgnoreCase));
        int from = Row(_selectedLane), to = Row(track);
        if (to < 0) return;
        if (from < 0) { SelectedLane = track; return; }
        Pick(shown.Skip(Math.Min(from, to)).Take(Math.Abs(from - to) + 1), _selectedLane);      // the first click stays the start
    }

    private void Pick(IEnumerable<string> tracks, string? selected)
    {
        var picks = tracks.ToList();
        _picked.Clear();
        if (picks.Count > 1) _picked.UnionWith(picks);
        _selectedLane = selected;
        LaneSelected?.Invoke();
    }
    public event Action? LaneSelected;

    /// <summary>The detail view is wanted for the selected track (a double-click): its devices, its clip, or null: what it showed last.</summary>
    public event Action<bool?>? DetailAsked;
    public void AskDetail(bool? device) => DetailAsked?.Invoke(device);

    /// <summary>
    /// Draw mode (B): a click on a lane adds or removes a hit, a drag places one on every grid cell it crosses. The one
    /// switch behind the key, the transport's button and the detail views' buttons: each shows it on <see cref="Changed"/>.
    /// </summary>
    public bool DrawMode
    {
        get => _drawMode;
        set { if (_drawMode == value) return; _drawMode = value; Changed?.Invoke(); }
    }
    private bool _drawMode;
    /// <summary>For a click that would have edited in Draw mode.</summary>
    public QuietHint DrawHint { get; } = new(LaneClicks.Hint);
    /// <summary>The automation lanes under the tracks (A).</summary>
    /// <summary>Lanes armed for recording (their ● button): their number key records a hit while playing.</summary>
    public HashSet<string> Armed { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The project's key ("A Minor"), highlighted in the piano roll; null for none. Saved with the view.</summary>
    public string? Key { get; set; }

    /// <summary>The stem waveforms behind the lanes (G shows or hides them); made by the timeline.</summary>
    public StemOverlay? Overlay { get; set; }

    /// <summary>Each armed lane's record key (right-click its ●): unset, the lane's number.</summary>
    public Dictionary<string, Avalonia.Input.Key> RecordKeys { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Recording now (Rec on, a lane armed, playing): armed lanes are shown red.</summary>
    public bool Recording { get; set; }

    /// <summary>The take being recorded: taps per lane, shown on the lanes and added as one undo step when the pass ends.</summary>
    public Dictionary<string, List<double>> Take { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The lanes whose automation row is open (A toggles the focused lane's).</summary>
    public HashSet<string> AutomationShown { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Cells per beat when the grid is fixed (Ctrl+1/2 change it); 0 follows the zoom.</summary>
    public int FixedDivision { get; private set; }
    public bool Triplets { get; private set; }
    public bool Snap { get; private set; } = true;

    private (double Length, Dictionary<string, List<double>> Lanes)? _clipboard;
    private List<AutomationCopy> _automationClipboard = [];

    /// <summary>The selected lanes' automation over a range (copied with the hits).</summary>
    private List<AutomationCopy> AutomationIn(IEnumerable<string> lanes, Span s)
    {
        if (Project is not { } p) return [];
        var (file, chains) = (AutomationEndpoints.Read(p), Chains.Read(p));
        return [.. lanes.Select(lane => AutomationCopy.Range(p.OutDir, file, chains.Of(lane), lane, s.Start, s.End)).Where(copy => copy.Curves.Count > 0)];
    }

    /// <summary>
    /// Hits and the automation that goes with them, each copied lane's onto its target from <paramref name="at"/> on: one undo step.
    /// Returns what happened, for the status bar.
    /// </summary>
    private string Put(string did, Func<ProjectSession, int> hits, List<AutomationCopy> automation, double at, IReadOnlyDictionary<string, string> onto)
    {
        string message = "";
        studio.History.Join(() => message = Edit(p =>
        {
            string pasted = $"{did} {Hits(hits(p))}";
            var done = PasteResult.Nothing;
            if (automation.Count > 0) AutomationEndpoints.Change(p, file =>
            {
                var chains = Chains.Read(p);
                foreach (var copy in automation)
                    if (onto.TryGetValue(copy.Track, out string? to)) done = done.And(copy.PasteAt(file, p.OutDir, to, chains.Of(to), at, key => studio.StandsAt(to, key)));
                return done.Curves > 0;
            });
            return $"{pasted}{AutomationNote(done.Curves)}.{done.Note(onto.Count == 1 ? studio.NameOf(onto.Values.First()) : "the lane")}";
        }));
        return message;
    }

    private static string Hits(int n) => $"{n} hit{(n == 1 ? "" : "s")}";
    internal static string AutomationNote(int curves, string joined = " and") => curves > 0 ? $"{joined} {curves} automation curve{(curves == 1 ? "" : "s")}" : "";
    private Dictionary<string, string> Same => Lanes.ToDictionary(l => l, l => l, StringComparer.OrdinalIgnoreCase);

    public event Action? Changed;

    private ProjectSession? Project => studio.Project;
    private IReadOnlyList<string> LaneIds => Project?.Instruments ?? [];
    private IReadOnlyList<string> Lanes => SelectionLanes ?? LaneIds;

    // ---- Grid ------------------------------------------------------------------------------

    public int Division(BeatGrid grid)
    {
        int d = FixedDivision > 0 ? FixedDivision : Math.Max(1, view.Division(grid));
        return GridNames.Steps(d, Triplets);
    }

    /// <summary>One cell of the grid in use at a time, in seconds.</summary>
    public double CellAt(double t)
    {
        if (Project is not { } p) return 0.25;
        double beat = p.Grid.BeatPosition(t);
        return p.Grid.TimeAt(beat + 1.0 / Math.Max(1, Division(p.Grid))) - p.Grid.TimeAt(beat);
    }

    public double SnapTime(double t)
    {
        if (!Snap || Project is not { } p) return t;
        int d = Division(p.Grid);
        return p.Grid.TimeAt(Math.Round(p.Grid.BeatPosition(t) * d) / d);
    }

    /// <summary>Ctrl+1 narrower, Ctrl+2 wider, Ctrl+3 triplets, Ctrl+4 snap on or off, Ctrl+5 back to following the zoom.</summary>
    /// <summary>
    /// The grid as picked on a grid bar: cells per beat (0: follows the zoom; 1 = 1/1, 2 = 1/2,
    /// 4 = 1/4, 8 = 1/8) and triplets (1/3, 1/6, 1/12; a whole beat has none).
    /// </summary>
    public void SetGrid(int fixedDivision, bool triplets, bool snap)
    {
        FixedDivision = Math.Clamp(fixedDivision, 0, 16);
        Triplets = triplets && FixedDivision != 1;
        Snap = snap;
        Changed?.Invoke();
    }

    public string GridKey(int key)
    {
        int current = FixedDivision > 0 ? FixedDivision : Math.Max(1, Project is { } p ? view.Division(p.Grid) : 4);
        switch (key)
        {
            case 1: FixedDivision = Math.Min(16, current * 2); break;
            case 2: FixedDivision = Math.Max(1, current / 2); break;
            case 3: Triplets = !Triplets; break;
            case 4: Snap = !Snap; break;
            case 5: FixedDivision = 0; break;
        }
        Changed?.Invoke();
        string cells = FixedDivision > 0 ? GridNames.PerBeat(GridNames.Steps(FixedDivision, Triplets)) : $"follows the zoom{(Triplets ? ", triplets" : "")}";
        return $"Grid {cells}, snap {(Snap ? "on" : "off")}";
    }

    // ---- Selection ---------------------------------------------------------------------------

    /// <summary>Automation points selected on the selected lane's curve (Ctrl+drag): Delete takes them and nothing else.</summary>
    public PointPick? PickedPoints
    {
        get => _pickedPoints;
        set { if (_pickedPoints == value) return; _pickedPoints = value; PointsPicked?.Invoke(); }
    }
    private PointPick? _pickedPoints;
    public event Action? PointsPicked;

    public void Select(Span? span, IReadOnlyList<string>? lanes)
    {
        HitsToCheck = [];
        Selection = span is { Length: > 0.001 } s ? s : null;
        SelectionLanes = Selection is null ? null : lanes;
        _selectedHit = null;
        if (Selection is not null) PickedPoints = null;
        Changed?.Invoke();
    }

    /// <summary>The hit a click selected, while the selection is just that.</summary>
    private (string Lane, double Time)? _selectedHit;

    /// <summary>Hits a timing update was not sure about, selected wherever they are: Delete takes them; any other selection lets them go.</summary>
    public IReadOnlyList<(string Lane, double Time)> HitsToCheck
    {
        get => _hitsToCheck;
        set { if (_hitsToCheck.Count == 0 && value.Count == 0) return; _hitsToCheck = value; Changed?.Invoke(); }
    }
    private IReadOnlyList<(string Lane, double Time)> _hitsToCheck = [];

    /// <summary>A click on a hit: the time selection becomes that hit's; with <paramref name="extend"/> (Shift) it grows to it, over the lanes between.</summary>
    public void SelectHit(string lane, double time, bool extend = false)
    {
        if (Project is not { } p) return;
        double cell = CellAt(time);
        var times = p.Hits.Where(h => string.Equals(h.Instrument, lane, StringComparison.OrdinalIgnoreCase) && !h.Silent).Select(h => h.OutputTime);
        var (start, end) = LaneClicks.SpanOf(time, cell, times);
        if (extend && Selection is { } s)
            Select(new Span(Math.Min(s.Start, start), Math.Max(s.End, end)), SelectionLanes is { } lanes ? LanesOver([.. lanes, lane]) : null);
        else
        {
            Select(new Span(start, end), [lane]);
            _selectedHit = (lane, time);
        }
    }

    /// <summary>The drum lanes from the topmost of these tracks to the lowest; MIDI tracks between are passed over (time selections hold hits).</summary>
    public List<string> LanesOver(IReadOnlyCollection<string> tracks)
    {
        var order = studio.TrackOrder();
        var rows = tracks.Select(t => order.FindIndex(o => o.Equals(t, StringComparison.OrdinalIgnoreCase))).Where(i => i >= 0).ToList();
        return rows.Count == 0 ? [.. tracks] : [.. order.Skip(rows.Min()).Take(rows.Max() - rows.Min() + 1).Where(l => !TrackOrder.IsMidi(l))];
    }

    public bool Covers(string lane) => Selection is not null && (SelectionLanes is null || SelectionLanes.Contains(lane, StringComparer.OrdinalIgnoreCase));

    public void SelectAll() { if (Project is { } p) Select(new Span(0, p.Mix.DurationSeconds), null); }

    private Dictionary<string, List<double>> HitsIn(IEnumerable<string> lanes, Span s, double at) =>
        lanes.ToDictionary(id => id, id => (Project?.Hits ?? [])
            .Where(h => string.Equals(h.Instrument, id, StringComparison.OrdinalIgnoreCase) && !h.Silent
                        && h.OutputTime >= s.Start - 0.0005 && h.OutputTime < s.End - 0.0005)
            .Select(h => h.OutputTime - s.Start + at).ToList(), StringComparer.OrdinalIgnoreCase);

    private static int Count(Dictionary<string, List<double>> lanes) => lanes.Values.Sum(l => l.Count);

    /// <summary>Applies an edit as one undo step, then redraws. Returns a message for the status bar.</summary>
    private string Edit(Func<ProjectSession, string> change)
    {
        if (Project is not { } p) return "";
        try
        {
            string message = change(p);
            studio.Changed();
            Changed?.Invoke();
            return message;
        }
        catch (ArgumentException e) { return e.Message; }
    }

    public string Copy()
    {
        if (Selection is not { } s) return "Select a time range first.";
        _clipboard = (s.Length, HitsIn(Lanes, s, 0));
        _automationClipboard = AutomationIn(Lanes, s);
        CopiedLast.PutOther();
        return $"Copied {Hits(Count(_clipboard.Value.Lanes))} from {_clipboard.Value.Lanes.Count} lane{(_clipboard.Value.Lanes.Count == 1 ? "" : "s")}{AutomationNote(_automationClipboard.Sum(copy => copy.Curves.Count))}.";
    }

    public string Cut()
    {
        string copied = Copy();
        return Selection is null ? copied : Delete("Cut");
    }

    public string Delete(string verb = "Deleted")
    {
        if (Selection is null && HitsToCheck is { Count: > 0 } check)
        {
            HitsToCheck = [];
            return Edit(p => $"{verb} {Hits(p.DeleteHits(check))}.");
        }
        if (Selection is not { } s) return "";
        var lanes = Lanes.ToList();
        return Edit(p => $"{verb} {Hits(p.DeleteHits(lanes, s.Start, s.End))}.");
    }

    /// <summary>At the selection's start, else at <paramref name="playhead"/>; one lane copied goes into the selected lane, several into the same lanes.</summary>
    public string Paste(double playhead)
    {
        if (_clipboard is not { } clip) return "Nothing copied.";
        double at = Selection?.Start ?? SnapTime(playhead);
        var copied = clip.Lanes.ToList();
        bool one = copied.Count == 1 && SelectedLane is { } lane && LaneIds.Contains(lane, StringComparer.OrdinalIgnoreCase);
        var targets = one
            ? [new KeyValuePair<string, List<double>>(SelectedLane!, copied[0].Value)]
            : copied.Where(c => LaneIds.Contains(c.Key, StringComparer.OrdinalIgnoreCase)).ToList();
        if (targets.Count == 0) return "Select a lane to paste into.";
        var lanes = targets.ToDictionary(t => t.Key, t => t.Value.Select(x => x + at).ToList());
        var onto = targets.ToDictionary(t => one ? copied[0].Key : t.Key, t => t.Key, StringComparer.OrdinalIgnoreCase);
        string message = Put("Pasted", p => p.PasteHits(lanes, at, at + clip.Length), _automationClipboard, at, onto);
        Select(new Span(at, at + clip.Length), lanes.Keys.ToList());
        return message;
    }

    /// <summary>The selection after itself (the selection moves onto the copy); with no selection, the selected lane.</summary>
    public string Duplicate()
    {
        if (Selection is not { } s)
        {
            if (SelectedLane is not { } lane || lane.StartsWith("group:", StringComparison.Ordinal) || lane == HSAssist.Server.Playback.MainTrack.Id) return "";
            // A MIDI track or a lane: copied with everything it has (Live's Ctrl+D on a track).
            if (Midi.MidiStore.TrackOf(lane) is { } track)
            {
                if (studio.Midi.Duplicate(track) is not { } twinTrack) return "";
                SelectedLane = Midi.MidiStore.LaneOf(twinTrack.Id);
                studio.Changed();
                return $"Duplicated {studio.NameOf(lane)} as {twinTrack.Name}.";
            }
            return Edit(p => { string twin = p.DuplicateInstrument(lane); LaneCopy.Copy(p, lane, twin); SelectedLane = twin; return $"Duplicated {TrackNames.Of(p, lane)} as {TrackNames.Of(p, twin)}."; });
        }
        var copy = HitsIn(Lanes, s, s.End);
        string message = Put("Duplicated", p => p.PasteHits(copy, s.End, s.End + s.Length), AutomationIn(Lanes, s), s.End, Same);
        Select(new Span(s.End, s.End + s.Length), SelectionLanes);
        return message;
    }

    /// <summary>Drops a dragged selection: moves its hits by <paramref name="offset"/>, or copies them.</summary>
    public string Drop(double offset, bool copy)
    {
        if (Selection is not { } s || Math.Abs(offset) < 0.002) return "";
        var moved = HitsIn(Lanes, s, s.Start + offset);
        string message = Put(copy ? "Copied" : "Moved", p => p.PasteHits(moved, s.Start + offset, s.End + offset, copy ? null : s.Start, copy ? null : s.End),
                             copy ? AutomationIn(Lanes, s) : [], s.Start + offset, Same);
        Select(new Span(s.Start + offset, s.End + offset), SelectionLanes);
        return message;
    }

    public string AddHits(string lane, IReadOnlyList<double> times) => Edit(p => { p.AddHits(lane, times); return $"Drew {times.Count} hit{(times.Count == 1 ? "" : "s")} on {TrackNames.Of(p, lane)}."; });
    public string AddHit(string lane, double t) => Edit(p => { p.AddHit(lane, SnapTime(t)); return ""; });
    public string RemoveHit(string lane, double time) => Edit(p => { p.RejectHit(lane, time); return ""; });
    public string MoveHit(string lane, double from, double to, bool copy)
    {
        // The selected hit takes its selection along (a copy: onto the copy, as a dragged selection's).
        bool selected = _selectedHit is { } own && own.Lane.Equals(lane, StringComparison.OrdinalIgnoreCase)
                        && Project?.Hits.Any(h => string.Equals(h.Instrument, lane, StringComparison.OrdinalIgnoreCase) && h.Time == from && Math.Abs(h.OutputTime - own.Time) < 0.0005) == true;
        string message = Edit(p => { if (copy) p.AddHit(lane, to); else p.MoveHit(lane, from, to); return ""; });
        if (selected && Project?.Hits.Where(h => string.Equals(h.Instrument, lane, StringComparison.OrdinalIgnoreCase) && !h.Silent).MinBy(h => Math.Abs(h.OutputTime - to)) is { } moved)
            SelectHit(lane, moved.OutputTime);
        return message;
    }

    // ---- Loop (Live's conventions) ---------------------------------------------------------

    /// <summary>Ctrl+L: loops the selection (the brace moves onto it, loop on); otherwise switches looping; with no brace yet, the section at the playhead.</summary>
    public void LoopSelection(double playhead)
    {
        if (Selection is { } s && (Loop is not { } l || Math.Abs(l.Start - s.Start) > 0.002 || Math.Abs(l.End - s.End) > 0.002))
        {
            Loop = s;
            LoopOn = true;
        }
        else if (Loop is null && Project is { } p && p.BarPlan().FirstOrDefault(x => playhead >= x.Start && playhead < x.End) is { } section)
        {
            Loop = new Span(Math.Max(0, section.Start), Math.Min(p.Mix.DurationSeconds, section.End));
            LoopOn = true;
        }
        else LoopOn = !LoopOn;
        Changed?.Invoke();
    }

    public void SetLoop(Span? loop, bool? on = null)
    {
        Loop = loop is { Length: > 0.02 } l ? l : null;
        if (on is { } value) LoopOn = value;
        if (Loop is null) LoopOn = false;
        Changed?.Invoke();
    }

    public void SwitchLoop() { if (Loop is not null) { LoopOn = !LoopOn; Changed?.Invoke(); } }

    /// <summary>Ctrl+Shift+L, or a click on the brace: selects what the loop holds.</summary>
    public void SelectLoop() { if (Loop is { } l) Select(l, null); }

    /// <summary>After clicking the brace: Left/Right by a grid cell, Up/Down by its length, Ctrl+Up/Down double or halve it.</summary>
    public void NudgeLoop(int cells, int lengths, int scale)
    {
        if (Loop is not { } l || Project is not { } p) return;
        int d = Division(p.Grid);
        double Cell(double t, int by) => p.Grid.TimeAt(Math.Round(p.Grid.BeatPosition(t) * d + by) / d);
        Span next = scale > 0 ? new(l.Start, l.Start + l.Length * 2)
            : scale < 0 ? new(l.Start, l.Start + Math.Max(0.05, l.Length / 2))
            : lengths != 0 ? new(l.Start + lengths * l.Length, l.End + lengths * l.Length)
            : new(Cell(l.Start, cells), Cell(l.End, cells));
        if (next.Start < 0 || next.End > p.Mix.DurationSeconds + 0.01) return;
        SetLoop(next);
    }

    // ---- Mutes and solos -----------------------------------------------------------------------

    public void Toggle(HashSet<string> set, string lane)
    {
        if (!set.Remove(lane)) set.Add(lane);
        Changed?.Invoke();
    }

    private List<TrackGroup> Groups => Project is { } p ? TrackGroups.Load(p) : [];
    private List<string> AllTracks => [.. LaneIds, .. studio.Midi.Tracks.Select(t => Midi.MidiStore.LaneOf(t.Id))];

    /// <summary>Whether a track that is there is armed (a deleted one's switch waits for undo).</summary>
    public bool AnyArmed => TrackSwitches.On(Armed, AllTracks, []).Count > 0;

    /// <summary>The tracks and groups changed: see <see cref="TrackSwitches.Forget"/>.</summary>
    public void ForgetSwitches(IReadOnlySet<string>? before, IReadOnlySet<string> now, bool undone)
    {
        foreach (var set in new[] { Muted, Soloed, Armed }) set.RemoveWhere(k => TrackSwitches.Forget(k, before, now, undone));
    }

    /// <summary>What the export leaves out: what is switched off, not what a solo silences.</summary>
    public HSAssist.Server.OsuEndpoints.ExportMutes Mutes() => new(TrackSwitches.On(Muted, AllTracks, Groups), TrackSwitches.On(Soloed, AllTracks, Groups).Count > 0);

    /// <summary>What the engine leaves silent: muted lanes, and every lane not soloed when any is.</summary>
    public List<string> Silenced() => TrackSwitches.Silenced(AllTracks, Groups, Muted, Soloed);
}
