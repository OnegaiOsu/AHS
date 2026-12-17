using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HSAssist.Core.Automation;
using HSAssist.Core.Refinement;
using HSAssist.Server;
using HSAssist.Server.Playback;

namespace HSAssist.Desktop.Timeline;

/// <summary>
/// The arrangement: the ruler, the song's waveform, one track per lane (heads on the left), the
/// playhead over them and Live's overview strip above the ruler. Ctrl+wheel zooms around the pointer, Shift+wheel
/// (or a sideways swipe, or a plain wheel over the ruler) scrolls the song, a plain wheel scrolls
/// the lanes; + and - zoom, 0 fits the song, F follows the playhead. In the ruler: click to set
/// where Play starts, drag to select time on every lane, click a section to select it; the loop
/// brace as in Live (drag its middle or ends, drag the empty strip for a new one, click to select it).
/// </summary>
public sealed class TimelinePanel : Grid
{
    public const double HeadWidth = 220, RulerHeight = 46, SongHeight = 70, LaneHeight = 64;
    private readonly Studio _studio;
    private readonly Func<double> _cursor;
    private readonly Action<double> _setCursor;
    private readonly TimelineView _view = new();
    private readonly StackPanel _heads = new(), _tracks = new();
    private readonly Ruler _ruler;
    private readonly Playhead _playhead;
    private readonly Overview _overview;
    private readonly ScrollViewer _vertical;
    private Waveform? _wave;
    private (double Position, long At, bool Playing) _clock;
    private bool _animating, _simulated;
    /// <summary>The brace was clicked last: the arrows move it.</summary>
    private bool _braceFocus;
    private RulerGesture? _rulerGesture;

    private sealed class RulerGesture
    {
        public required string Kind;          // "start", "end", "move", "draw", "select", "seek"
        public required double DownX, DownTime;
        public Span? Original;
        public bool Moved;
    }

    public TimelinePanel(Studio studio, Func<double> cursor, Action<double> setCursor)
    {
        _studio = studio;
        _cursor = cursor;
        _setCursor = setCursor;
        Editing = new Editing(studio, _view);
        // Rows: the overview, the ruler, the tracks (scrolling), Main (pinned). Above the heads: the
        // zoom buttons and the grid, where Live keeps its arrangement's view controls.
        RowDefinitions = new RowDefinitions($"{Overview.StripHeight},{RulerHeight},*,Auto");
        ColumnDefinitions = new ColumnDefinitions($"{HeadWidth},*");
        ClipToBounds = true;

        var zoom = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        foreach (var (icon, tip, act) in new (string, string, Action)[]
                 {
                     ("minus", "Zoom out (-)", () => _view.ZoomBy(1 / 1.5, PlayheadX())), ("fit", "Whole song (0)", _view.Fit), ("plus", "Zoom in (+)", () => _view.ZoomBy(1.5, PlayheadX())),
                 })
        {
            var b = Icons.On(new Button { Padding = new Thickness(5, 0), Height = 22, MinHeight = 0 }, icon, tip, 12);
            b.Click += (_, _) => act();
            zoom.Children.Add(b);
        }
        var viewHead = new StackPanel
        {
            Spacing = 3, Margin = new Thickness(6, 4), VerticalAlignment = VerticalAlignment.Center,
            Children = { zoom, new GridBar(Editing) },
        };
        var rulerHead = new Border { Background = Look.SurfaceBrush, BorderBrush = Look.LineBrush, BorderThickness = new Thickness(0, 0, 1, 1), Child = viewHead };
        SetRowSpan(rulerHead, 2);
        Children.Add(rulerHead);
        _overview = new Overview(studio, _view);
        SetColumn(_overview, 1);
        Children.Add(_overview);
        _ruler = new Ruler(studio, _view, () => Editing.Loop is { } l ? (l.Start, l.End, Editing.LoopOn) : null);
        SetColumn(_ruler, 1);
        SetRow(_ruler, 1);
        Children.Add(_ruler);

        var rows = new Grid { ColumnDefinitions = new ColumnDefinitions($"{HeadWidth},*") };
        rows.Children.Add(_heads);
        SetColumn(_tracks, 1);
        rows.Children.Add(_tracks);
        SetColumnSpan(_dropLine, 2);
        rows.Children.Add(_dropLine);
        // Lanes reorder by dragging a head up or down (as in Live): a line shows where it goes.
        _heads.AddHandler(PointerPressedEvent, OnHeadsPressed, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _heads.AddHandler(PointerMovedEvent, OnHeadsMoved, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        _heads.AddHandler(PointerReleasedEvent, OnHeadsReleased, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        _vertical = new ScrollViewer { Content = rows, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        SetRow(_vertical, 2);
        SetColumnSpan(_vertical, 2);
        Children.Add(_vertical);

        _playhead = new Playhead(_view, PlayheadTime, () => _clock.Playing) { IsHitTestVisible = false };
        SetColumn(_playhead, 1);
        SetRow(_playhead, 1);
        SetRowSpan(_playhead, 3);
        _playhead.ZIndex = 10;
        Children.Add(_playhead);

        // Pinned rows (Main) under the scrolling tracks, always in view.
        var pinnedRows = new Grid { ColumnDefinitions = new ColumnDefinitions($"{HeadWidth},*") };
        var pinnedBorder = new Border { BorderBrush = Look.LineStrongBrush, BorderThickness = new Thickness(0, 2, 0, 0), Child = pinnedRows };
        pinnedRows.Children.Add(_pinnedHeads);
        SetColumn(_pinnedTracks, 1);
        pinnedRows.Children.Add(_pinnedTracks);
        SetRow(pinnedBorder, 3);
        SetColumnSpan(pinnedBorder, 2);
        Children.Add(pinnedBorder);

        _view.Changed += OnViewChanged;
        _tracks.SizeChanged += (_, e) => _view.SetWidth(e.NewSize.Width);
        studio.StatusChanged += OnStatus;
        // Ghost hits: found again a moment after any edit (off the UI thread), accepted or dismissed on the lanes.
        studio.ProjectChanged += FindGhostsSoon;
        Editing.GhostAccepted += AcceptGhosts;
        Editing.GhostDismissed += DismissGhost;
        Editing.Changed += OnEditingChanged;
        studio.Midi.Changed += Redraw;
        AddHandler(PointerWheelChangedEvent, OnWheel, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, (_, _) => _braceFocus = false, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _ruler.PointerPressed += OnRulerPressed;
        _ruler.PointerMoved += OnRulerMoved;
        _ruler.PointerReleased += OnRulerReleased;
        Rebuild();
    }

    public TimelineView View => _view;
    public Editing Editing { get; }
    /// <summary>Where Play starts (the start point).</summary>
    public double StartPoint() => _cursor();
    private readonly Dictionary<string, AutomationTarget> _automation = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>After opening a project, or an edit that adds or removes lanes.</summary>
    public void Rebuild()
    {
        _heads.Children.Clear();
        _tracks.Children.Clear();
        _pinnedHeads.Children.Clear();
        _pinnedTracks.Children.Clear();
        _rows.Clear();
        _meters.Clear();
        Links.Clear();
        if (_studio.Project is not { } p) return;
        if (_heightsFor != p.OutDir)
        {
            // Another project: how it was listened to last time (mutes, solos, stems, automation rows).
            _heights = new RowHeights(p.OutDir);
            _heightsFor = p.OutDir;
            Editing.Muted.Clear(); Editing.Muted.UnionWith(_heights.Muted);
            Editing.Soloed.Clear(); Editing.Soloed.UnionWith(_heights.Soloed);
            Editing.AutomationShown.Clear(); Editing.AutomationShown.UnionWith(_heights.Automation);
            _studio.Stems.Clear();
            foreach (string stem in _heights.StemsOn) _studio.Stems[stem] = _studio.LevelOf($"stem:{stem}", 1);
            _studio.SongWithoutDrums = _heights.SongWithoutDrums;
            Editing.ShowGhosts = _heights.ShowGhosts;
            Editing.Armed.Clear(); Editing.Armed.UnionWith(_heights.Armed);
            Editing.Key = _heights.Key;
            Editing.RecordKeys.Clear();
            foreach (var (lane, name) in _heights.RecordKeys) if (Enum.TryParse<Avalonia.Input.Key>(name, out var k)) Editing.RecordKeys[lane] = k;
            _studio.Recording = Editing.Armed.Count > 0;
            if (_studio.Stems.Count > 0) _stemsOpen = true;
            Dispatcher.UIThread.Post(OnEditingChanged);
        }
        else SaveHeightsSoon();      // a rebuild follows every switch on a head: keep what it shows
        int number = 0;
        _view.Duration = p.Mix.DurationSeconds;
        if (_wave is null)
        {
            var mix = p.Mix;
            _ = Task.Run(() =>
            {
                var wave = new Waveform(mix);
                Dispatcher.UIThread.Post(() => { _wave = wave; Redraw(); });
            });
        }
        AddRow("song", SongHead(), new WaveTrack(_studio, _view, () => _wave, Look.Original), SongHeight);
        AddStems(p);
        var groups = HSAssist.Server.TrackGroups.Load(p);
        // A track that was deleted leaves its group (a group with none left goes, with its devices).
        var known = new HashSet<string>(p.Instruments.Concat(_studio.Midi.Tracks.Select(t => Midi.MidiStore.LaneOf(t.Id))), StringComparer.OrdinalIgnoreCase);
        if (groups.Any(g => g.Members.Any(m => !known.Contains(m))))
        {
            groups = HSAssist.Server.TrackGroups.Without(groups, known);
            HSAssist.Server.TrackGroups.Save(p, groups);
        }
        var shown = new HashSet<string>();
        // A group's head comes before its first track; a folded group hides its tracks.
        bool Grouped(string lane)
        {
            if (HSAssist.Server.TrackGroups.Of(groups, lane) is not { } g) return false;
            if (shown.Add(g.Id)) AddRow(g.Key, GroupHead(g), new Border { Background = Look.SurfaceBrush }, 30);
            return g.Folded;
        }
        foreach (var lane in p.Lanes)
        {
            if (Grouped(lane.Id)) { ++number; continue; }
            var (laneHead, laneTrack) = WithAutomation(lane.Id, LaneHead(lane, ++number), new LaneTrack(_studio, _view, Editing, lane, LaneUnder));
            AddRow(lane.Id, laneHead, laneTrack, LaneHeight, minHeight: Editing.AutomationShown.Contains(lane.Id) ? 86 : 0);
        }
        foreach (var track in _studio.Midi.Tracks)
        {
            string midiLane = Midi.MidiStore.LaneOf(track.Id);
            if (Grouped(midiLane)) { ++number; continue; }
            // A MIDI track's automation: volume (after its instrument), pan, pitch (semitones), and its plug-ins' parameters.
            var (midiHead, midiTrack) = WithAutomation(midiLane, MidiHead(track, ++number), new Midi.MidiLane(_studio, _view, Editing, _studio.Midi, track.Id));
            AddRow(midiLane, midiHead, midiTrack, LaneHeight, minHeight: Editing.AutomationShown.Contains(midiLane) ? 86 : 0);
        }
        // Main (as in Live): pinned under the tracks, always in view; its fader, devices and automation ride on every lane.
        var (mainHead, mainTrack) = WithAutomation(MainTrack.Id, MainHead(), new Border { Background = Look.SurfaceBrush });
        AddRow(MainTrack.Id, mainHead, mainTrack, 52, pinned: true, minHeight: Editing.AutomationShown.Contains(MainTrack.Id) ? 80 : 0);
        if (Editing.Ghosts is null) FindGhostsSoon();
        if (p.Lanes.Count == 0 && _studio.Midi.Tracks.Count == 0)
            AddRow(null, new Border { Background = Look.RaisedBrush, Child = new TextBlock { Text = "No lanes (Ctrl+T)", Foreground = Look.MutedBrush, Margin = new Thickness(10), TextWrapping = TextWrapping.Wrap } },
                   new Border { Background = Look.BgBrush }, LaneHeight);
    }

    private static string Capital(string id) => id.Length == 0 ? id : char.ToUpperInvariant(id[0]) + id[1..];

    private sealed record Row(string? Key, Control Head, Border Track, bool Pinned);
    /// <summary>Rows pinned under the scrolling tracks (Main), always in view.</summary>
    private readonly StackPanel _pinnedHeads = new(), _pinnedTracks = new();
    private readonly List<Row> _rows = [];
    private readonly Dictionary<string, MiniMeter> _meters = new(StringComparer.OrdinalIgnoreCase);
    private RowHeights _heights = new(null);
    private string? _heightsFor;
    private DispatcherTimer? _saveHeights;
    private (Row Row, double DownY, double DownHeight)? _resizing;

    /// <summary>
    /// One track: its head on the left, its track on the right, one height. A keyed row can be resized
    /// (Alt+wheel over it, or drag the bottom edge of its head); its height is kept in view.json.
    /// </summary>
    /// <summary>
    /// A track with its automation shown (A): the curve drawn over the track itself (Live's automation
    /// mode: clicks then edit the curve), and its parameter, step and Clear on the head's last line.
    /// </summary>
    private (Control Head, Control Track) WithAutomation(string lane, Control head, Control track)
    {
        if (!Editing.AutomationShown.Contains(lane)) return (head, track);
        if (!_automation.TryGetValue(lane, out var target)) _automation[lane] = target = new AutomationTarget();
        var overlay = new AutomationTrack(_studio, _view, Editing, lane, target) { Overlay = true };
        var controls = AutomationTrack.Controls(_studio, lane, target, overlay);
        controls.Margin = new Thickness(12, 0, 2, 4);
        var wrapped = new DockPanel { Background = Look.RaisedBrush };
        DockPanel.SetDock(controls, Dock.Bottom);
        wrapped.Children.Add(controls);
        wrapped.Children.Add(head);
        return (wrapped, new Panel { Children = { track, overlay } });
    }

    /// <summary>The keys of the rows shown now (the checks).</summary>
    public IReadOnlyList<string> RowKeys => [.. _rows.Select(r => r.Key).OfType<string>()];

    private void AddRow(string? key, Control head, Control track, double height, bool pinned = false, double minHeight = 0)
    {
        if (key is not null) height = _heights.Of(key, height);
        height = Math.Max(height, minHeight);
        head.Height = height;
        head.ClipToBounds = true;
        var border = new Border { BorderBrush = Look.LineBrush, BorderThickness = new Thickness(0, 0, 0, 1), Child = track, Height = height };
        var row = new Row(key, head, border, pinned);
        _rows.Add(row);
        (pinned ? _pinnedHeads : _heads).Children.Add(head);
        (pinned ? _pinnedTracks : _tracks).Children.Add(border);
        if (key is null) return;
        bool NearEdge(PointerEventArgs e) => e.GetPosition(head).Y >= head.Bounds.Height - 5;
        head.AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (_resizing is { } r && r.Row == row) { SetHeight(row, r.DownHeight + e.GetPosition(this).Y - r.DownY); return; }
            head.Cursor = NearEdge(e) ? new Cursor(StandardCursorType.SizeNorthSouth) : null;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        head.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!NearEdge(e) || !e.GetCurrentPoint(head).Properties.IsLeftButtonPressed) return;
            _resizing = (row, e.GetPosition(this).Y, head.Bounds.Height);
            e.Pointer.Capture(head);
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        head.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (_resizing is null) return;
            _resizing = null;
            e.Pointer.Capture(null);
            SaveHeightsSoon();
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private void SetHeight(Row row, double height)
    {
        if (row.Key is null) return;
        height = _heights.Set(row.Key, height);
        row.Head.Height = height;
        row.Track.Height = height;
        SaveHeightsSoon();
    }

    /// <summary>The tracks scrolled to the last (Main), for the unattended check's picture.</summary>
    public void ScrollToEnd() => _vertical.ScrollToEnd();

    // ---- Reordering lanes (drag a head) ----------------------------------------------------------

    private readonly Border _dropLine = new() { Height = 3, Background = Look.AccentBrush, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false, IsVisible = false };
    private (string Lane, double DownY, bool Dragging)? _laneDrag;

    /// <summary>One draggable thing in the track list: a lane, or a group (its head and its shown tracks), with where it sits.</summary>
    private sealed record Block(string Key, double Top, double Bottom, string? Group, bool Midi);

    /// <summary>
    /// The blocks from the top: each lane or MIDI track (with its automation row), each group's head (a
    /// group block also covers its shown tracks, and each of those tracks is a block of its own too).
    /// </summary>
    private List<Block> Blocks()
    {
        var blocks = new List<Block>();
        var lanes = _studio.Project?.Instruments ?? [];
        var groups = _studio.Project is { } p ? HSAssist.Server.TrackGroups.Load(p) : [];
        double y = 0;
        int open = -1;                // the group block the rows are inside of
        foreach (var row in _rows.Where(r => !r.Pinned))
        {
            double h = row.Track.Bounds.Height;
            string? k = row.Key;
            if (k is not null && k.StartsWith("group:", StringComparison.Ordinal) && groups.FirstOrDefault(g => g.Key == k) is { } g)
            {
                blocks.Add(new Block(k, y, y + h, null, Midi.MidiStore.TrackOf(g.Members[0]) is not null));
                open = blocks.Count - 1;
            }
            else if (k is not null && (lanes.Contains(k, StringComparer.OrdinalIgnoreCase) || Midi.MidiStore.TrackOf(k) is not null))
            {
                string? own = HSAssist.Server.TrackGroups.Of(groups, k)?.Key;
                blocks.Add(new Block(k, y, y + h, own, Midi.MidiStore.TrackOf(k) is not null));
                if (own is not null && open >= 0 && blocks[open].Key == own) blocks[open] = blocks[open] with { Bottom = y + h };
                else open = -1;
            }
            else if (k is not null && k.StartsWith("auto:", StringComparison.Ordinal) && blocks.Count > 0 && string.Equals(blocks[^1].Key, k[5..], StringComparison.OrdinalIgnoreCase))
            {
                blocks[^1] = blocks[^1] with { Bottom = y + h };
                if (blocks[^1].Group is { } own && open >= 0 && blocks[open].Key == own) blocks[open] = blocks[open] with { Bottom = y + h };
            }
            y += h;
        }
        return blocks;
    }

    private void OnHeadsPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(_heads).Properties.IsLeftButtonPressed) return;
        // A head's own controls (boxes, buttons, the colour strip, its resize edge) keep their drags.
        for (var v = e.Source as Avalonia.Visual; v is not null && v != _heads; v = v.GetVisualParent())
            if (v is DragBox or Button or ToggleButton or ComboBox or TextBox or NumericUpDown or Slider || (v is InputElement { Cursor: not null } && v is Border)) return;
        double y = e.GetPosition(_heads).Y;
        // A group's head drags the whole group; a track's head, the track (a track inside a group's block is its own block).
        var all = Blocks();
        var block = all.Where(b => y >= b.Top && y < b.Bottom).OrderBy(b => b.Bottom - b.Top).FirstOrDefault();
        _laneDrag = block is null ? null : (block.Key, y, false);
    }

    /// <summary>
    /// Where a drag of a lane (or a group's key) would land: its index among the other units of its kind
    /// (a group counts as one; a track of a group moves among its group's tracks only) and where the line goes.
    /// </summary>
    private int DropIndex(double y, string subject, out double lineY)
    {
        var all = Blocks();
        var self = all.FirstOrDefault(b => string.Equals(b.Key, subject, StringComparison.OrdinalIgnoreCase));
        bool midi = self?.Midi ?? Midi.MidiStore.TrackOf(subject) is not null;
        var others = self?.Group is { } own
            ? all.Where(b => b.Group == own && !string.Equals(b.Key, subject, StringComparison.OrdinalIgnoreCase)).ToList()
            : all.Where(b => b.Group is null && !string.Equals(b.Key, subject, StringComparison.OrdinalIgnoreCase) && b.Midi == midi).ToList();
        int index = others.Count(b => (b.Top + b.Bottom) / 2 < y);
        lineY = others.Count == 0 ? self?.Top ?? 0 : index < others.Count ? others[index].Top : others[^1].Bottom;
        return index;
    }

    private void OnHeadsMoved(object? sender, PointerEventArgs e)
    {
        if (_laneDrag is not { } d || _resizing is not null) return;
        double y = e.GetPosition(_heads).Y;
        if (!d.Dragging)
        {
            if (Math.Abs(y - d.DownY) < 6) return;
            _laneDrag = d with { Dragging = true };
            e.Pointer.Capture(_heads);
            _heads.Cursor = new Cursor(StandardCursorType.DragMove);
        }
        DropIndex(y, d.Lane, out double lineY);
        _dropLine.Margin = new Thickness(0, Math.Max(0, lineY - 1.5), 0, 0);
        _dropLine.IsVisible = true;
    }

    private void OnHeadsReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_laneDrag is not { } d) return;
        _laneDrag = null;
        _dropLine.IsVisible = false;
        _heads.Cursor = null;
        if (!d.Dragging) return;
        e.Pointer.Capture(null);
        e.Handled = true;
        int index = DropIndex(e.GetPosition(_heads).Y, d.Lane, out _);
        MoveUnit(d.Lane, index);
    }

    /// <summary>
    /// A drag's drop: a lane or a whole group (its key) to a place among the other units of its kind, one
    /// undo step. A group's tracks go with it, in their order; groups stay together after any move.
    /// </summary>
    public void MoveUnit(string subject, int index)
    {
        if (_studio.Project is not { } p) return;
        var groups = HSAssist.Server.TrackGroups.Load(p);
        bool midi = subject.StartsWith("group:", StringComparison.Ordinal)
            ? groups.FirstOrDefault(g => g.Key == subject) is { } g && Midi.MidiStore.TrackOf(g.Members[0]) is not null
            : Midi.MidiStore.TrackOf(subject) is not null;
        try
        {
            if (midi)
            {
                var order = _studio.Midi.Tracks.Select(t => Midi.MidiStore.LaneOf(t.Id)).ToList();
                _studio.Midi.Reorder(HSAssist.Server.TrackGroups.Move(order, groups, subject, index).Select(l => Midi.MidiStore.TrackOf(l)!).ToList());
            }
            else p.SetLaneOrder(HSAssist.Server.TrackGroups.Move(p.Instruments, groups, subject, index));
            _studio.Changed();
            Rebuild();
        }
        catch (ArgumentException e) { _studio.Say(e.Message); }
    }

    /// <summary>A lane moved to a place among the lanes (one undo step; the order is the project's).</summary>
    public void MoveLane(string lane, int index)
    {
        if (_studio.Project is not { } p) return;
        if (Midi.MidiStore.TrackOf(lane) is { } trackId) { _studio.Midi.Move(trackId, index); _studio.Changed(); Rebuild(); return; }
        try { p.MoveLane(lane, index); _studio.Changed(); Rebuild(); }
        catch (ArgumentException e) { _studio.Say(e.Message); }
    }

    /// <summary>A track's height by its key (the unattended check); returns the height it got.</summary>
    public double SetRowHeight(string key, double height)
    {
        if (_rows.FirstOrDefault(r => r.Key == key) is not { } row) return 0;
        SetHeight(row, height);
        _heights.Save();
        return row.Head.Height;
    }

    /// <summary>The view state (heights, mutes, the key…) saved shortly.</summary>
    public void SaveView() => SaveHeightsSoon();

    private void SaveHeightsSoon()
    {
        _saveHeights ??= new DispatcherTimer(TimeSpan.FromMilliseconds(600), DispatcherPriority.Background, (_, _) =>
        {
            _saveHeights!.Stop();
            _heights.Muted = [.. Editing.Muted];
            _heights.Soloed = [.. Editing.Soloed];
            _heights.Automation = [.. Editing.AutomationShown];
            _heights.StemsOn = [.. _studio.Stems.Keys];
            _heights.SongWithoutDrums = _studio.SongWithoutDrums;
            _heights.ShowGhosts = Editing.ShowGhosts;
            _heights.Armed = [.. Editing.Armed];
            _heights.Key = Editing.Key;
            _heights.RecordKeys = Editing.RecordKeys.ToDictionary(kv => kv.Key, kv => kv.Value.ToString());
            _heights.Save();
        });
        _saveHeights.Stop();
        _saveHeights.Start();
    }

    /// <summary>The row under the pointer (the scrolling tracks, or the pinned ones under them).</summary>
    private Row? RowAt(PointerEventArgs e)
    {
        double py = e.GetPosition(_pinnedTracks).Y;
        bool pinned = py >= 0 && py < _pinnedTracks.Bounds.Height;
        double y = pinned ? py : e.GetPosition(_tracks).Y, top = 0;
        foreach (var row in _rows.Where(r => r.Pinned == pinned))
        {
            double h = row.Track.Bounds.Height;
            if (y >= top && y < top + h) return row;
            top += h;
        }
        return null;
    }

    /// <summary>The lane whose row is under the pointer (a selection dragged across lanes).</summary>
    private string? LaneUnder(PointerEventArgs e)
    {
        double y = e.GetPosition(_tracks).Y, top = 0;
        foreach (var child in _tracks.Children)
        {
            double h = child.Bounds.Height;
            if (y >= top && y < top + h) return child is Border { Child: LaneTrack t } ? t.Lane.Id : child is Border { Child: Panel { Children: [LaneTrack u, ..] } } ? u.Lane.Id : null;
            top += h;
        }
        return null;
    }

    /// <summary>A MIDI track's head: number (on/off), name (double-click renames), its instrument, clips and notes, remove.</summary>
    private Control MidiHead(HSAssist.Server.MidiTrack track, int number)
    {
        var p = _studio.Project!;
        string lane = Midi.MidiStore.LaneOf(track.Id);
        var instrument = HSAssist.Server.Chains.Load(p).Of(lane).Instrument;
        int notes = (track.Clips ?? []).Sum(c => Midi.MidiStore.Played(c).Count());
        var name = HeadName(track.Name);
        name.DoubleTapped += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not Window owner) return;
            if (await Prompt.Ask(owner, "Name of the MIDI track", track.Name) is { Length: > 0 } n) { _studio.Midi.Rename(track.Id, n); Rebuild(); }
        };
        var colour = track.Colour is { } own && Color.TryParse(own, out var parsed) ? new SolidColorBrush(parsed) : Look.MidiBrush;
        var activator = Chip(number.ToString(), !track.Muted, colour, "Track on/off", () => { _studio.Midi.Mute(track.Id); Rebuild(); });
        var solo = Chip("S", Editing.Soloed.Contains(lane), Look.AccentBrush, "Solo", () => { Editing.Toggle(Editing.Soloed, lane); Rebuild(); });
        var remove = Chip("icon:close", false, Look.AccentBrush, "Remove track", () => { _studio.Midi.Remove(track.Id); Editing.SelectedLane = null; Rebuild(); });
        // Freeze: the instrument rendered to audio, which plays instead (lighter); again to unfreeze.
        var freeze = Chip("❄", track.Frozen, Look.AccentBrush, track.Frozen ? "Frozen: click to unfreeze" : "Freeze (render to audio)", async () =>
        {
            if (track.Frozen) _studio.UnfreezeMidi(track.Id);
            else await _studio.FreezeMidi(track.Id);
            Rebuild();
        });
        // As a lane's head: number, S; volume and pan beside the instrument; clips and notes under it.
        void PickColour(Control at) => Swatches.Picker(hex => { _studio.Midi.SetColour(track.Id, hex); Rebuild(); }).ShowAt(at);
        var head = HeadFrame(lane, colour, PickColour, Controls(activator, solo, freeze, remove), name,
            Line(Detail(instrument?.Name ?? "no instrument: double-click one in Plug-ins"), Volume(lane, 1), PanBox(lane)),
            Detail(track.Frozen ? $"frozen · {notes} notes (edits play after unfreezing)" : $"{track.Clips?.Count ?? 0} clips · {notes} notes"));
        head.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(head).Properties.IsLeftButtonPressed || Editing.SelectedLane == lane) return;
            Editing.SelectedLane = lane;
            Rebuild();
        };
        // The same menu as a sample lane's (the colour is picked by clicking the colour strip).
        head.ContextMenu = new ContextMenu
        {
            ItemsSource = new[]
            {
                Item("Rename…", async () =>
                {
                    if (TopLevel.GetTopLevel(this) is not Window owner) return;
                    if (await Prompt.Ask(owner, "Name of the MIDI track", track.Name) is { Length: > 0 } n) { _studio.Midi.Rename(track.Id, n); Rebuild(); }
                }),
                Item("Duplicate the track", () => { if (_studio.Midi.Duplicate(track.Id) is { } copy) { Editing.SelectedLane = Midi.MidiStore.LaneOf(copy.Id); _studio.Changed(); Rebuild(); } }),
                Item("Remove the track", () => { _studio.Midi.Remove(track.Id); Editing.SelectedLane = null; Rebuild(); }),
            }.Concat(GroupItems(lane)).ToArray(),
        };
        return head;
    }

    private bool _stemsOpen;
    private readonly Dictionary<string, Waveform?> _stemWaves = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The stems group (click to open): the drum stem and each kit stem as audio tracks, muted until
    /// unmuted (then heard with the song, at their own level).
    /// </summary>
    private void AddStems(HSAssist.Server.ProjectSession p)
    {
        var names = new[] { "drums" }.Concat(p.Kit.Names.Select(n => $"kit_{n}")).ToList();
        var toggle = new Button { Content = Icons.WithLabel(_stemsOpen ? "fold-open" : "fold-shut", $"Stems ({names.Count}){(_studio.Stems.Count > 0 ? $" · {_studio.Stems.Count} on" : "")}", 12), Background = Brushes.Transparent, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        toggle.Click += (_, _) => { _stemsOpen = !_stemsOpen; Rebuild(); };
        ToolTip.SetTip(toggle, "Drum and kit stems");
        AddRow(null, toggle, new Border { Background = Look.SurfaceBrush }, 26);
        if (!_stemsOpen) return;
        foreach (string name in names)
        {
            if (!_stemWaves.ContainsKey(name))
            {
                _stemWaves[name] = null;
                var audio = name == "drums" ? p.Drums : p.Kit[name[4..]];
                _ = Task.Run(() => { var w = new Waveform(audio); Dispatcher.UIThread.Post(() => { _stemWaves[name] = w; Redraw(); }); });
            }
            bool on = _studio.Stems.ContainsKey(name);
            var unmute = Chip(on ? "On" : "Off", on, Look.AccentSoftBrush, on ? "On (mutes the song)" : "Off", () =>
            {
                if (!_studio.Stems.Remove(name)) _studio.Stems[name] = _studio.LevelOf($"stem:{name}", 1);
                _studio.ApplyMix();
                Rebuild();
            });
            // A stem's volume is kept with the project (levels "stem:name"); on or off is for now only.
            var fader = new DragBox(DragBox.DbOf(_studio.LevelOf($"stem:{name}", 1)), DragBox.Floor, 6, 0, 0.4, DragBox.Db, DragBox.VolumeFill, "Volume") { IsEnabled = on };
            fader.Changed += db => { if (_studio.Stems.ContainsKey(name)) { _studio.Stems[name] = DragBox.LevelOf(db); _studio.ApplyMix(); } };
            fader.Committed += db => _studio.SetLevel($"stem:{name}", DragBox.LevelOf(db));
            string label = name == "drums" ? "Drum stem" : $"{Capital(name[4..])} stem";
            var head = HeadFrame($"stem:{name}", Look.LineStrongBrush, null, Controls(unmute), new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center }, Line(null, fader, PanBox($"stem:{name}")), null, selectable: false);
            head.Background = Look.SurfaceBrush;
            AddRow($"stem:{name}", head, new WaveTrack(_studio, _view, () => _stemWaves.GetValueOrDefault(name), on ? Look.Original : Look.LineStrong), 52);
        }
    }

    /// <summary>
    /// The Song track: its fader, and [Stem] (the song with its drum stem taken out, to hear the lanes
    /// in place of its drums). Silent while any stem is on.
    /// </summary>
    private Control SongHead()
    {
        var stem = Chip("Stem", _studio.SongWithoutDrums, Look.AccentSoftBrush, _studio.SongWithoutDrums
            ? "Song without drums (click: whole song)"
            : "Song without drums", () =>
            {
                _studio.SongWithoutDrums = !_studio.SongWithoutDrums;
                _studio.ApplyMix();
                Rebuild();
            });
        Control second = _studio.SongSilenced
            ? Detail("silent while a stem is on")
            : Line(null, Volume("song", 1), PanBox("song"));
        var head = HeadFrame("song", Look.OriginalBrush, null, Controls(stem), HeadName(_studio.SongWithoutDrums ? "Song (no drums)" : "Song"), second, null, selectable: false);
        if (_studio.SongSilenced) head.Opacity = 0.6;
        return head;
    }

    /// <summary>Main's head: its fader, its meter (the loudest lane), click to see its devices.</summary>
    private Control MainHead()
    {
        var head = HeadFrame(MainTrack.Id, Look.InkBrush, null, null, HeadName("Main"), Line(Detail("master"), Volume(MainTrack.Id, 1), PanBox(MainTrack.Id)), null);
        ToolTip.SetTip(head, "Main: all tracks");
        head.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(head).Properties.IsLeftButtonPressed || Editing.SelectedLane == MainTrack.Id) return;
            Editing.SelectedLane = MainTrack.Id;
            Rebuild();
        };
        return head;
    }

    /// <summary>A track's volume as Live shows it: -inf to +6 dB, heard while dragging, saved on release.</summary>
    private DragBox Volume(string key, double fallback)
    {
        var box = new DragBox(DragBox.DbOf(_studio.LevelOf(key, fallback)), DragBox.Floor, 6, DragBox.DbOf(fallback), 0.4, DragBox.Db, DragBox.VolumeFill,
                              "Volume (double-click: reset)");
        box.Changed += db => _studio.PreviewLevel(key, DragBox.LevelOf(db));
        box.Committed += db =>
        {
            _studio.SetLevel(key, DragBox.LevelOf(db));
            if (key == MainTrack.Id) _studio.Changed();     // the transport's master box follows
        };
        Automate(box, key, AutomationParameter.Volume);
        return box;
    }

    // ---- Automation on the controls (Live's dot and override) ----------------------------------

    private AutomationLinks? _linksField;
    /// <summary>The controls in the heads that show automation (dot, follow, override).</summary>
    public AutomationLinks Links => _linksField ??= new AutomationLinks(_studio, Say);

    /// <summary>Controls showing automation (the unattended check).</summary>
    public IReadOnlyList<(string Lane, string Parameter, string State)> AutomatedControls => Links.Controls;

    /// <summary>Every display frame while playing: the song time (automated controls elsewhere follow it).</summary>
    public event Action<double>? PlayFrame;

    /// <summary>A lane (or Main) volume or pan box shows its curve (fader times the curve's hit volume, or knob plus curve).</summary>
    private void Automate(DragBox box, string lane, AutomationParameter parameter)
    {
        if (_studio.Project is null) return;
        var file = Links.File();
        if (!file.Has(lane, parameter)) return;
        Links.Bind(box, lane, AutomationFile.KeyOf(lane, parameter), $"{Capital(lane)} {parameter.ToString().ToLowerInvariant()}", (f, t) =>
        {
            var values = f.At(lane, t);
            return parameter == AutomationParameter.Volume
                ? DragBox.DbOf(_studio.LevelOf(lane)) + 20 * Math.Log10(0.995 * Math.Pow(values.Volume / 100, 1.5) + 0.005)
                : values.Pan * 50;
        });
    }

    /// <summary>Opens a lane's automation row on one of its device curves (a built-in's Show automation).</summary>
    public void ShowDeviceAutomation(string lane, string deviceKey)
    {
        Editing.AutomationShown.Add(lane);
        if (!_automation.TryGetValue(lane, out var target)) _automation[lane] = target = new AutomationTarget();
        target.DeviceKey = deviceKey;
        Rebuild();
    }

    /// <summary>A lane's (or Main's) pan as Live shows it: 50L to 50R; heard and exported once released.</summary>
    private DragBox PanBox(string lane)
    {
        var p = _studio.Project!;
        var box = new DragBox(HSAssist.Server.AutomationEndpoints.PanOf(p, lane) * 50, -50, 50, 0, 0.5, DragBox.Pan, DragBox.PanFill,
                              "Pan (double-click: centre)");
        box.Committed += v => { HSAssist.Server.AutomationEndpoints.SetPan(p, lane, Math.Round(v) / 50); _studio.Changed(); _studio.ApplyMix(); };
        Automate(box, lane, AutomationParameter.Pan);
        return box;
    }

    /// <summary>Record arm (as Live's): while playing, the lane's number key records a hit where you hear it.</summary>
    private Border Arm(string lane, int number)
    {
        string key = KeyName(RecordKeyOf(lane, number));
        var chip = Chip("icon:record", Editing.Armed.Contains(lane), Look.RecordBrush,
            $"Arm (records on {key}; right-click: change key)", () =>
            {
                if (!Editing.Armed.Remove(lane)) Editing.Armed.Add(lane);
                _studio.Recording = Editing.Armed.Count > 0;
                SaveHeightsSoon();
                Rebuild();
            });
        var pick = new MenuItem { Header = $"Record key: {key}…" };
        pick.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not Window owner) return;
            if (await KeyPicker.Ask(owner, lane, RecordKeyOf(lane, number)) is { } chosen)
            {
                foreach (var other in Editing.RecordKeys.Where(kv => kv.Value == chosen && kv.Key != lane).Select(kv => kv.Key).ToList()) Editing.RecordKeys.Remove(other);
                Editing.RecordKeys[lane] = chosen;
                SaveHeightsSoon();
                Rebuild();
                Say($"{lane} records with {KeyName(chosen)}.");
            }
        };
        chip.ContextMenu = new ContextMenu { ItemsSource = new[] { pick } };
        return chip;
    }

    /// <summary>A lane's record key: the one picked, else its number (1 to 9).</summary>
    private Avalonia.Input.Key RecordKeyOf(string lane, int number) =>
        Editing.RecordKeys.TryGetValue(lane, out var k) ? k : number is >= 1 and <= 9 ? Avalonia.Input.Key.D0 + number : Avalonia.Input.Key.None;

    public static string KeyName(Avalonia.Input.Key key) => key switch
    {
        >= Avalonia.Input.Key.D0 and <= Avalonia.Input.Key.D9 => ((int)(key - Avalonia.Input.Key.D0)).ToString(),
        >= Avalonia.Input.Key.NumPad0 and <= Avalonia.Input.Key.NumPad9 => $"Num {(int)(key - Avalonia.Input.Key.NumPad0)}",
        Avalonia.Input.Key.None => "no key",
        _ => key.ToString(),
    };

    /// <summary>
    /// While recording, a key that is an armed lane's record key records a hit there (before any
    /// shortcut the same key has). Returns whether it did.
    /// </summary>
    public bool TryRecord(KeyEventArgs e)
    {
        if (!_studio.IsRecording || _studio.Project is not { } p || e.KeyModifiers.HasFlag(KeyModifiers.Control)) return false;
        bool any = false;
        for (int i = 0; i < p.Lanes.Count; i++)
        {
            string lane = p.Lanes[i].Id;
            if (Editing.Armed.Contains(lane) && RecordKeyOf(lane, i + 1) == e.Key) { RecordLane(lane); any = true; }
        }
        return any;
    }

    /// <summary>A line under a head's name: something on the left, boxes on the right.</summary>
    /// <summary>
    /// A group's head (as Live's group track): fold, the group's mute and solo for all its tracks,
    /// its volume over theirs, ungroup. Right-click a track's head to group it.
    /// </summary>
    private Control GroupHead(HSAssist.Server.TrackGroup group)
    {
        var p = _studio.Project!;
        void Save(Func<List<HSAssist.Server.TrackGroup>, List<HSAssist.Server.TrackGroup>> change)
        {
            HSAssist.Server.TrackGroups.Save(p, change(HSAssist.Server.TrackGroups.Load(p)));
            _studio.Changed();
            OnEditingChanged();
            Rebuild();
        }
        var fold = new Button { Content = Icons.Get(group.Folded ? "fold-shut" : "fold-open"), Background = Brushes.Transparent, Padding = new Thickness(2, 0) };
        ToolTip.SetTip(fold, group.Folded ? "Unfold" : "Fold");
        fold.Click += (_, _) => Save(gs => gs.Select(g => g.Id == group.Id ? g with { Folded = !g.Folded } : g).ToList());
        int devices = HSAssist.Server.Chains.Load(p).Of(group.Key).Devices.Count;
        var name = HeadName($"{group.Name} ({group.Members.Count}){(devices > 0 ? $" · {devices} fx" : "")}");
        name.DoubleTapped += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not Window owner) return;
            if (await Prompt.Ask(owner, "Name of the group", group.Name) is { Length: > 0 } n) Save(gs => gs.Select(g => g.Id == group.Id ? g with { Name = n } : g).ToList());
        };
        var mute = Chip("G", !Editing.Muted.Contains(group.Key), Look.AccentBrush, "Group on/off (all its tracks)", () => { Editing.Toggle(Editing.Muted, group.Key); Rebuild(); });
        var solo = Chip("S", Editing.Soloed.Contains(group.Key), Look.AccentBrush, "Solo the group", () => { Editing.Toggle(Editing.Soloed, group.Key); Rebuild(); });
        var ungroup = Chip("icon:close", false, Look.AccentBrush, "Ungroup (the tracks stay)", () => Save(gs => gs.Where(g => g.Id != group.Id).ToList()));
        var head = new DockPanel { Background = Editing.SelectedLane == group.Key ? Look.HoverBrush : Look.RaisedBrush };
        // Pressing the head selects the group: its devices show below, and a device added goes to it.
        head.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(head).Properties.IsLeftButtonPressed || Editing.SelectedLane == group.Key) return;
            Editing.SelectedLane = group.Key;
            Rebuild();
        };
        var meter = new MiniMeter { Margin = new Thickness(0, 2, 3, 2) };
        _meters[group.Key] = meter;
        DockPanel.SetDock(meter, Dock.Right);
        head.Children.Add(meter);
        var line = new DockPanel { Margin = new Thickness(4, 2) };
        DockPanel.SetDock(fold, Dock.Left);
        line.Children.Add(fold);
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(Volume(group.Key, 1));
        right.Children.Add(Controls(mute, solo, ungroup));
        DockPanel.SetDock(right, Dock.Right);
        line.Children.Add(right);
        line.Children.Add(name);
        head.Children.Add(line);
        return new Border { Child = head, BorderBrush = Look.LineBrush, BorderThickness = new Thickness(0, 0, 0, 1) };
    }

    /// <summary>The grouping items of a track head's menu: a new group, into an existing one, out of its group.</summary>
    private IEnumerable<MenuItem> GroupItems(string lane)
    {
        var p = _studio.Project!;
        var groups = HSAssist.Server.TrackGroups.Load(p);
        bool midi = Midi.MidiStore.TrackOf(lane) is not null;
        var own = HSAssist.Server.TrackGroups.Of(groups, lane);
        void Into(string? groupId)
        {
            var next = HSAssist.Server.TrackGroups.Add(HSAssist.Server.TrackGroups.Load(p), lane, groupId);
            var group = HSAssist.Server.TrackGroups.Of(next, lane)!;
            HSAssist.Server.TrackGroups.Save(p, next);
            // Its tracks sit together: this one right after the group's last other track.
            var others = group.Members.Where(m => !string.Equals(m, lane, StringComparison.OrdinalIgnoreCase)).ToList();
            if (others.Count > 0)
            {
                var order = midi ? _studio.Midi.Tracks.Select(t => Midi.MidiStore.LaneOf(t.Id)).ToList() : [.. p.Instruments];
                order.RemoveAll(x => string.Equals(x, lane, StringComparison.OrdinalIgnoreCase));
                int at = others.Max(m => order.FindIndex(x => string.Equals(x, m, StringComparison.OrdinalIgnoreCase))) + 1;
                MoveLane(lane, at);
            }
            _studio.Changed();
            OnEditingChanged();
            Rebuild();
        }
        yield return Item("New group with this track", () => Into(null));
        foreach (var g in groups.Where(g => g != own && g.Members.All(m => (Midi.MidiStore.TrackOf(m) is not null) == midi)))
            yield return Item($"Into {g.Name}", () => Into(g.Id));
        if (own is not null)
            yield return Item($"Out of {own.Name}", () =>
            {
                HSAssist.Server.TrackGroups.Save(p, HSAssist.Server.TrackGroups.Remove(HSAssist.Server.TrackGroups.Load(p), lane));
                _studio.Changed();
                OnEditingChanged();
                Rebuild();
            });
    }

    private static DockPanel Line(Control? left, params Control[] right)
    {
        var line = new DockPanel { Height = 17 };
        var boxes = Controls(right);
        DockPanel.SetDock(boxes, Dock.Right);
        line.Children.Add(boxes);
        if (left is not null) line.Children.Add(left);
        return line;
    }

    // ---- Track heads (as in Live: colour, name, numbered activator, solo; meter on the right edge) ----

    private static TextBlock HeadName(string text) => new() { Text = text, FontSize = 12.5, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };

    private static TextBlock Detail(string text) => new() { Text = text, FontSize = 11, Foreground = Look.MutedBrush, TextTrimming = TextTrimming.CharacterEllipsis };

    private static StackPanel Controls(params Control[] chips) { var s = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center }; foreach (var c in chips) s.Children.Add(c); return s; }

    /// <summary>A flat head button (Live's track activator and solo): lit in <paramref name="lit"/> when on.</summary>
    private static Border Chip(string content, bool on, IBrush lit, string tip, Action click)
    {
        // Lit: the text that reads on the fill (dark on light fills); off: muted on the well.
        IBrush ink = !on ? Look.MutedBrush : lit is ISolidColorBrush solid ? Look.Brush(Look.TextOn(solid.Color)) : Look.OnLaneBrush;
        // "icon:name" shows that icon, anything else is a letter or number.
        Control child = content.StartsWith("icon:") ? Icons.Get(content[5..], content == "icon:record" ? 9 : 10, ink)
            : new TextBlock { Text = content, FontSize = 10.5, FontWeight = FontWeight.SemiBold, Foreground = ink };
        child.HorizontalAlignment = HorizontalAlignment.Center;
        child.VerticalAlignment = VerticalAlignment.Center;
        var chip = new Border
        {
            MinWidth = 20, Height = 17, Padding = new Thickness(5, 0), CornerRadius = new CornerRadius(2),
            Background = on ? lit : Look.SunkenBrush, BorderBrush = Look.LineBrush, BorderThickness = new Thickness(1), Cursor = new Cursor(StandardCursorType.Hand),
            Child = child,
        };
        ToolTip.SetTip(chip, tip);
        chip.PointerPressed += (_, e) => { if (e.GetCurrentPoint(chip).Properties.IsLeftButtonPressed) { click(); e.Handled = true; } };
        return chip;
    }

    /// <summary>
    /// A head's frame: colour strip (click: colour), then the top line (name, controls), the lines under
    /// it shown as the height allows, and the meter on the right edge.
    /// </summary>
    private Border HeadFrame(string key, IBrush colour, Action<Control>? pickColour, Control? controls, Control name, Control? second, Control? third, bool selectable = true)
    {
        var strip = new Border { Width = 6, Background = colour };
        if (pickColour is not null)
        {
            strip.Cursor = new Cursor(StandardCursorType.Hand);
            ToolTip.SetTip(strip, "Colour");
            strip.PointerPressed += (_, e) => { pickColour(strip); e.Handled = true; };
        }
        var top = new DockPanel { Height = 18 };
        if (controls is not null) { DockPanel.SetDock(controls, Dock.Right); top.Children.Add(controls); }
        if (selectable && key != MainTrack.Id) { var fold = FoldButton(key); DockPanel.SetDock(fold, Dock.Left); top.Children.Add(fold); }
        top.Children.Add(name);
        var lines = new StackPanel { Margin = new Thickness(8, 4, 6, 4), Spacing = 3, VerticalAlignment = VerticalAlignment.Top, Children = { top } };
        if (second is not null) lines.Children.Add(second);
        if (third is not null) lines.Children.Add(third);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        grid.Children.Add(strip);
        Grid.SetColumn(lines, 1);
        grid.Children.Add(lines);
        // Every head has a meter: lanes and MIDI tracks, groups, the song, the stems, Main (the sum after its devices).
        {
            var meter = new MiniMeter { Margin = new Thickness(0, 4, 3, 4) };
            _meters[key] = meter;
            Grid.SetColumn(meter, 2);
            grid.Children.Add(meter);
        }
        var head = new Border
        {
            Background = selectable && Editing.SelectedLane == key ? Look.HoverBrush : Look.RaisedBrush,
            BorderBrush = Look.LineBrush, BorderThickness = new Thickness(0, 0, 1, 1), Child = grid,
        };
        // Lines that no longer fit are hidden, not squeezed.
        head.SizeChanged += (_, e) =>
        {
            double room = e.NewSize.Height - 8 - 18;
            for (int i = 1; i < lines.Children.Count; i++)
            {
                var line = lines.Children[i];
                double need = 20;
                line.IsVisible = room >= need;
                room -= need;
            }
        };
        return head;
    }

    /// <summary>A track's fold arrow (as Live's): folded, the row is one line high; unfolded, it gets its height back.</summary>
    private Border FoldButton(string key)
    {
        bool folded = Folded(key);
        var button = new Border
        {
            Width = 14, Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand), VerticalAlignment = VerticalAlignment.Center,
            Child = Icons.Get(folded ? "fold-shut" : "fold-open", 10, Look.MutedBrush),
        };
        ToolTip.SetTip(button, folded ? "Unfold" : "Fold");
        button.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(button).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            ToggleFold(key);
        };
        return button;
    }

    private readonly Dictionary<string, double> _unfolded = new(StringComparer.OrdinalIgnoreCase);

    private bool Folded(string key) => _heights.Of(key, LaneHeight) <= RowHeights.Min + 0.5;

    /// <summary>Folds a track to one line, or gives a folded one back the height it had (else the default).</summary>
    public void ToggleFold(string key)
    {
        if (Folded(key)) SetRowHeight(key, _unfolded.Remove(key, out double h) ? h : LaneHeight);
        else
        {
            _unfolded[key] = _heights.Of(key, LaneHeight);
            SetRowHeight(key, RowHeights.Min);
        }
        Rebuild();
    }

    /// <summary>
    /// A lane's head, as in Live: colour strip (click to recolour), name, the lane number as its track
    /// activator (click: mute), S (solo), the sample under it, its volume, and its meter on the right
    /// edge. Right-click for more; drop a sample file on it.
    /// </summary>
    private Control LaneHead(InstrumentEntry lane, int number)
    {
        var p = _studio.Project!;
        var sample = p.LaneSamples(lane.Id).Files.FirstOrDefault();
        var sk = Paints.Of(lane);
        var colour = new SolidColorBrush(Color.FromRgb(sk.Red, sk.Green, sk.Blue));
        bool muted = Editing.Muted.Contains(lane.Id), soloed = Editing.Soloed.Contains(lane.Id);
        Border? activator = null, solo = null;
        activator = Chip(number.ToString(), !muted, colour, "Track on/off", () => { Editing.Toggle(Editing.Muted, lane.Id); Rebuild(); });
        solo = Chip("S", soloed, Look.AccentBrush, "Solo", () => { Editing.Toggle(Editing.Soloed, lane.Id); Rebuild(); });
        var detail = Detail(sample is null ? "no sample" : Path.GetFileNameWithoutExtension(sample));
        ToolTip.SetTip(detail, sample ?? "Drop a .wav here");
        void PickColour(Control at) => Swatches.Picker(hex => Run(p2 => p2.SetLaneColour(lane.Id, hex))).ShowAt(at);
        // As Live's head: number, S and arm on the name's line; volume and pan under them, the sample beside.
        var laneName = HeadName(lane.Name ?? Capital(lane.Id));
        laneName.DoubleTapped += (_, _) => _ = Rename(lane);       // as a MIDI track's name
        var head = HeadFrame(lane.Id, colour, PickColour, Controls(activator, solo, Arm(lane.Id, number)), laneName,
                             Line(detail, Volume(lane.Id, 1), PanBox(lane.Id)), null);
        head.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(head).Properties.IsLeftButtonPressed || Editing.SelectedLane == lane.Id) return;
            Editing.SelectedLane = lane.Id;
            Rebuild();
        };
        head.ContextMenu = new ContextMenu
        {
            ItemsSource = new[]
            {
                Item("Rename…", () => _ = Rename(lane)),
                Item("Sample…", () => _ = PickSample(lane.Id)),
                Item("Duplicate the lane", () => Run(p2 => { string copy = p2.DuplicateInstrument(lane.Id); HSAssist.Server.LaneCopy.Copy(p2, lane.Id, copy); Editing.SelectedLane = copy; })),
                Item("Remove the lane", () => Run(p2 => p2.RemoveInstrument(lane.Id))),
            }.Concat(GroupItems(lane.Id)).ToArray(),
        };
        DragDrop.SetAllowDrop(head, true);
        head.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            var path = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).FirstOrDefault(f => f is not null && f.EndsWith(".wav", StringComparison.OrdinalIgnoreCase));
            if (path is not null) Run(p2 => p2.SetLaneSamples(lane.Id, [path]));
        });
        return head;
    }

    private static MenuItem Item(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    private static ToggleButton Toggle(string label, string tip, bool on, Action toggle)
    {
        var b = new ToggleButton { Content = label, IsChecked = on, Padding = new Thickness(6, 0), FontSize = 11, MinWidth = 22, Height = 20 };
        ToolTip.SetTip(b, tip);
        b.Click += (_, _) => toggle();
        return b;
    }

    /// <summary>A lane edit (one undo step), then the lanes are built again.</summary>
    private void Run(Action<HSAssist.Server.ProjectSession> change)
    {
        if (_studio.Project is not { } p) return;
        try { change(p); _studio.Changed(); Rebuild(); }
        catch (Exception e) when (e is ArgumentException or IOException) { _studio.Say(e.Message); }
    }

    private void Say(string message) { if (message.Length > 0) _studio.Say(message, info: true); }

    private async Task Rename(InstrumentEntry lane)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        string? name = await Prompt.Ask(owner, $"Name for this {lane.Type} lane (empty: the type's name)", lane.Name ?? "");
        if (name is not null) Run(p => p.SetInstrument(lane.Id, string.IsNullOrWhiteSpace(name) ? null : name, lane.Note));
    }

    private async Task PickSample(string lane)
    {
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Sample for {lane}", AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("WAV") { Patterns = ["*.wav"] }],
        });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path) Run(p => p.SetLaneSamples(lane, [path]));
    }

    // ---- View --------------------------------------------------------------------------------

    private void OnViewChanged() => Redraw();

    private void OnEditingChanged()
    {
        if (_studio.Project is not null && _heightsFor is not null) SaveHeightsSoon();
        _studio.Loop = Editing.LoopOn && Editing.Loop is { } l ? [l.Start, l.End] : null;
        var silenced = Editing.Silenced();
        _studio.Silenced = silenced;
        _studio.ApplyMix();
        Redraw();
    }

    public void Redraw()
    {
        _ruler.InvalidateVisual();
        _overview.InvalidateVisual();
        foreach (var child in _tracks.Children.Concat(_pinnedTracks.Children))
            if (child is Border { Child: Panel panel }) foreach (var layer in panel.Children) layer.InvalidateVisual();
            else if (child is Border { Child: Control c }) c.InvalidateVisual();
        _playhead.InvalidateVisual();
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        double x = e.GetPosition(_tracks).X;
        bool overRuler = e.GetPosition(_ruler).Y is >= 0 and < RulerHeight;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            // Alt+wheel: the height of the track under the pointer.
            if (RowAt(e) is { Key: not null } row)
                SetHeight(row, row.Track.Bounds.Height + Math.Sign(e.Delta.Y) * 8);
            e.Handled = true;
        }
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            _view.ZoomBy(Math.Pow(1.0015, e.Delta.Y * 120), x);
            e.Handled = true;
        }
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) || Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y) || overRuler)
        {
            double delta = Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y) ? e.Delta.X : e.Delta.Y;
            _view.ScrollBy(-delta * 60);
            e.Handled = true;
        }
    }

    private double PlayheadX() => Math.Clamp(_view.X(PlayheadTime()), 0, _view.Width);

    private void SeekTo(double t)
    {
        t = Math.Clamp(t, 0, _view.Duration);
        _setCursor(t);
        if (_clock.Playing && _studio.Project is { } p) _studio.Background(() => _studio.Engine.Play(p, t, _studio.Mix()), "Play");
        _playhead.InvalidateVisual();
    }

    // ---- Ruler: seek, select time, sections, loop brace --------------------------------------

    private void OnRulerPressed(object? sender, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(_ruler);
        double x = point.Position.X, y = point.Position.Y, t = _view.Time(x);
        bool inBrace = y >= Ruler.BraceTop && y < Ruler.BraceTop + Ruler.BraceHeight;
        if (point.Properties.IsRightButtonPressed && inBrace)
        {
            Editing.SetLoop(null);
            e.Handled = true;
            return;
        }
        if (point.Properties.IsRightButtonPressed && y < Ruler.SectionsHeight)
        {
            SectionMenu(t);
            e.Handled = true;
            return;
        }
        if (!point.Properties.IsLeftButtonPressed) return;
        e.Pointer.Capture(_ruler);
        e.Handled = true;
        if (y < Ruler.SectionsHeight)
        {
            // A section's strip selects the section on every lane.
            if (_studio.Project?.BarPlan().FirstOrDefault(s => t >= s.Start && t < s.End) is { } section)
                Editing.Select(new Span(Math.Max(0, section.Start), Math.Min(_view.Duration, section.End)), null);
            return;
        }
        if (inBrace)
        {
            _braceFocus = true;
            var loop = Editing.Loop;
            string kind = loop is { } l && Math.Abs(_view.X(l.Start) - x) < 6 ? "start"
                : loop is { } l2 && Math.Abs(_view.X(l2.End) - x) < 6 ? "end"
                : loop is { } l3 && l3.Contains(t) ? "move" : "draw";
            _rulerGesture = new RulerGesture { Kind = kind, DownX = x, DownTime = t, Original = loop };
            return;
        }
        _rulerGesture = new RulerGesture { Kind = "seek", DownX = x, DownTime = t };
    }

    /// <summary>
    /// A section's menu (right-click its strip): rename it, split it at the start point, merge it with
    /// the next, or start it at the start point (moving the cut before it). Every lane's hits stay.
    /// </summary>
    private void SectionMenu(double t)
    {
        if (_studio.Project is not { } p || p.Refine.Sections is not { Count: > 0 } sections) return;
        var plan = p.BarPlan();
        int index = plan.FindIndex(s => t >= s.Start && t < s.End);
        if (index < 0) return;
        var entries = sections.Select(s => new SectionEntry { Name = s.Name, FirstBar = s.FirstBar, LastBar = s.LastBar }).ToList();
        var section = entries[index];
        int bar = BarAt(p, StartPoint());
        void Save(List<SectionEntry> next, string what)
        {
            try { p.SetSections(next); _studio.Changed(); Rebuild(); Say(what); }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { _studio.Say(e.Message); }
        }
        MenuItem Item(string header, bool enabled, Action action) { var m = new MenuItem { Header = header, IsEnabled = enabled }; m.Click += (_, _) => action(); return m; }
        var menu = new ContextMenu
        {
            ItemsSource = new[]
            {
                Item($"Rename \"{section.Name}\"…", true, async () =>
                {
                    if (TopLevel.GetTopLevel(this) is not Window owner) return;
                    if (await Prompt.Ask(owner, "Section name", section.Name) is { Length: > 0 } name) { section.Name = name; Save(entries, $"Section renamed {name}."); }
                }),
                Item($"Split at bar {bar} (the start point)", bar > section.FirstBar && bar <= section.LastBar, () =>
                {
                    entries.Insert(index + 1, new SectionEntry { Name = $"{section.Name} b", FirstBar = bar, LastBar = section.LastBar });
                    section.LastBar = bar - 1;
                    Save(entries, $"{section.Name} split at bar {bar}.");
                }),
                Item("Merge with the next section", index + 1 < entries.Count, () =>
                {
                    section.LastBar = entries[index + 1].LastBar;
                    entries.RemoveAt(index + 1);
                    Save(entries, $"Merged into {section.Name}.");
                }),
                Item($"Start this section at bar {bar} (the start point)", index > 0 && bar > entries[index - 1].FirstBar && bar <= section.LastBar && bar != section.FirstBar, () =>
                {
                    entries[index - 1].LastBar = bar - 1;
                    section.FirstBar = bar;
                    Save(entries, $"{section.Name} starts at bar {bar}.");
                }),
            },
        };
        menu.Open(_ruler);
    }

    private (double Start, double PxPerSec)? _zoomBefore;

    /// <summary>Z: the view onto the time selection, else the loop brace, else the section at the start point (X goes back).</summary>
    private void ZoomToSelection()
    {
        Span? span = Editing.Selection ?? Editing.Loop;
        if (span is null && _studio.Project?.BarPlan().FirstOrDefault(s => _cursor() >= s.Start && _cursor() < s.End) is { } section)
            span = new Span(Math.Max(0, section.Start), Math.Min(_view.Duration, section.End));
        if (span is not { } z || z.Length <= 0) return;
        _zoomBefore ??= (_view.Start, _view.PxPerSec);
        double pad = z.Length * 0.03;
        _view.Set(z.Start - pad, _view.Width / (z.Length + 2 * pad));
    }

    /// <summary>
    /// Ctrl+U (Live's Quantize): the hits in the time selection onto the grid, on the selection's lanes;
    /// with no selection, the selected lane's hits in the whole song. One undo step.
    /// </summary>
    private void Quantise()
    {
        if (_studio.Project is not { } p) return;
        // A MIDI track: its open clip's notes onto the grid.
        if (Midi.MidiStore.TrackOf(Editing.SelectedLane) is { } trackId && _studio.Midi.SelectedClip is { } clip && _studio.Midi.Selected?.Track == trackId)
        {
            int d = Editing.Division(p.Grid);
            double SnapNote(double t) => p.Grid.TimeAt(Math.Round(p.Grid.BeatPosition(t) * d) / d);
            int moved = clip.Notes.Count(n => Math.Abs(SnapNote(clip.Start + n.Time) - clip.Start - n.Time) > 0.0005);
            _studio.Midi.Checkpoint();
            _studio.Midi.SetClip(trackId, clip with { Notes = [.. clip.Notes.Select(n => n with { Time = Math.Max(0, SnapNote(clip.Start + n.Time) - clip.Start) })] });
            Say($"Quantised {clip.Name ?? "the clip"}: {moved} note{(moved == 1 ? "" : "s")} moved onto the grid.");
            return;
        }
        var lanes = Editing.Selection is null
            ? (Editing.SelectedLane is { } one && p.Instruments.Contains(one, StringComparer.OrdinalIgnoreCase) ? [one] : [])
            : (Editing.SelectionLanes ?? p.Instruments).ToList();
        if (lanes.Count == 0) { Say("Select time (or click a lane) to quantise."); return; }
        var span = Editing.Selection ?? new Span(0, _view.Duration + 1);
        int division = Editing.Division(p.Grid);
        if (division < 1) { Say("Snap is off (Ctrl+4)."); return; }
        try
        {
            int moved = p.QuantiseHits(lanes, span.Start, span.End, division);
            _studio.Changed();
            Say($"Quantised {moved} hits.");
        }
        catch (ArgumentException e) { _studio.Say(e.Message); }
    }

    /// <summary>
    /// Recording (a draft): while playing, lane n's number key, when that lane is armed, places a hit
    /// where it is heard now, as tapped (not snapped: Ctrl+U quantises the take afterwards).
    /// </summary>
    private void RecordLane(string lane)
    {
        if (_studio.Project is not { } p) return;
        // Where it is heard now, less the tap offset in Settings (the key's and your own delay).
        double t = Math.Max(0, PlayheadTime() - _studio.RecordOffsetMs / 1000);
        if (!Editing.Take.TryGetValue(lane, out var taps)) Editing.Take[lane] = taps = [];
        taps.Add(t);
        // The lane's sound, at once, so the tap is heard (as Live plays an armed track's input).
        if (p.LaneSamples(lane).Files.FirstOrDefault() is { } sample)
        {
            var trim = ClipEndpoints.Load(p).GetValueOrDefault(lane);
            _studio.PreviewOver(sample, trim?.StartMs ?? 0, trim?.EndMs ?? 0, trim?.GainDb ?? 0);
        }
        Redraw();
    }

    private double _lastHeard;

    /// <summary>A pass ended (stopped, or the loop jumped back): its taps become hits, one undo step.</summary>
    private void CommitTake()
    {
        if (Editing.Take.Count == 0 || _studio.Project is not { } p) return;
        var take = Editing.Take.ToDictionary(kv => kv.Key, kv => kv.Value.ToList(), StringComparer.OrdinalIgnoreCase);
        if (_studio.QuantiseRecording)
        {
            // Record quantisation (Live's): each tap onto the grid bar's grid.
            int d = Editing.Division(p.Grid);
            foreach (var taps in take.Values)
                for (int i = 0; i < taps.Count; i++) taps[i] = p.Grid.TimeAt(Math.Round(p.Grid.BeatPosition(taps[i]) * d) / d);
        }
        Editing.Take.Clear();
        try
        {
            int added = p.AddTake(take);
            _studio.Changed();
            Say($"Recorded {added} hit{(added == 1 ? "" : "s")} on {string.Join(", ", take.Keys)} (one undo step; Ctrl+U quantises).");
        }
        catch (ArgumentException e) { _studio.Say(e.Message); }
        Redraw();
    }

    // ---- Pattern ghost hits ------------------------------------------------------------------

    private DispatcherTimer? _ghostTimer;
    private int _ghostRun;

    private void FindGhostsSoon()
    {
        _ghostTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => { _ghostTimer!.Stop(); FindGhosts(); });
        _ghostTimer.Stop();
        _ghostTimer.Start();
    }

    private void FindGhosts()
    {
        if (_studio.Project is not { } p || VisualRoot is null) return;      // a closed project's arrangement does nothing
        int run = ++_ghostRun;
        _ = Task.Run(() =>
        {
            try
            {
                var clock = Stopwatch.StartNew();
                var found = Ghosts.Find(p);
                App.Trace($"ghosts: {found.Ghosts.Count} in {found.Runs.Count} runs, {clock.ElapsedMilliseconds} ms");
                Dispatcher.UIThread.Post(() => { if (run == _ghostRun && _studio.Project == p) { Editing.Ghosts = found; GhostsFound?.Invoke(found); Redraw(); } });
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException or KeyNotFoundException) { App.Trace($"ghosts: {e.Message}"); }
        });
    }

    /// <summary>Predictions (ghost hits) on or off: G, or the transport's Ghosts switch; kept with the project.</summary>
    public void SetGhostsShown(bool shown)
    {
        Editing.ShowGhosts = shown;
        Say(shown ? $"Ghost hits on ({Editing.Ghosts?.Ghosts.Count ?? 0})." : "Ghost hits off.");
        GhostsToggled?.Invoke(shown);
        SaveHeightsSoon();
        Redraw();
    }

    public event Action<bool>? GhostsToggled;

    /// <summary>Recording started or stopped (the transport's Rec lights up).</summary>
    public event Action<bool>? RecordingChanged;

    /// <summary>After ghosts are found (the unattended check).</summary>
    public event Action<HSAssist.Core.Drums.GhostResult>? GhostsFound;

    private IEnumerable<HSAssist.Core.Drums.GhostHit> GhostsIn(Span s) =>
        (Editing.SelectionLanes ?? _studio.Project?.Instruments ?? []).SelectMany(Editing.GhostsOf).Where(g => s.Contains(g.Time));

    /// <summary>Ghosts become hits (one undo step).</summary>
    public void AcceptGhosts(IReadOnlyList<HSAssist.Core.Drums.GhostHit> ghosts)
    {
        if (_studio.Project is not { } p || ghosts.Count == 0) { if (ghosts.Count == 0) Say("No ghost hits there."); return; }
        try
        {
            int n = Ghosts.Accept(p, ghosts);
            _studio.Changed();
            Say($"{n} ghost hit{(n == 1 ? "" : "s")} accepted (one undo step).");
        }
        catch (ArgumentException e) { _studio.Say(e.Message); }
    }

    private void DismissGhost(string lane, HSAssist.Core.Drums.GhostRun? run, HSAssist.Core.Drums.GhostHit? ghost)
    {
        if (_studio.Project is not { } p) return;
        if (run is not null)
        {
            Ghosts.Dismiss(p, Enumerable.Range(run.FirstBar, run.LastBar - run.FirstBar + 1).Select(b => (lane, b)), []);
            Say($"Ghosts dismissed on {lane}, bars {run.FirstBar + 1}–{run.LastBar + 1}.");
        }
        else if (ghost is not null) Ghosts.Dismiss(p, [], [(lane, ghost.Time)]);
        FindGhostsSoon();
    }

    /// <summary>Ctrl+E: the section at the start point split there (on a bar line).</summary>
    private void SplitSection()
    {
        if (_studio.Project is not { } p || p.Refine.Sections is not { Count: > 0 } sections) return;
        int bar = BarAt(p, StartPoint());
        int index = sections.FindIndex(s => bar > s.FirstBar && bar <= s.LastBar);
        if (index < 0) { Say("Nothing to split here."); return; }
        var entries = sections.Select(s => new SectionEntry { Name = s.Name, FirstBar = s.FirstBar, LastBar = s.LastBar }).ToList();
        var section = entries[index];
        entries.Insert(index + 1, new SectionEntry { Name = $"{section.Name} b", FirstBar = bar, LastBar = section.LastBar });
        section.LastBar = bar - 1;
        try { p.SetSections(entries); _studio.Changed(); Rebuild(); Say($"{section.Name} split at bar {bar}."); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { _studio.Say(e.Message); }
    }

    /// <summary>The bar (from 1) a time falls in.</summary>
    private static int BarAt(HSAssist.Server.ProjectSession p, double time)
    {
        var beats = p.Grid.BeatTimes;
        int perBar = Math.Max(1, p.Grid.BeatsPerBar), bar = 1;
        for (int b = 2; ; b++)
        {
            if ((b - 1) * perBar >= beats.Count) return bar;
            var (start, _) = new Section(b, b, "").Span(p.Grid);
            if (start > time + 1e-6) return bar;
            bar = b;
        }
    }

    private void OnRulerMoved(object? sender, PointerEventArgs e)
    {
        if (_rulerGesture is not { } g) return;
        double x = e.GetPosition(_ruler).X, t = Math.Clamp(_view.Time(x), 0, _view.Duration);
        if (!g.Moved && Math.Abs(x - g.DownX) < 4) return;
        g.Moved = true;
        double snapped = Editing.SnapTime(t);
        switch (g.Kind)
        {
            case "move" when g.Original is { } o:
                double d = Editing.SnapTime(o.Start + t - g.DownTime) - o.Start;
                Editing.SetLoop(new Span(Math.Max(0, o.Start + d), o.End + d));
                break;
            case "start" when g.Original is { } o: Editing.SetLoop(new Span(Math.Min(snapped, o.End - 0.05), o.End)); break;
            case "end" when g.Original is { } o: Editing.SetLoop(new Span(o.Start, Math.Max(snapped, o.Start + 0.05))); break;
            case "draw":
                double a = Editing.SnapTime(g.DownTime);
                Editing.SetLoop(new Span(Math.Min(a, snapped), Math.Max(a, snapped)), on: true);
                break;
            case "seek" or "select":
                g.Kind = "select";
                double a2 = Editing.SnapTime(g.DownTime);
                Editing.Select(new Span(Math.Min(a2, snapped), Math.Max(a2, snapped)), null);
                break;
        }
    }

    private void OnRulerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_rulerGesture is not { } g) return;
        _rulerGesture = null;
        e.Pointer.Capture(null);
        if (g.Moved) return;
        if (g.Kind is "move" or "start" or "end") Editing.SelectLoop();      // a click on the brace selects what it holds
        else if (g.Kind == "seek") SeekTo(g.DownTime);
    }

    // ---- Keys ----------------------------------------------------------------------------------

    /// <summary>The arrangement's keys (Live's where it has them). Returns false for a key it does not use.</summary>
    public bool Key(KeyEventArgs e)
    {
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control), shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        // A MIDI track selected: its selected clip takes the editing keys.
        if (Editing.Selection is null && Midi.MidiLane.Key(_studio.Midi, Editing, e, _cursor()) is { } said) { Say(said); return true; }
        if (_braceFocus && e.Key is Avalonia.Input.Key.Left or Avalonia.Input.Key.Right or Avalonia.Input.Key.Up or Avalonia.Input.Key.Down)
        {
            int dir = e.Key is Avalonia.Input.Key.Right or Avalonia.Input.Key.Up ? 1 : -1;
            if (e.Key is Avalonia.Input.Key.Left or Avalonia.Input.Key.Right) Editing.NudgeLoop(dir, 0, 0);
            else if (ctrl) Editing.NudgeLoop(0, 0, dir);
            else Editing.NudgeLoop(0, dir, 0);
            return true;
        }
        switch (e.Key)
        {
            case Avalonia.Input.Key.OemPlus or Avalonia.Input.Key.Add when !ctrl: _view.ZoomBy(1.5, PlayheadX()); return true;
            case Avalonia.Input.Key.OemMinus or Avalonia.Input.Key.Subtract when !ctrl: _view.ZoomBy(1 / 1.5, PlayheadX()); return true;
            case Avalonia.Input.Key.D0 or Avalonia.Input.Key.NumPad0 when !ctrl: _view.Fit(); return true;
            case Avalonia.Input.Key.F when !ctrl: _view.Follow = !_view.Follow; Say($"Follow {(_view.Follow ? "on" : "off")}"); return true;
            case Avalonia.Input.Key.C when ctrl: Say(Editing.Copy()); return true;
            case Avalonia.Input.Key.X when ctrl: Say(Editing.Cut()); return true;
            case Avalonia.Input.Key.V when ctrl: Say(Editing.Paste(_cursor())); return true;
            case Avalonia.Input.Key.D when ctrl:
                Say(Editing.Duplicate());
                if (Editing.Selection is null) Rebuild();
                return true;
            case Avalonia.Input.Key.A when ctrl: Editing.SelectAll(); return true;
            case Avalonia.Input.Key.Delete or Avalonia.Input.Key.Back:
                if (Editing.Selection is { } del && _studio.Project is { } dp)
                {
                    // Ghosts in the selection are dismissed with the hits deleted there.
                    var gone = GhostsIn(del).ToList();
                    if (gone.Count > 0) { Ghosts.Dismiss(dp, [], gone.Select(g => (g.Lane, g.Time))); FindGhostsSoon(); }
                }
                Say(Editing.Delete());
                return true;
            case Avalonia.Input.Key.G when !ctrl:
                SetGhostsShown(!Editing.ShowGhosts);
                return true;
            case Avalonia.Input.Key.Enter when ctrl:
                // Every ghost on the focused lane.
                if (Editing.SelectedLane is { } gl) AcceptGhosts([.. Editing.GhostsOf(gl)]);
                return true;
            case Avalonia.Input.Key.Enter when Editing.Selection is { } acc:
                AcceptGhosts([.. GhostsIn(acc)]);
                return true;
            case Avalonia.Input.Key.Escape: Editing.Select(null, null); return true;
            case Avalonia.Input.Key.L when ctrl && shift: Editing.SelectLoop(); return true;
            case Avalonia.Input.Key.L when ctrl: Editing.LoopSelection(_cursor()); return true;
            case Avalonia.Input.Key.D1 or Avalonia.Input.Key.D2 or Avalonia.Input.Key.D3 or Avalonia.Input.Key.D4 or Avalonia.Input.Key.D5 when ctrl:
                Say(Editing.GridKey(e.Key - Avalonia.Input.Key.D0));
                return true;
            case Avalonia.Input.Key.A when !ctrl:
            {
                // The focused lane's automation row (as Live's A shows the selected track's).
                string? focused = Editing.SelectedLane;
                if (focused is null || (focused != MainTrack.Id && Midi.MidiStore.TrackOf(focused) is null && _studio.Project?.Instruments.Contains(focused, StringComparer.OrdinalIgnoreCase) != true))
                {
                    Say("Select a track first.");
                    return true;
                }
                if (!Editing.AutomationShown.Remove(focused)) Editing.AutomationShown.Add(focused);
                Rebuild();
                return true;
            }
            case Avalonia.Input.Key.B when !ctrl:
                Editing.DrawMode = !Editing.DrawMode;
                Say($"Draw mode {(Editing.DrawMode ? "on: drag on a lane to place a hit on every grid cell" : "off")}");
                return true;
            case Avalonia.Input.Key.T when ctrl && shift:
            {
                var added = _studio.Midi.Add();
                Editing.SelectedLane = Midi.MidiStore.LaneOf(added.Id);
                Rebuild();
                return true;
            }
            case Avalonia.Input.Key.T when ctrl: _ = NewLane(); return true;
            case Avalonia.Input.Key.E when ctrl: SplitSection(); return true;
            case Avalonia.Input.Key.U when ctrl: Quantise(); return true;
            case Avalonia.Input.Key.R when ctrl && !shift:
                if (_studio.Project?.Lanes.FirstOrDefault(i => string.Equals(i.Id, Editing.SelectedLane, StringComparison.OrdinalIgnoreCase)) is { } lane) _ = Rename(lane);
                return true;
            case Avalonia.Input.Key.Z when !ctrl: ZoomToSelection(); return true;
            case Avalonia.Input.Key.X when !ctrl:
                if (_zoomBefore is { } before) { _view.Set(before.Start, before.PxPerSec); _zoomBefore = null; }
                return true;
        }
        return false;
    }

    /// <summary>Ctrl+T: pick the new lane's sound type (or another sound, by name).</summary>
    private async Task NewLane()
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || _studio.Project is null) return;
        var choice = await NewLaneDialog.Ask(owner, _studio.Project);
        if (choice is not { } c) return;
        Run(p => Editing.SelectedLane = c.Type == "perc" ? p.AddInstrument("perc", c.Name) : p.AddInstrument(c.Type));
    }

    // ---- Playhead ----------------------------------------------------------------------------

    private double PlayheadTime()
    {
        if (!_clock.Playing) return _cursor();
        double t = _clock.Position + Stopwatch.GetElapsedTime(_clock.At).TotalSeconds;
        // While looping the engine jumps back at the loop's end: between its reports the playhead does too.
        if (Editing.LoopOn && Editing.Loop is { } l && t >= l.End) t = l.Start + (t - l.Start) % Math.Max(0.05, l.Length);
        return t;
    }

    private void OnStatus(EngineStatus s)
    {
        bool recording = _studio.IsRecording;
        if (recording != Editing.Recording) { Editing.Recording = recording; Redraw(); RecordingChanged?.Invoke(recording); }
        if (s.Playing)
        {
            foreach (var (key, meter) in _meters)
                meter.Push(s.Meters.GetValueOrDefault(key));      // Main's is its own: the sum after its devices
        }
        if (!_animating && _meters.Values.Any(m => !m.Quiet)) Animate();
        if (_simulated) return;
        bool was = _clock.Playing;
        _clock = (s.Position, Stopwatch.GetTimestamp(), s.Playing);
        if (s.Playing && !_animating) Animate();
        if (was && !s.Playing) { _playhead.InvalidateVisual(); CommitTake(); }
    }

    /// <summary>While playing: every display frame moves the playhead (and turns the page with Follow on).</summary>
    private long _lastFrame;

    /// <summary>Every display frame while playing (or while a meter still falls): the playhead, the page, the meters.</summary>
    private void Animate()
    {
        _animating = true;
        TopLevel.GetTopLevel(this)?.RequestAnimationFrame(_ =>
        {
            _animating = false;
            if (TopLevel.GetTopLevel(this) is null) return;
            long now = Stopwatch.GetTimestamp();
            double dt = _lastFrame == 0 ? 0.016 : Math.Min(0.1, Stopwatch.GetElapsedTime(_lastFrame, now).TotalSeconds);
            _lastFrame = now;
            bool falling = false;
            foreach (var meter in _meters.Values) { meter.Tick(dt); falling |= !meter.Quiet; }
            if (_clock.Playing)
            {
                double heard = PlayheadTime();
                if (heard < _lastHeard - 0.25) CommitTake();      // the loop jumped back: the pass is over
                _lastHeard = heard;
                Links.Follow(PlayheadTime());
                PlayFrame?.Invoke(PlayheadTime());
                _view.Keep(PlayheadTime());
                _playhead.InvalidateVisual();
            }
            if (_clock.Playing || falling) Animate();
            else _lastFrame = 0;
        });
    }

    /// <summary>For the bench: animate as if playing from <paramref name="from"/> (no sound), for scroll and zoom numbers.</summary>
    public void SimulatePlay(double from, bool on)
    {
        _simulated = on;
        _clock = (from, Stopwatch.GetTimestamp(), on);
        if (on && !_animating) Animate();
    }
}
