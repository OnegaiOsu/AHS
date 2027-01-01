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
using AHS.Core.Automation;
using AHS.Core.Refinement;
using AHS.Server;
using AHS.Server.Playback;

namespace AHS.Desktop.Timeline;

/// <summary>
/// The arrangement: the ruler, the song's waveform, one track per lane (heads on the left), the
/// playhead over them and Live's overview strip above the ruler. Ctrl+wheel zooms around the pointer, Shift+wheel
/// (or a sideways swipe, or a plain wheel over the ruler) scrolls the song, a plain wheel scrolls
/// the lanes; + and - zoom, 0 fits the song, F follows the playhead. In the ruler: click to set
/// where Play starts, drag to select time on every lane, click a section to select it; the loop
/// brace as in Live (drag its middle or ends, drag the empty strip for a new one, click to select it).
/// </summary>
public sealed class TimelinePanel : Grid, IDisposable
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
                     ("minus", "Zoom out (-)", () => _view.ZoomBy(1 / 1.5, PlayheadX())), ("fit", "Song into the width (W)", _view.Fit), ("plus", "Zoom in (+)", () => _view.ZoomBy(1.5, PlayheadX())),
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
        _ruler = new Ruler(studio, _view, Editing, () => Editing.Loop is { } l ? (l.Start, l.End, Editing.LoopOn) : null);
        SetColumn(_ruler, 1);
        SetRow(_ruler, 1);
        Children.Add(_ruler);

        var rows = new Grid { ColumnDefinitions = new ColumnDefinitions($"{HeadWidth},*"), RowDefinitions = new RowDefinitions("Auto,*") };
        rows.Children.Add(_heads);
        // An empty project says how to start, in the middle of the room its tracks will have.
        SetRow(_start, 1);
        SetColumnSpan(_start, 2);
        rows.Children.Add(_start);
        SetColumn(_tracks, 1);
        rows.Children.Add(_tracks);
        SetColumnSpan(_dropLine, 2);
        rows.Children.Add(_dropLine);
        // Lanes reorder by dragging a head up or down (as in Live): a line shows where it goes.
        _heads.AddHandler(PointerPressedEvent, OnHeadsPressed, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _heads.AddHandler(PointerMovedEvent, OnHeadsMoved, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        _heads.AddHandler(PointerReleasedEvent, OnHeadsReleased, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        _heads.PointerCaptureLost += (_, _) => EndLaneDrag();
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
        studio.TrialChanged += ShowTrial;
        // The stems' waveforms behind the lanes (G): their peaks load on a worker thread and redraw the lanes when they arrive.
        Editing.Overlay = new StemOverlay(_studio, Redraw);
        Editing.Changed += OnEditingChanged;
        Editing.Dragged += Redraw;
        Editing.LaneSelected += Highlight;
        Editing.PointsPicked += () => { if (Editing.PickedPoints is not null) Focus(); foreach (var curve in _curves.Values) curve.InvalidateVisual(); };
        studio.Midi.Changed += Redraw;
        studio.Midi.PicksChanged += Redraw;
        // Another track selected: the keys are no longer for several clips.
        Editing.LaneSelected += () => { if (_studio.Midi.Selected?.Track != Midi.MidiStore.TrackOf(Editing.SelectedLane)) _studio.Midi.PickOne(); };
        AddHandler(PointerWheelChangedEvent, OnWheel, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Focusable = true;
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!e.IsIn(this)) return;
            _braceFocus = false;
            _headPressed = false;
            // A click here ends typing elsewhere: the next key is a shortcut, not a letter in the browser's search.
            if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox) Focus();
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _ruler.PointerPressed += OnRulerPressed;
        _ruler.PointerMoved += OnRulerMoved;
        _ruler.PointerReleased += OnRulerReleased;
        _ruler.PointerCaptureLost += (_, _) => _rulerGesture = null;      // a loop being dragged stays where it is
        Knobs = new KnobMoves(studio, this);
        Midi.MidiDrop.Accept(this, studio, WhereDropped, () => this);
        Rebuild();
    }

    /// <summary>What is dropped here is for the MIDI track under the pointer (null: a new one), at the time there; over the heads, at the start point.</summary>
    private (string? Track, double At) WhereDropped(DragEventArgs e)
    {
        // Over the ruler, a track scrolled up behind it is not meant.
        bool onRows = e.GetPosition(_vertical).Y >= 0;
        double x = e.GetPosition(_tracks).X;
        return (onRows ? Midi.MidiStore.TrackOf(RowAt(e.GetPosition)?.Key) : null, x < 0 ? StartPoint() : Math.Clamp(_view.Time(x), 0, _view.Duration));
    }

    private readonly TextBlock _start = new()
    {
        Text = "Press Ctrl+T to add your first Sample lane", FontSize = TextSize.Body, Foreground = Look.MutedBrush, TextWrapping = TextWrapping.Wrap, IsVisible = false,
        Margin = new Thickness(16, 24), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };

    /// <summary>What the knobs of the open plug-in windows do.</summary>
    public KnobMoves Knobs { get; }

    /// <summary>The project's view closed: the studio outlives it, so nothing of the studio may keep it (and its song) in memory.</summary>
    public void Dispose()
    {
        _closed = true;
        if (_saveHeights is { IsEnabled: true }) { _saveHeights.Stop(); _heights.Save(); }
        _studio.StatusChanged -= OnStatus;
        _studio.TrialChanged -= ShowTrial;
        _studio.Midi.Changed -= Redraw;
        _studio.Midi.PicksChanged -= Redraw;
        _view.Changed -= OnViewChanged;
        Editing.Changed -= OnEditingChanged;
        Knobs.Dispose();
        Editing.Overlay!.Reset(null);
    }

    /// <summary>What was begun in this view (a freeze) may end after it: by then the studio's loop, stems and mutes are another project's.</summary>
    private bool _closed;

    public TimelineView View => _view;
    public Editing Editing { get; }
    /// <summary>Where Play starts (the start point).</summary>
    public double StartPoint() => _cursor();
    private readonly Dictionary<string, AutomationTarget> _automation = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The curves drawn now, by lane.</summary>
    private readonly Dictionary<string, AutomationTrack> _curves = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The choosers under the heads now, by lane.</summary>
    private readonly Dictionary<string, AutomationHead> _automationHeads = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>A lane's choosers, while its automation shows (the checks).</summary>
    internal AutomationHead? AutomationHeadOf(string lane) => _automationHeads.GetValueOrDefault(lane);
    internal AutomationTrack? CurveOf(string lane) => _curves.GetValueOrDefault(lane);

    /// <summary>After opening a project, or an edit that adds or removes lanes.</summary>
    public void Rebuild()
    {
        if (_closed) return;
        _silent = null;
        _heads.Children.Clear();
        _tracks.Children.Clear();
        _pinnedHeads.Children.Clear();
        _pinnedTracks.Children.Clear();
        _rows.Clear();
        _meters.Clear();
        _highlights.Clear();
        _sampleNames.Clear();
        _curves.Clear();
        _automationHeads.Clear();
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
            _studio.SongMuted = _heights.SongMuted;
            Editing.Overlay!.Shown = _heights.ShowWaveforms;
            Editing.Armed.Clear(); Editing.Armed.UnionWith(_heights.Armed);
            Editing.Key = _heights.Key;
            Editing.RecordKeys.Clear();
            foreach (var (lane, name) in _heights.RecordKeys) if (Enum.TryParse<Avalonia.Input.Key>(name, out var k)) Editing.RecordKeys[lane] = k;
            if (_studio.Stems.Count > 0) _stemsOpen = true;
            _present = null;
            Dispatcher.UIThread.Post(OnEditingChanged);
        }
        int number = 0;
        _view.Duration = p.Mix.DurationSeconds;
        Editing.Overlay!.Reset(p);
        AddRow("song", SongHead(), new WaveTrack(_studio, _view, Editing, () => (_studio.SongWithoutDrums ? Editing.Overlay.Row("nodrums") : null) ?? Editing.Overlay.Row(StemMap.Song), _studio.SongSilenced || _studio.SongMuted ? Look.LineStrong : Look.Original), SongHeight);
        AddStems(p);
        var groups = AHS.Server.TrackGroups.Load(p);
        // Only shown so: a track leaves its group where it is deleted (DeleteTracks), and drawing changes nothing in the project.
        var known = new HashSet<string>(p.Instruments.Concat(_studio.Midi.Tracks.Select(t => Midi.MidiStore.LaneOf(t.Id))), StringComparer.OrdinalIgnoreCase);
        if (groups.Any(g => g.Members.Any(m => !known.Contains(m)))) groups = AHS.Server.TrackGroups.Without(groups, known);
        // A deleted track's mute, solo and arm count no more (a solo left behind would silence every other track).
        var present = new HashSet<string>(known.Concat(groups.Select(g => g.Key)), StringComparer.OrdinalIgnoreCase);
        bool tracksChanged = _present?.SetEquals(present) != true;
        if (tracksChanged)
        {
            bool undone = _studio.History.Steps != _stepsSeen;
            Editing.ForgetSwitches(_present, present, undone);
            // A new group that got a deleted one's key: what that one's automation stood on is not its.
            if (_present is not null) foreach (string key in present) if (IsGroup(key) && AHS.Server.TrackSwitches.Forget(key, _present, present, undone)) _automation.Remove(key);
            _studio.Recording = Editing.AnyArmed;
        }
        _present = present;
        _stepsSeen = _studio.History.Steps;
        var shown = new HashSet<string>();
        // A group's head comes before its first track; a folded group hides its tracks.
        bool Grouped(string lane)
        {
            if (AHS.Server.TrackGroups.Of(groups, lane) is not { } g) return false;
            if (shown.Add(g.Id))
            {
                var (head, body) = WithAutomation(g.Key, () => GroupHead(g), g.Folded ? new GroupTrack(_studio, _view, Editing, g.Members, Silent) : new Border { Background = Look.SurfaceBrush });
                AddRow(g.Key, head, body, 30);
            }
            return g.Folded;
        }
        // Lanes and MIDI tracks as they were put, numbered from the top.
        foreach (string id in _studio.TrackOrder())
        {
            number++;
            if (Grouped(id)) continue;
            Control head, body;
            if (Midi.MidiStore.TrackOf(id) is { } trackId)
            {
                // A MIDI track's automation: volume (after its instrument), pan, pitch (semitones), and its plug-ins' parameters.
                if (_studio.Midi.Track(trackId) is not { } track) continue;
                (head, body) = WithAutomation(id, () => MidiHead(track, number), new Midi.MidiLane(_studio, _view, Editing, _studio.Midi, trackId));
            }
            else
            {
                if (p.Lanes.FirstOrDefault(l => l.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) is not { } lane) continue;
                (head, body) = WithAutomation(id, () => LaneHead(lane, number), new LaneTrack(_studio, _view, Editing, lane, e => RowAt(e)?.Key, SeekTo, Silent));
            }
            AddRow(id, head, body, LaneHeight);
        }
        // Main (as in Live): pinned under the tracks, always in view; its fader, devices and automation ride on every lane.
        var (mainHead, mainTrack) = WithAutomation(MainTrack.Id, MainHead, new Border { Background = Look.SurfaceBrush });
        AddRow(MainTrack.Id, mainHead, mainTrack, 52, pinned: true);
        _start.IsVisible = p.Lanes.Count == 0 && _studio.Midi.Tracks.Count == 0;
        ShowTrial();
        if (tracksChanged) OnEditingChanged();      // what is silent now, to the engine and the export
    }

    /// <summary>The tracks and groups of the last rebuild (null: a project just opened), and the undo steps made by then.</summary>
    private HashSet<string>? _present;
    private int _stepsSeen;

    /// <summary>Where each lane's head says what it plays: that text and the lane's name.</summary>
    private readonly Dictionary<string, (TextBlock Sample, string Plays, TextBlock Name, string Called)> _sampleNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A sample being tried stands on its lane's head until it is kept or dropped (beside the lane's name while automation has the place).</summary>
    private void ShowTrial()
    {
        var trial = _studio.Trial;
        foreach (var (lane, (sample, plays, name, called)) in _sampleNames)
        {
            string? tried = trial is not null && lane.Equals(trial.Lane, StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(trial.Path) : null;
            sample.Text = tried is null ? plays : $"Trying {tried}";
            sample.Foreground = tried is null ? Look.MutedBrush : Look.AccentBrush;
            name.Text = tried is null || sample.Parent is not null ? called : $"{called}: trying {tried}";
        }
    }

    private static string Capital(string id) => id.Length == 0 ? id : char.ToUpperInvariant(id[0]) + id[1..];

    private sealed record Row(string? Key, Control Head, Border Track, bool Pinned, double Natural);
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
    /// mode: clicks then edit the curve), and its device and control in the head, under the name (<see cref="HeadFrame"/>).
    /// </summary>
    private (Control Head, Control Track) WithAutomation(string lane, Func<Control> head, Control track)
    {
        if (!Editing.AutomationShown.Contains(lane)) return (head(), track);
        var target = TargetOf(lane);
        var overlay = _curves[lane] = new AutomationTrack(_studio, _view, Editing, lane, target)
        {
            Overlay = true,
            PointHeld = (file, time) => { if (target.DeviceKey is null) Links.Hold(AutomationFile.KeyOf(lane, target.Parameter), file, time); },
            PointLeft = Links.LetGo,
            PasteAsked = () => PasteAutomation(lane),
        };
        _automationHeads[lane] = new AutomationHead(_studio, this, lane, target, overlay);
        return (head(), new Panel { Children = { track, overlay } });
    }

    /// <summary>The keys of the rows shown now (the checks).</summary>
    public IReadOnlyList<string> RowKeys => [.. _rows.Select(r => r.Key).OfType<string>()];
    /// <summary>A row's head and its track (the checks).</summary>
    internal (Control Head, Border Track)? RowOf(string key) => _rows.FirstOrDefault(r => r.Key == key) is { } row ? (row.Head, row.Track) : null;

    /// <summary>The least height of a track that shows its automation: its two choosers under each other below the name, or side by side.</summary>
    private const double TallAutomation = 64, ShortAutomation = 46;

    /// <summary>A track's height as shown: with its automation, room for the choosers (side by side on a track made lower than usual).</summary>
    private double Fitted(string? key, double height, double natural) =>
        key is null || !Editing.AutomationShown.Contains(key) ? height
        : height < natural ? Math.Max(height, ShortAutomation) : Math.Max(height, TallAutomation);

    private void AddRow(string? key, Control head, Control track, double height, bool pinned = false)
    {
        double natural = height;
        if (key is not null) height = _heights.Of(key, height);
        height = Fitted(key, height, natural);
        head.Height = height;
        head.ClipToBounds = true;
        // Over the track while it is selected; clicks go through it.
        var lit = new Border { Background = Look.SelectedRow, IsHitTestVisible = false, IsVisible = key is not null && _highlights.ContainsKey(key) && Editing.IsSelected(key) };
        if (key is not null && _highlights.TryGetValue(key, out var show)) _highlights[key] = selected => { show(selected); lit.IsVisible = selected; };
        var border = new Border { BorderBrush = Look.LineBrush, BorderThickness = new Thickness(0, 0, 0, 1), Child = new Panel { Children = { track, lit } }, Height = height };
        var row = new Row(key, head, border, pinned, natural);
        _rows.Add(row);
        (pinned ? _pinnedHeads : _heads).Children.Add(head);
        (pinned ? _pinnedTracks : _tracks).Children.Add(border);
        if (key is null) return;
        bool NearEdge(PointerEventArgs e) => e.IsIn(head) && e.GetPosition(head).Y >= head.Bounds.Height - 5 && !OnTarget(e.Source, head);
        head.AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (_resizing is { } r && r.Row == row)
            {
                if (e.GetCurrentPoint(head).Properties.IsLeftButtonPressed) SetHeight(row, r.DownHeight + e.GetPosition(this).Y - r.DownY);
                else EndResize();       // let go where nobody saw it
                return;
            }
            head.Cursor = NearEdge(e) ? UpDown : null;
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
            EndResize();
            e.Pointer.Capture(null);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        head.PointerCaptureLost += (_, _) => EndResize();
    }

    /// <summary>The edge is let go, or the mouse was taken away (another window came up): the track keeps the height it has.</summary>
    private void EndResize()
    {
        if (_resizing is null) return;
        _resizing = null;
        SaveHeightsSoon();
    }

    private void SetHeight(Row row, double height)
    {
        if (row.Key is null) return;
        height = Fitted(row.Key, _heights.Set(row.Key, height), row.Natural);
        row.Head.Height = height;
        row.Track.Height = height;
        SaveHeightsSoon();
    }

    /// <summary>The tracks scrolled to the last (Main), for the unattended check's picture.</summary>
    public void ScrollToEnd() => _vertical.ScrollToEnd();

    // ---- Reordering lanes (drag a head) ----------------------------------------------------------

    private readonly Border _dropLine = new() { Height = 3, Background = Look.AccentBrush, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false, IsVisible = false };
    private (string Lane, double DownY, bool Dragging)? _laneDrag;
    /// <summary>Pressed among several selected heads: a drag takes them all, a click selects just this one.</summary>
    private string? _pressedPick;

    /// <summary>One draggable thing in the track list: a lane, or a group (its head and its shown tracks), with where it sits.</summary>
    private sealed record Block(string Key, double Top, double Bottom, string? Group);

    /// <summary>
    /// The blocks from the top: each lane or MIDI track (with its automation row), each group's head (a
    /// group block also covers its shown tracks, and each of those tracks is a block of its own too).
    /// </summary>
    private List<Block> Blocks()
    {
        var blocks = new List<Block>();
        var lanes = _studio.Project?.Instruments ?? [];
        var groups = _studio.Project is { } p ? AHS.Server.TrackGroups.Load(p) : [];
        double y = 0;
        int open = -1;                // the group block the rows are inside of
        foreach (var row in _rows.Where(r => !r.Pinned))
        {
            double h = row.Track.Bounds.Height;
            string? k = row.Key;
            if (k is not null && k.StartsWith("group:", StringComparison.Ordinal) && groups.FirstOrDefault(g => g.Key == k) is { } g)
            {
                blocks.Add(new Block(k, y, y + h, null));
                open = blocks.Count - 1;
            }
            else if (k is not null && (lanes.Contains(k, StringComparer.OrdinalIgnoreCase) || Midi.MidiStore.TrackOf(k) is not null))
            {
                string? own = AHS.Server.TrackGroups.Of(groups, k)?.Key;
                blocks.Add(new Block(k, y, y + h, own));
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

    /// <summary>The style class of a head's switches: what is pressed is larger than what is drawn.</summary>
    private const string TargetClass = "target";
    /// <summary>The side of a switch's target.</summary>
    internal const double TargetSize = 24;

    /// <summary>On a switch, a chooser or a box: theirs to the last pixel, also where they reach into the edge that resizes. (The colour strip runs down to it and leaves it alone.)</summary>
    private static bool OnTarget(object? source, Avalonia.Visual within)
    {
        for (var v = source as Avalonia.Visual; v is not null && v != within; v = v.GetVisualParent())
            if (v is Chooser or DragBox || v is Border { Classes: var classes } && classes.Contains(TargetClass)) return true;
        return false;
    }

    /// <summary>On one of a head's own controls (boxes, buttons, the colour strip): they keep their drags and clicks.</summary>
    private static bool OnControl(object? source, Avalonia.Visual within)
    {
        for (var v = source as Avalonia.Visual; v is not null && v != within; v = v.GetVisualParent())
            if (v is DragBox or Chooser or Button or ToggleButton or ComboBox or TextBox or NumericUpDown or Slider || (v is InputElement { Cursor: not null } && v is Border)) return true;
        return false;
    }

    private void OnHeadsPressed(object? sender, PointerPressedEventArgs e)
    {
        _pressedPick = null;
        if (!e.GetCurrentPoint(_heads).Properties.IsLeftButtonPressed || (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Shift)) != 0) return;
        if (!e.IsIn(_heads) || OnControl(e.Source, _heads)) return;
        double y = e.GetPosition(_heads).Y;
        // A group's head drags the whole group; a track's head, the track (a track inside a group's block is its own block).
        var all = Blocks();
        var block = all.Where(b => y >= b.Top && y < b.Bottom).OrderBy(b => b.Bottom - b.Top).FirstOrDefault();
        _laneDrag = block is null ? null : (block.Key, y, false);
    }

    /// <summary>What a drag of a head takes with it: every selected track when it is one of them.</summary>
    private IReadOnlyCollection<string> Dragged(string subject) =>
        Editing.IsSelected(subject) && Editing.SelectedTracks.Count > 1 ? Editing.SelectedTracks : [subject];

    /// <summary>
    /// Where a drag of tracks (or groups' keys) would land: the place among the units that stay
    /// (a group counts as one; tracks of a group move among its tracks only) and where the line goes.
    /// </summary>
    private int DropIndex(double y, IReadOnlyCollection<string> subjects, out double lineY)
    {
        var all = Blocks();
        var (inside, keys) = AHS.Server.TrackGroups.Moving(_studio.TrackOrder(), _studio.Project is { } p ? AHS.Server.TrackGroups.Load(p) : [], subjects);
        var others = all.Where(b => b.Group == inside?.Key && !keys.Contains(b.Key)).ToList();
        int index = others.Count(b => (b.Top + b.Bottom) / 2 < y);
        lineY = others.Count == 0 ? all.FirstOrDefault(b => keys.Contains(b.Key))?.Top ?? 0 : index < others.Count ? others[index].Top : others[^1].Bottom;
        return index;
    }

    private void OnHeadsMoved(object? sender, PointerEventArgs e)
    {
        if (_laneDrag is not { } d || _resizing is not null) return;
        if (!e.GetCurrentPoint(_heads).Properties.IsLeftButtonPressed) { EndLaneDrag(); return; }
        double y = e.GetPosition(_heads).Y;
        if (!d.Dragging)
        {
            if (Math.Abs(y - d.DownY) < 6) return;
            _laneDrag = d with { Dragging = true };
            e.Pointer.Capture(_heads);
            _heads.Cursor = Carried;
        }
        DropIndex(y, Dragged(d.Lane), out double lineY);
        _dropLine.Margin = new Thickness(0, Math.Max(0, lineY - 1.5), 0, 0);
        _dropLine.IsVisible = true;
    }

    private void OnHeadsReleased(object? sender, PointerReleasedEventArgs e)
    {
        string? clicked = _pressedPick;
        _pressedPick = null;
        if (_laneDrag is not { Dragging: true } && clicked is not null) Editing.SelectedLane = clicked;
        if (_laneDrag is not { } d) return;
        EndLaneDrag();
        if (!d.Dragging) return;
        e.Pointer.Capture(null);
        e.Handled = true;
        var subjects = Dragged(d.Lane);
        MoveUnits(subjects, DropIndex(e.GetPosition(_heads).Y, subjects, out _));
    }

    /// <summary>The heads are let go, or the mouse was taken away: then nothing moves.</summary>
    private void EndLaneDrag()
    {
        if (_laneDrag is null) return;
        _laneDrag = null;
        _dropLine.IsVisible = false;
        _heads.Cursor = null;
    }

    /// <summary>
    /// A drag's drop: tracks or whole groups (their keys) to a place among the units that stay, one
    /// undo step. A group's tracks go with it, in their order; groups stay together after any move.
    /// </summary>
    public void MoveUnits(IReadOnlyCollection<string> subjects, int index)
    {
        if (_studio.Project is not { } p) return;
        var order = _studio.TrackOrder();
        var moved = AHS.Server.TrackGroups.Move(order, AHS.Server.TrackGroups.Load(p), subjects, index);
        if (moved.SequenceEqual(order)) return;
        _studio.SetTrackOrder(moved);
        Rebuild();
    }

    // ---- Selecting and grouping tracks -------------------------------------------------------------

    /// <summary>Each head's highlight, on while its track is selected.</summary>
    private readonly Dictionary<string, Action<bool>> _highlights = new(StringComparer.OrdinalIgnoreCase);

    private void Highlight() { foreach (var (key, show) in _highlights) show(Editing.IsSelected(key)); }

    /// <summary>
    /// A head that shows whether its track is selected: its title line filled with the track's colour (the name and the fold
    /// arrow in what reads on it), the head itself a step lighter. Its lane gets lighter too, in <see cref="AddRow"/>.
    /// </summary>
    private void Highlighted(string key, Action<IBrush> background, Panel title, TextBlock name, IBrush colour, Action<IBrush?>? arrow = null)
    {
        var fill = (colour as ISolidColorBrush)?.Color ?? Look.Original;
        var ink = Look.Brush(Look.TextOn(fill));
        _highlights[key] = selected =>
        {
            background(selected ? Look.HoverBrush : Look.RaisedBrush);
            title.Background = selected ? colour : null;
            if (selected) name.Foreground = ink; else name.ClearValue(TextBlock.ForegroundProperty);
            arrow?.Invoke(selected ? ink : null);
        };
        _highlights[key](Editing.IsSelected(key));
    }

    /// <summary>A press on a head selects its track; with Ctrl it joins (or leaves) the selection, with Shift every track up to it does.</summary>
    private void SelectOnPress(Control head, string key, TextBlock? renames = null) => head.PointerPressed += (_, e) =>
    {
        if (!e.IsIn(head) || !e.GetCurrentPoint(head).Properties.IsLeftButtonPressed) return;
        _headPressed = true;
        if (e.ClickCount == 2 && e.KeyModifiers == KeyModifiers.None && !ReferenceEquals(e.Source, renames) && !OnControl(e.Source, head))
        {
            // A double-click beside the name and the controls: the detail view. Main and groups have only devices.
            Editing.SelectedLane = key;
            Editing.AskDetail(key == MainTrack.Id || key.StartsWith("group:", StringComparison.Ordinal) ? true : null);
            return;
        }
        if (key != MainTrack.Id && e.KeyModifiers.HasFlag(KeyModifiers.Shift)) Editing.PickTo(key, [.. _rows.Where(r => !r.Pinned && _highlights.ContainsKey(r.Key ?? "")).Select(r => r.Key!)]);
        else if (key != MainTrack.Id && e.KeyModifiers.HasFlag(KeyModifiers.Control)) Editing.PickAlso(key);
        else if (Editing.SelectedTracks.Count > 1 && Editing.IsSelected(key)) _pressedPick = key;
        else Editing.SelectedLane = key;
    };

    /// <summary>Ctrl+G: the selected tracks, lanes and MIDI alike, in one group at the first one's place.</summary>
    public void GroupSelected() => Group(Editing.SelectedTracks);

    private void Group(IReadOnlyCollection<string> tracks)
    {
        if (_studio.Project is not { } p) return;
        var chains = AHS.Server.Chains.Read(p);
        var automation = AutomationEndpoints.Read(p);
        if (AHS.Server.TrackGroups.Together(AHS.Server.TrackGroups.Load(p), _studio.TrackOrder(), tracks, k => AutomationMenu.Devices(automation, chains.Of(k), k) is { } own && (own.Count > 1 || own[0].Automated), out string? why) is not var (groups, order, group))
        {
            Say(why!);
            return;
        }
        _studio.SetTrackOrder(order, groups);
        Editing.SelectedLane = group.Key;
        OnEditingChanged();
        Rebuild();
        Say($"{group.Name}: {group.Members.Count} track{(group.Members.Count == 1 ? "" : "s")}.");
    }

    /// <summary>Ctrl+Shift+G: the selected groups (or the selected tracks' groups) taken apart; the tracks stay.</summary>
    public void UngroupSelected()
    {
        if (_studio.Project is not { } p) return;
        var groups = AHS.Server.TrackGroups.Load(p);
        var apart = groups.Where(g => Editing.SelectedTracks.Any(t => t == g.Key || g.Members.Contains(t, StringComparer.OrdinalIgnoreCase))).ToList();
        if (apart.Count == 0) { Say("Select a group first."); return; }
        _studio.SetTrackOrder(_studio.TrackOrder(), [.. groups.Except(apart)]);
        if (apart.Any(g => g.Key == Editing.SelectedLane)) Editing.SelectedLane = apart[0].Members[0];
        OnEditingChanged();
        Rebuild();
        Say($"{string.Join(", ", apart.Select(g => g.Name))} ungrouped.");
    }

    /// <summary>A track's height by its key (the unattended check); returns the height it got.</summary>
    public double SetRowHeight(string key, double height)
    {
        if (_rows.FirstOrDefault(r => r.Key == key) is not { } row) return 0;
        SetHeight(row, height);
        _heights.Save();
        return row.Head.Height;
    }

    /// <summary>H: every track as high as lets all of them be seen at once (at the least height when they are too many).</summary>
    public void FitHeights()
    {
        double room = _vertical.Bounds.Height;
        if (room <= 0) return;
        var rows = _rows.Where(r => !r.Pinned).ToList();
        bool Fits(Row r) => r.Key is not null && !IsGroup(r.Key);
        double Total(double h) => rows.Sum(r => Fitted(r.Key, Fits(r) ? h : r.Natural, r.Natural));
        double? height = AHS.Server.ViewChoices.TrackHeight(room, RowHeights.Min, RowHeights.Max, Total);
        foreach (var r in rows) if (r.Key is not null) _heights.Set(r.Key, Fits(r) ? height ?? RowHeights.Min : r.Natural);
        _unfolded.Clear();
        Rebuild();
        Say(height is null ? "Tracks are at their lowest height" : "Tracks fitted to the height");
    }

    /// <summary>How the detail view was left (view.json); set, it is saved at once.</summary>
    public RowHeights.DetailState DetailState
    {
        get => _heights.Detail;
        set { if (_heights.Detail == value) return; _heights.Detail = value; _heights.Save(); }
    }

    /// <summary>The view state (heights, mutes, the key…) saved shortly.</summary>
    public void SaveView() => SaveHeightsSoon();

    private void SaveHeightsSoon()
    {
        if (_closed) return;
        _saveHeights ??= new DispatcherTimer(TimeSpan.FromMilliseconds(600), DispatcherPriority.Background, (_, _) =>
        {
            _saveHeights!.Stop();
            KeepView();
            _heights.Save();
        });
        KeepView();         // now too: the view may close before it is saved, and the studio's stems are the next project's then
        _saveHeights.Stop();
        _saveHeights.Start();
    }

    private void KeepView()
    {
        _heights.Muted = [.. Editing.Muted];
        _heights.Soloed = [.. Editing.Soloed];
        _heights.Automation = [.. Editing.AutomationShown];
        _heights.StemsOn = [.. _studio.Stems.Keys];
        _heights.SongWithoutDrums = _studio.SongWithoutDrums;
        _heights.SongMuted = _studio.SongMuted;
        _heights.ShowWaveforms = Editing.Overlay!.Shown;
        _heights.Armed = [.. Editing.Armed];
        _heights.Key = Editing.Key;
        _heights.RecordKeys = Editing.RecordKeys.ToDictionary(kv => kv.Key, kv => kv.Value.ToString());
    }

    /// <summary>The row under the pointer (the scrolling tracks, or the pinned ones under them).</summary>
    private Row? RowAt(PointerEventArgs e) => RowAt(e.GetPosition);
    private Row? RowAt(Func<Visual, Point> at)
    {
        double py = at(_pinnedTracks).Y;
        bool pinned = py >= 0 && py < _pinnedTracks.Bounds.Height;
        double y = pinned ? py : at(_tracks).Y, top = 0;
        foreach (var row in _rows.Where(r => r.Pinned == pinned))
        {
            double h = row.Track.Bounds.Height;
            if (y >= top && y < top + h) return row;
            top += h;
        }
        return null;
    }

    /// <summary>A MIDI track's head: number (on/off), name (double-click renames), its instrument, clips and notes, remove.</summary>
    private Control MidiHead(AHS.Server.MidiTrack track, int number)
    {
        var p = _studio.Project!;
        string lane = Midi.MidiStore.LaneOf(track.Id);
        var instrument = AHS.Server.Chains.Read(p).Of(lane).Instrument;
        int notes = (track.Clips ?? []).Sum(c => Midi.MidiStore.Played(c).Count());
        var name = HeadName(track.Name);
        name.DoubleTapped += (_, _) => _studio.Start(() => Rename(lane));
        var colour = track.Colour is { } own && Color.TryParse(Look.Shown(own), out var parsed) ? new SolidColorBrush(parsed) : Look.MidiBrush;
        var activator = Chip(number.ToString(), !track.Muted, colour, "Track on/off", () => { _studio.Midi.Mute(track.Id); Rebuild(); });
        var solo = Chip("S", Editing.Soloed.Contains(lane), Look.AccentBrush, "Solo", () => { Editing.Toggle(Editing.Soloed, lane); Rebuild(); });
        // Freeze: the instrument rendered to audio, which plays instead (lighter); again to unfreeze.
        var freeze = Chip("❄", track.Frozen, Look.AccentBrush, track.Frozen ? "Frozen: click to unfreeze" : "Freeze (render to audio)", async () =>
        {
            if (track.Frozen) _studio.UnfreezeMidi(track.Id);
            else await _studio.FreezeMidi(track.Id);
            Rebuild();
        });
        // As a lane's head: number, S; volume and pan beside the instrument; clips and notes under it.
        var plays = Detail(instrument is null ? "no instrument" : Beside(track.Name, instrument.Name));
        ToolTip.SetTip(plays, instrument?.Name ?? "Double-click an instrument in Plug-ins");
        void PickColour(Control at) => Swatches.Picker(hex => { _studio.Midi.SetColour(track.Id, hex); Rebuild(); }).ShowAt(at);
        var head = HeadFrame(lane, colour, PickColour, Switches(activator, solo, freeze), name,
            Line(plays, Volume(lane, 1), PanBox(lane)),
            Detail(track.Frozen ? $"frozen · {Counted(notes, "note")}" : $"{Counted(track.Clips?.Count ?? 0, "clip")} · {Counted(notes, "note")}"));
        SelectOnPress(head, lane, name);
        // The same menu as a sample lane's (the colour is picked by clicking the colour strip).
        head.ContextMenu = new ContextMenu
        {
            ItemsSource = new[]
            {
                Item("Rename…", () => _studio.Start(() => Rename(lane))),
                Item("Duplicate", () => { if (_studio.Midi.Duplicate(track.Id) is { } copy) { Editing.SelectedLane = Midi.MidiStore.LaneOf(copy.Id); _studio.Changed(); Rebuild(); } }),
                CopyItem(lane), PasteItem(lane),
                DeleteItem(lane),
            }.Concat(GroupItems(lane)).ToArray(),
        };
        return head;
    }

    private bool _stemsOpen;

    /// <summary>
    /// The stems group (click to open): the drum stem and each kit stem as audio tracks, muted until
    /// unmuted (then heard with the song, at their own level).
    /// </summary>
    private void AddStems(AHS.Server.ProjectSession p)
    {
        var names = new[] { "drums" }.Concat(p.Kit.Names.Select(n => $"kit_{n}")).ToList();
        var toggle = new Button { Content = Icons.WithLabel(_stemsOpen ? "fold-open" : "fold-shut", $"Stems ({names.Count}){(_studio.Stems.Count > 0 ? $" · {_studio.Stems.Count} on" : "")}", 12), Background = Brushes.Transparent, BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(0), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        toggle.Click += (_, _) => { _stemsOpen = !_stemsOpen; Rebuild(); };
        ToolTip.SetTip(toggle, "Drum and kit stems");
        AddRow(null, toggle, new Border { Background = Look.SurfaceBrush }, 26);
        if (!_stemsOpen) return;
        foreach (string name in names)
        {
            bool on = _studio.Stems.ContainsKey(name);
            var unmute = Chip("icon:hear", on, Look.OriginalBrush, on ? "Stem on/off (mutes the song)" : "Stem on/off", () =>
            {
                if (!_studio.Stems.Remove(name)) _studio.Stems[name] = _studio.LevelOf($"stem:{name}", 1);
                _studio.ApplyMix();
                SaveHeightsSoon();
                Rebuild();
            });
            // A stem's volume is kept with the project (levels "stem:name"); on or off is for now only.
            var fader = new DragBox(DragBox.DbOf(_studio.LevelOf($"stem:{name}", 1)), DragBox.Floor, 6, 0, 0.4, DragBox.Db, DragBox.VolumeFill, "Volume") { IsEnabled = on };
            fader.Changed += db => { if (_studio.Stems.ContainsKey(name)) { _studio.Stems[name] = DragBox.LevelOf(db); _studio.ApplyMix(); } };
            fader.Committed += db => _studio.SetLevel($"stem:{name}", DragBox.LevelOf(db));
            string label = AHS.Server.TrackNames.OfStem(name);
            var head = HeadFrame($"stem:{name}", Look.LineStrongBrush, null, Switches(unmute), new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center }, Line(null, fader, PanBox($"stem:{name}")), null, selectable: false);
            head.Background = Look.SurfaceBrush;
            AddRow($"stem:{name}", head, new WaveTrack(_studio, _view, Editing, () => Editing.Overlay!.Row(name), on ? Look.Original : Look.LineStrong), 52);
        }
    }

    /// <summary>
    /// The Song track: its fader, and [Stem] (the song with its drum stem taken out, to hear the lanes
    /// in place of its drums). Silent while any stem is on.
    /// </summary>
    private Control SongHead()
    {
        var stem = Chip("Stem", _studio.SongWithoutDrums, Look.AccentBrush, _studio.SongWithoutDrums
            ? "Back to the whole song"
            : "Song without drums", () =>
            {
                _studio.SongWithoutDrums = !_studio.SongWithoutDrums;
                _studio.ApplyMix();
                SaveHeightsSoon();
                Rebuild();
            });
        // On and off as a track's number: a stem that is on silences the song, and a click then takes the stems off.
        bool heard = !_studio.SongSilenced && !_studio.SongMuted;
        var mute = Chip("icon:hear", heard, Look.OriginalBrush, _studio.SongSilenced ? "Turn the stems off and the song on" : "Song on/off", () =>
        {
            if (_studio.SongSilenced) { _studio.Stems.Clear(); _studio.SongMuted = false; }
            else _studio.SongMuted = !_studio.SongMuted;
            _studio.ApplyMix();
            SaveHeightsSoon();
            Rebuild();
        });
        Control second = _studio.SongSilenced
            ? Detail("muted by a stem")
            : Line(null, Volume("song", 1), PanBox("song"));
        var head = HeadFrame("song", Look.OriginalBrush, null, Switches(mute, stem), HeadName(_studio.SongWithoutDrums ? "Song (no drums)" : "Song"), second, null, selectable: false);
        return head;
    }

    /// <summary>Main's head: its fader, its meter (the loudest lane), click to see its devices.</summary>
    private Control MainHead()
    {
        var head = HeadFrame(MainTrack.Id, Look.PlayheadBrush, null, null, HeadName("Main"), Line(Detail(""), Volume(MainTrack.Id, 1), PanBox(MainTrack.Id)), null);
        ToolTip.SetTip(head, "Main: all tracks");
        SelectOnPress(head, MainTrack.Id);
        head.ContextMenu = new ContextMenu
        {
            ItemsSource = new[]
            {
                Item("Show devices", () => { Editing.SelectedLane = MainTrack.Id; Editing.AskDetail(true); }),
                ShowItem(MainTrack.Id),
                CopyItem(MainTrack.Id), PasteItem(MainTrack.Id),
            },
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
        Links.Bind(box, lane, AutomationFile.KeyOf(lane, parameter), $"{_studio.NameOf(lane)} {parameter.ToString().ToLowerInvariant()}", (f, t) =>
        {
            var values = f.At(lane, t);
            return parameter == AutomationParameter.Volume
                ? DragBox.DbOf(_studio.LevelOf(lane)) + 20 * Math.Log10(values.Volume / 100)
                : values.Pan * 50;
        });
    }

    /// <summary>
    /// Show automation (a device's or a plug-in's parameter): opens the lane's automation with both choosers on it. As in Live
    /// that makes no curve: without one, <paramref name="knob"/> says what it is and where it stands, and a click on the lane starts it.
    /// </summary>
    public void ShowDeviceAutomation(string lane, string deviceKey, AutomationTarget.Knob? knob = null)
    {
        var target = TargetOf(lane);
        if (knob is not null) target.Knobs[deviceKey] = knob;
        target.DeviceKey = deviceKey;
        ShowTarget(lane);
    }

    /// <summary>Opens a lane's automation on what its target is.</summary>
    private void ShowTarget(string lane)
    {
        Editing.AutomationShown.Add(lane);
        TargetOf(lane).AutomatedOnly = false;
        SaveHeightsSoon();
        BringUp(lane);
    }

    /// <summary>Selects a track and shows its head (from the export window's list).</summary>
    public void SelectTrack(string lane)
    {
        Editing.SelectedLane = lane;
        BringUp(lane);
    }

    /// <summary>Scrolls to a track's head. A track in a folded group has no row to show, so the group is opened.</summary>
    private void BringUp(string lane)
    {
        if (_studio.Project is { } p && AHS.Server.TrackGroups.Of(AHS.Server.TrackGroups.Load(p), lane) is { Folded: true } folded)
        {
            AHS.Server.TrackGroups.Save(p, [.. AHS.Server.TrackGroups.Load(p).Select(g => g.Id == folded.Id ? g with { Folded = false } : g)]);
            _studio.Changed();
        }
        Rebuild();
        Dispatcher.UIThread.Post(() => _rows.FirstOrDefault(r => string.Equals(r.Key, lane, StringComparison.OrdinalIgnoreCase) && !r.Pinned)?.Head.BringIntoView(), DispatcherPriority.Loaded);
    }

    // ---- Copying automation from track to track ------------------------------------------------

    private bool TakesAutomation(string? track) => track is not null && _studio.Project is { } p
        && (track == MainTrack.Id || IsGroup(track) && AHS.Server.TrackGroups.Load(p).Any(g => g.Key == track) || p.Instruments.Contains(track, StringComparer.OrdinalIgnoreCase) || Midi.MidiStore.TrackOf(track) is { } midi && _studio.Midi.Track(midi) is not null);

    private MenuItem ShowItem(string track) =>
        Item(ShowsAutomation(track) ? "Hide automation" : "Show automation", () => { Editing.SelectedLane = track; ToggleAutomation(track); });

    private MenuItem CopyItem(string track)
    {
        var item = Item("Copy all automation", () => Say(CopyAutomation(track)));
        item.AttachedToVisualTree += (_, _) => item.IsEnabled = _studio.Project is { } p && AutomationMenu.Devices(AutomationEndpoints.Read(p), Chains.Read(p).Of(track), track).Any(d => d.Automated);
        return item;
    }

    private MenuItem PasteItem(string track)
    {
        var item = Item("Paste automation", () => Say(PasteAutomation(track)));
        item.AttachedToVisualTree += (_, _) => item.IsEnabled = CopiedLast.Curves is not null;
        return item;
    }

    /// <summary>Every curve of a track copied.</summary>
    private string CopyAutomation(string track)
    {
        if (_studio.Project is not { } p) return "";
        var copy = AutomationCopy.Whole(p.OutDir, AutomationEndpoints.Read(p), Chains.Read(p).Of(track), track);
        if (copy.Curves.Count == 0) return $"{_studio.NameOf(track)} has no automation.";
        CopiedLast.Put(CopyOf.Track, copy, _studio.NameOf(track));
        return $"Copied{Editing.AutomationNote(copy.Curves.Count, "")} of {_studio.NameOf(track)}.";
    }

    /// <summary>
    /// The copied automation onto a track, as one undo step: all of a track's curves each onto its own control there; points (at the
    /// playhead) or one curve onto the curve that is shown, or, on a track that shows none, onto the control they are of, which then shows.
    /// </summary>
    private string PasteAutomation(string? track)
    {
        if (_studio.Project is not { } p || CopiedLast.Curves is not { } copied) return "No automation copied.";
        if (track is null || !TakesAutomation(track)) return "Select a track first.";
        if (copied.What == CopyOf.Track)
        {
            var done = PasteResult.Nothing;
            _studio.History.Commit();
            if (AutomationEndpoints.Change(p, file => (done = copied.Copy.PasteWhole(file, p.OutDir, track, Chains.Read(p).Of(track))).Curves > 0))
            {
                Editing.PickedPoints = null;
                _studio.Changed();
                Rebuild();
            }
            return $"{(done.Curves > 0 ? $"Pasted{Editing.AutomationNote(done.Curves, "")} onto {_studio.NameOf(track)}" : "Nothing pasted")}.{done.Note(_studio.NameOf(track))}";
        }
        Editing.SelectedLane = track;
        if (!_curves.ContainsKey(track) || !TargetOf(track).Shows)
        {
            var curve = copied.Copy.Curves[0];
            if (curve.Mixer is { } mixer)
            {
                if (!AutomationMenu.Has(track, mixer)) return $"Nothing pasted.{new PasteResult(0, []) { NotOnGroups = [curve.Label] }.Note(_studio.NameOf(track))}";
                TargetOf(track).Parameter = mixer;
                TargetOf(track).DeviceKey = null;
                ShowTarget(track);
            }
            else if (copied.Copy.KeyOn(curve, p.OutDir, track, Chains.Read(p).Of(track)) is { } key)
                ShowDeviceAutomation(track, key, new(curve.Label, _studio.StandsAt(track, key) ?? curve.Default, 0) { Drawn = true });
            else return $"Nothing pasted.{new PasteResult(0, [curve.Label]).Note(_studio.NameOf(track))}";
        }
        return _curves.GetValueOrDefault(track)?.Paste(copied, _cursor()) ?? "";
    }

    private AutomationTarget TargetOf(string lane) => _automation.TryGetValue(lane, out var target) ? target : _automation[lane] = new AutomationTarget();

    /// <summary>What a lane's automation row edits (the checks).</summary>
    public AutomationTarget AutomationOf(string lane) => TargetOf(lane);

    /// <summary>Whether a lane, MIDI track, group or Main shows its automation.</summary>
    public bool ShowsAutomation(string lane) => Editing.AutomationShown.Contains(lane);

    /// <summary>
    /// A hand is on a plug-in's knob or its slider: the lane's automation goes to it. A lane that shows none only remembers it,
    /// for when it does (A); one whose curve is being drawn or whose list is open stays where it is. Nothing is saved.
    /// </summary>
    public void ShowKnob(string lane, string key, AutomationTarget.Knob knob)
    {
        var target = TargetOf(lane);
        target.Knobs[key] = knob;
        if (target.DeviceKey != key && (_curves.GetValueOrDefault(lane)?.Editing == true || AutomationHeadOf(lane)?.Choosing == true)) return;
        target.DeviceKey = key;
        if (ShowsAutomation(lane)) AutomationHeadOf(lane)?.Refresh();
    }

    /// <summary>The knob moved on: its line, or its curve as it is being recorded.</summary>
    public void FollowKnob(string lane, string key, AutomationTarget.Knob knob, List<AutomationPoint>? recording)
    {
        var target = TargetOf(lane);
        if (target.Knobs.ContainsKey(key) || target.DeviceKey == key) target.Knobs[key] = knob;
        if (target.DeviceKey != key) return;
        target.Recording = recording is null ? null : (key, recording);
        _curves.GetValueOrDefault(lane)?.InvalidateVisual();
    }

    /// <summary>What was recorded is in the project's file now.</summary>
    public void KnobRecorded(string lane, string key)
    {
        var target = TargetOf(lane);
        if (target.Recording is { } take && take.Key == key) target.Recording = null;
        Rebuild();
    }

    /// <summary>A lane's (or Main's) pan as Live shows it: 50L to 50R; heard and exported once released.</summary>
    private DragBox PanBox(string lane)
    {
        var p = _studio.Project!;
        var box = new DragBox(AHS.Server.AutomationEndpoints.PanOf(p, lane) * 50, -50, 50, 0, 0.5, DragBox.Pan, DragBox.PanFill,
                              "Pan (double-click: centre)");
        box.Committed += v => { AHS.Server.AutomationEndpoints.SetPan(p, lane, Math.Round(v) / 50); _studio.Changed(); _studio.ApplyMix(); };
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
                ArmChanged();
            });
        var pick = new MenuItem { Header = $"Record key: {key}…" };
        pick.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not Window owner) return;
            if (await KeyPicker.Ask(owner, _studio.NameOf(lane), RecordKeyOf(lane, number)) is { } chosen)
            {
                foreach (var other in Editing.RecordKeys.Where(kv => kv.Value == chosen && kv.Key != lane).Select(kv => kv.Key).ToList()) Editing.RecordKeys.Remove(other);
                Editing.RecordKeys[lane] = chosen;
                SaveHeightsSoon();
                Rebuild();
                Say($"{_studio.NameOf(lane)} records with {KeyName(chosen)}.");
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
        if (!_studio.IsRecording || _studio.Project is null || e.KeyModifiers.HasFlag(KeyModifiers.Control)) return false;
        bool any = false;
        var order = _studio.TrackOrder();
        for (int i = 0; i < order.Count; i++)
            if (Editing.Armed.Contains(order[i]) && RecordKeyOf(order[i], i + 1) == e.Key) { RecordLane(order[i]); any = true; }
        return any;
    }

    /// <summary>A line under a head's name: something on the left, boxes on the right.</summary>
    /// <summary>
    /// A group's head (as Live's group track): fold, the group's mute and solo for all its tracks,
    /// its volume over theirs, ungroup. Right-click a track's head to group it.
    /// </summary>
    private Control GroupHead(AHS.Server.TrackGroup group)
    {
        var p = _studio.Project!;
        void Save(Func<List<AHS.Server.TrackGroup>, List<AHS.Server.TrackGroup>> change)
        {
            AHS.Server.TrackGroups.Save(p, change(AHS.Server.TrackGroups.Load(p)));
            _studio.Changed();
            OnEditingChanged();
            Rebuild();
        }
        string arrow = group.Folded ? "fold-shut" : "fold-open";
        var fold = Target(Icons.Get(arrow, 12), group.Folded ? "Unfold" : "Fold", () => Save(gs => gs.Select(g => g.Id == group.Id ? g with { Folded = !g.Folded } : g).ToList()));
        int devices = AHS.Server.Chains.Read(p).Of(group.Key).Devices.Count;
        var name = HeadName($"{group.Name} ({group.Members.Count}){(devices > 0 ? $" · {devices} fx" : "")}");
        name.DoubleTapped += (_, _) => _studio.Start(() => Rename(group.Key));
        var mute = Chip("icon:hear", !Editing.Muted.Contains(group.Key), Look.OriginalBrush, "Group on/off (all its tracks)", () => { Editing.Toggle(Editing.Muted, group.Key); Rebuild(); });
        var solo = Chip("S", Editing.Soloed.Contains(group.Key), Look.AccentBrush, "Solo the group", () => { Editing.Toggle(Editing.Soloed, group.Key); Rebuild(); });
        var head = new DockPanel();
        // Pressing the head selects the group: its devices show below, and a device added goes to it.
        SelectOnPress(head, group.Key, name);
        var meter = new MiniMeter { Margin = new Thickness(0, 2, 3, 2) };
        _meters[group.Key] = meter;
        DockPanel.SetDock(meter, Dock.Right);
        head.Children.Add(meter);
        var line = new DockPanel { Margin = new Thickness(3, 2) };
        DockPanel.SetDock(fold, Dock.Left);
        line.Children.Add(fold);
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        var volume = Volume(group.Key, 1);
        var choosers = _automationHeads.GetValueOrDefault(group.Key);
        if (choosers is null) right.Children.Add(volume);
        right.Children.Add(Switches(mute, solo));
        DockPanel.SetDock(right, Dock.Right);
        line.Children.Add(right);
        if (NotHeard(group.Key) is { } mark) { DockPanel.SetDock(mark, Dock.Left); line.Children.Add(mark); }
        line.Children.Add(name);
        if (choosers is null) head.Children.Add(line);
        else
        {
            // As on a track: the choosers under the name, the volume beside them, over the step.
            volume.Width = 78;
            choosers.Boxes = volume;
            choosers.Margin = new Thickness(14, 0, 6, 0);
            line.Margin = new Thickness(3, 2, 3, 0);
            head.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Top, Children = { line, choosers } });
            head.SizeChanged += (_, e) => choosers.Stacked = e.NewSize.Height >= TallAutomation - 1.5;       // without the line under the head
        }
        // A group has no colour of its own: a neutral light grey stands for it.
        Highlighted(group.Key, brush => head.Background = brush, line, name, Look.OriginalBrush, ink => fold.Child = Icons.Get(arrow, 12, ink));
        var ungroup = Item("Ungroup", () => DeleteTracks([group.Key]));
        ungroup.InputGesture = new KeyGesture(Avalonia.Input.Key.G, KeyModifiers.Control | KeyModifiers.Shift);
        head.ContextMenu = new ContextMenu { ItemsSource = new[] { Item("Rename…", () => _studio.Start(() => Rename(group.Key))), ShowItem(group.Key), CopyItem(group.Key), PasteItem(group.Key), ungroup } };
        return new Border { Child = head, BorderBrush = Look.LineBrush, BorderThickness = new Thickness(0, 0, 0, 1) };
    }

    /// <summary>The grouping items of a track head's menu: a new group, into an existing one, out of its group; for every selected track when it is one of them.</summary>
    private IEnumerable<MenuItem> GroupItems(string lane)
    {
        var p = _studio.Project!;
        var groups = AHS.Server.TrackGroups.Load(p);
        var own = AHS.Server.TrackGroups.Of(groups, lane);
        var group = Item("Group", () => Group(Dragged(lane)));
        // Its text as the menu opens: what is selected then.
        group.AttachedToVisualTree += (_, _) => group.Header = Dragged(lane).Count is > 1 and var n ? $"Group the {n} selected" : "Group";
        group.InputGesture = new KeyGesture(Avalonia.Input.Key.G, KeyModifiers.Control);
        void Into(string groupId)
        {
            var into = groups.First(g => g.Id == groupId);
            var picked = Dragged(lane);
            var tracks = _studio.TrackOrder().Where(t => picked.Contains(t, StringComparer.OrdinalIgnoreCase) && !into.Members.Contains(t, StringComparer.OrdinalIgnoreCase)).ToList();
            var next = tracks.Aggregate(groups, (gs, t) => AHS.Server.TrackGroups.Add(gs, t, groupId));
            // Its tracks sit together, the new ones after those it had.
            var order = _studio.TrackOrder().Where(t => !tracks.Contains(t)).ToList();
            order.InsertRange(order.FindLastIndex(t => into.Members.Contains(t, StringComparer.OrdinalIgnoreCase)) + 1, tracks);
            _studio.SetTrackOrder(order, next);
            OnEditingChanged();
            Rebuild();
        }
        yield return group;
        foreach (var g in groups.Where(g => g != own)) yield return Item($"Into {g.Name}", () => Into(g.Id));
        if (own is not null)
            yield return Item($"Out of {own.Name}", () =>
            {
                var next = Dragged(lane).Where(t => own.Members.Contains(t, StringComparer.OrdinalIgnoreCase)).Aggregate(groups, AHS.Server.TrackGroups.Remove);
                _studio.SetTrackOrder(_studio.TrackOrder(), next);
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

    /// <summary>The name in a head. It is cut to fit, so pointing at it shows it whole.</summary>
    private static TextBlock HeadName(string text)
    {
        var name = new TextBlock { Text = text, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
        name[!ToolTip.TipProperty] = name[!TextBlock.TextProperty];
        return name;
    }

    /// <summary>What a track plays, for under its name: nothing when that says the same.</summary>
    private static string Beside(string name, string plays) => string.Equals(name.Trim(), plays.Trim(), StringComparison.OrdinalIgnoreCase) ? "" : plays;

    private static string Counted(int n, string what) => $"{n} {what}{(n == 1 ? "" : "s")}";

    private static TextBlock Detail(string text) => new() { Text = text, FontSize = TextSize.Small, Foreground = Look.MutedBrush, TextTrimming = TextTrimming.CharacterEllipsis };

    /// <summary>A head's switches side by side: their targets touch and do not overlap.</summary>
    private static StackPanel Switches(params Control[] targets) { var s = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center }; foreach (var t in targets) s.Children.Add(t); return s; }

    /// <summary>Something small to click, in the middle of a target of at least <see cref="TargetSize"/> each way.</summary>
    private static Border Target(Control drawn, string tip, Action click)
    {
        var target = new Border { MinWidth = TargetSize, Height = TargetSize, Background = Brushes.Transparent, Cursor = Pointing, Child = drawn, Classes = { TargetClass } };
        drawn.HorizontalAlignment = HorizontalAlignment.Center;
        drawn.VerticalAlignment = VerticalAlignment.Center;
        ToolTip.SetTip(target, tip);
        target.PointerPressed += (_, e) => { if (e.GetCurrentPoint(target).Properties.IsLeftButtonPressed) { click(); e.Handled = true; } };
        return target;
    }

    private static StackPanel Controls(params Control[] chips) { var s = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center }; foreach (var c in chips) s.Children.Add(c); return s; }

    /// <summary>A flat head button (Live's track activator and solo): lit in <paramref name="lit"/> when on.</summary>
    private static Border Chip(string content, bool on, IBrush lit, string tip, Action click)
    {
        // Lit: the text that reads on the fill (dark on light fills); off: muted on the well.
        IBrush ink = !on ? Look.MutedBrush : lit is ISolidColorBrush solid ? Look.Brush(Look.TextOn(solid.Color)) : Look.OnLaneBrush;
        // "icon:name" shows that icon, anything else is a letter or number.
        Control child = content.StartsWith("icon:") ? Icons.Get(content[5..], content == "icon:record" ? 9 : 10, ink)
            : new TextBlock { Text = content, FontSize = TextSize.Small, FontWeight = FontWeight.SemiBold, Foreground = ink };
        child.HorizontalAlignment = HorizontalAlignment.Center;
        child.VerticalAlignment = VerticalAlignment.Center;
        var chip = new Border
        {
            MinWidth = 20, Height = 17, Padding = new Thickness(5, 0), CornerRadius = new CornerRadius(2),
            Background = on ? lit : Look.FieldBrush, BorderBrush = Look.FieldLineBrush, BorderThickness = new Thickness(1), Margin = new Thickness(2, 0),
            Child = child,
        };
        return Target(chip, tip, click);
    }

    /// <summary>
    /// A head's frame: colour strip (click: colour), then the top line (name, controls), the lines under
    /// it shown as the height allows, and the meter on the right edge.
    /// </summary>
    private Border HeadFrame(string key, IBrush colour, Action<Control>? pickColour, Control? controls, TextBlock name, Control? second, Control? third, bool selectable = true)
    {
        var strip = new Border { Width = 6, Background = colour };
        if (pickColour is not null)
        {
            strip.Cursor = Pointing;
            ToolTip.SetTip(strip, "Colour");
            strip.PointerPressed += (_, e) => { pickColour(strip); e.Handled = true; };
        }
        // The name's line is as high as its switches' targets; what is filled when the track is selected is lower.
        var fill = new Panel { Height = 18, VerticalAlignment = VerticalAlignment.Center };
        var top = new DockPanel();
        var first = new Panel { Height = TargetSize, Margin = new Thickness(0, 0, 0, -3), Children = { fill, top } };
        if (controls is not null) { DockPanel.SetDock(controls, Dock.Right); top.Children.Add(controls); }
        Action<IBrush?>? arrow = null;
        if (selectable && key != MainTrack.Id) { var fold = FoldButton(key); arrow = ink => fold.Child = Icons.Get(Folded(key) ? "fold-shut" : "fold-open", 10, ink ?? Look.MutedBrush); DockPanel.SetDock(fold, Dock.Left); top.Children.Add(fold); top.Margin = new Thickness(-5, 0, 0, 0); }
        else if (selectable) fill.Margin = new Thickness(-4, 0, 0, 0);      // the fill starts a little before the name
        if (NotHeard(key) is { } mark) { DockPanel.SetDock(mark, Dock.Left); top.Children.Add(mark); }
        top.Children.Add(name);
        var lines = new StackPanel { Margin = new Thickness(8, 1, 6, 4), Spacing = 3, VerticalAlignment = VerticalAlignment.Top, Children = { first } };
        // With its automation shown, the choosers are where the sample or instrument is named, beside the volume and pan.
        var choosers = _automationHeads.GetValueOrDefault(key);
        if (choosers is not null && second is DockPanel line)
        {
            if (line.Children.OfType<TextBlock>().FirstOrDefault() is { } detail)
            {
                line.Children.Remove(detail);
                ToolTip.SetTip(name, $"{name.Text}: {ToolTip.GetTip(detail) as string ?? detail.Text}");
            }
            choosers.Boxes = line;
            lines.Children.Add(choosers);
        }
        else
        {
            if (second is not null) lines.Children.Add(second);
            if (third is not null) lines.Children.Add(third);
        }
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
            Background = Look.RaisedBrush, BorderBrush = Look.LineBrush, BorderThickness = new Thickness(0, 0, 1, 1), Child = grid,
        };
        if (selectable) Highlighted(key, brush => head.Background = brush, fill, name, colour, arrow);
        // Lines that no longer fit are hidden, not squeezed.
        head.SizeChanged += (_, e) =>
        {
            if (choosers is not null) { choosers.Stacked = e.NewSize.Height >= TallAutomation - 0.5; return; }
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

    /// <summary>The mark of a track, group or Main with plug-ins that are not heard, and which those are (null: all are).</summary>
    private Border? NotHeard(string key)
    {
        if (_studio.Project is not { } p || AHS.Server.Chains.Read(p).Lanes.GetValueOrDefault(key) is not { } chain) return null;
        string[] why = [.. chain.Devices.Append(chain.Instrument).OfType<AHS.Plugins.ChainDevice>().Select(d => _studio.NotHeard(key, d) is { } x ? $"{d.Name} {x.TrimEnd('.')}." : null).OfType<string>()];
        return why.Length == 0 ? null : new Border { Classes = { NotHeardClass }, Background = Brushes.Transparent, Margin = new Thickness(0, 0, 4, 0), Child = Icons.Get("warning", 12, Look.FlagBrush), [ToolTip.TipProperty] = string.Join("\n", why) };
    }
    internal const string NotHeardClass = "not-heard";

    /// <summary>A track's fold arrow (as Live's): folded, the row is one line high; unfolded, it gets its height back.</summary>
    private Border FoldButton(string key)
    {
        bool folded = Folded(key);
        return Target(Icons.Get(folded ? "fold-shut" : "fold-open", 10, Look.MutedBrush), folded ? "Unfold" : "Fold", () => ToggleFold(key));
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
        string called = AHS.Server.TrackNames.Of(lane);
        var detail = Detail(sample is null ? "no sample" : Beside(called, Path.GetFileNameWithoutExtension(sample)));
        ToolTip.SetTip(detail, sample ?? "Drop a sample here");
        void PickColour(Control at) => Swatches.Picker(hex => Run(p2 => p2.SetLaneColour(lane.Id, hex))).ShowAt(at);
        // As Live's head: number, S and arm on the name's line; volume and pan under them, the sample beside.
        var laneName = HeadName(called);
        laneName.DoubleTapped += (_, _) => _studio.Start(() => Rename(lane.Id));       // as a MIDI track's name
        var head = HeadFrame(lane.Id, colour, PickColour, Switches(activator, solo, Arm(lane.Id, number)), laneName,
                             Line(detail, Volume(lane.Id, 1), PanBox(lane.Id)), null);
        if (detail.Text!.Length == 0) ToolTip.SetTip(laneName, $"{called}\n{sample}");
        _sampleNames[lane.Id] = (detail, detail.Text!, laneName, called);
        SelectOnPress(head, lane.Id, laneName);
        head.ContextMenu = new ContextMenu
        {
            ItemsSource = new[]
            {
                Item("Rename…", () => _studio.Start(() => Rename(lane.Id))),
                Item("Sample…", () => _studio.Start(() => PickSample(lane.Id))),
                Item("Duplicate", () => Run(p2 => { string copy = p2.DuplicateInstrument(lane.Id); AHS.Server.LaneCopy.Copy(p2, lane.Id, copy); Editing.SelectedLane = copy; })),
                CopyItem(lane.Id), PasteItem(lane.Id),
                DeleteItem(lane.Id),
            }.Concat(GroupItems(lane.Id)).ToArray(),
        };
        DragDrop.SetAllowDrop(head, true);
        // A MIDI file is none for the lane: the timeline takes it.
        head.AddHandler(DragDrop.DragOverEvent, (_, e) => e.Handled = Midi.MidiDrop.Files(e).Count == 0);
        head.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            if (Midi.MidiDrop.Files(e).Count > 0) return;
            e.Handled = true;
            if (SamplePicking.Sound(_studio, e.DataTransfer.TryGetFiles()) is { } path) Run(p2 => p2.SetLaneSamples(lane.Id, [path]));
        });
        return head;
    }

    private static MenuItem Item(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    /// <summary>A lane edit (one undo step), then the lanes are built again.</summary>
    private void Run(Action<AHS.Server.ProjectSession> change)
    {
        if (_closed || _studio.Project is not { } p) return;
        try { change(p); _studio.Changed(); Rebuild(); }
        catch (Exception e) when (e is ArgumentException or IOException) { _studio.Say(e.Message); }
    }

    private void Say(string message) { if (message.Length > 0) _studio.Say(message, info: true); }

    /// <summary>A lane, MIDI track or group renamed (a lane without a name has its sound's).</summary>
    private async Task Rename(string key)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || _studio.Project is not { } p) return;
        if (p.Lanes.FirstOrDefault(l => l.Id.Equals(key, StringComparison.OrdinalIgnoreCase)) is { } lane)
        {
            string? name = await Prompt.Ask(owner, $"Name of the lane (empty: {AHS.Server.TrackNames.OfId(lane.Id)})", lane.Name ?? "");
            if (name is not null) Run(p2 => p2.SetInstrument(lane.Id, string.IsNullOrWhiteSpace(name) ? null : name, lane.Note));
        }
        else if (Midi.MidiStore.TrackOf(key) is { } id && _studio.Midi.Track(id) is { } track)
        {
            if (await Prompt.Ask(owner, "Name of the MIDI track", track.Name) is { Length: > 0 } name) { _studio.Midi.Rename(id, name); Rebuild(); }
        }
        else if (AHS.Server.TrackGroups.Load(p).FirstOrDefault(g => g.Key == key) is { } group)
        {
            if (await Prompt.Ask(owner, "Name of the group", group.Name) is not { Length: > 0 } name) return;
            AHS.Server.TrackGroups.Save(p, [.. AHS.Server.TrackGroups.Load(p).Select(g => g.Key == key ? g with { Name = name } : g)]);
            _studio.Changed();
            Rebuild();
        }
    }

    // ---- Deleting tracks -----------------------------------------------------------------------------

    /// <summary>The last press was on a track's head: Delete is then for the track. A press anywhere else in the arrangement ends it.</summary>
    private bool _headPressed;

    private MenuItem DeleteItem(string key)
    {
        var item = Item("Delete", () => DeleteTracks(Dragged(key)));
        item.AttachedToVisualTree += (_, _) => item.Header = Dragged(key).Count is > 1 and var n ? $"Delete the {n} selected" : "Delete";
        item.InputGesture = new KeyGesture(Avalonia.Input.Key.Delete);
        return item;
    }

    /// <summary>Lanes and MIDI tracks deleted, groups taken apart (their tracks stay): one undo step.</summary>
    public void DeleteTracks(IReadOnlyCollection<string> keys)
    {
        if (_studio.Project is not { } p) return;
        var groups = AHS.Server.TrackGroups.Load(p).Where(g => keys.Contains(g.Key)).ToList();
        var lanes = p.Instruments.Where(l => keys.Contains(l, StringComparer.OrdinalIgnoreCase)).ToList();
        var midi = _studio.Midi.Tracks.Where(t => keys.Contains(Midi.MidiStore.LaneOf(t.Id), StringComparer.OrdinalIgnoreCase)).ToList();
        if (groups.Count + lanes.Count + midi.Count == 0) return;
        var gone = lanes.Select(_studio.NameOf).Concat(midi.Select(t => t.Name)).ToList();
        _headPressed = false;
        // The deleted tracks leave their groups in the same step; a group with none left goes, with its devices.
        var deleted = lanes.Concat(midi.Select(t => t.Lane)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var old = AHS.Server.TrackGroups.Load(p);
        var left = AHS.Server.TrackGroups.Without(old.Where(g => groups.All(x => x.Id != g.Id)), _studio.TrackOrder().Where(t => !deleted.Contains(t)).ToHashSet(StringComparer.OrdinalIgnoreCase));
        _studio.KeepSettingsOf([.. deleted, .. old.Select(g => g.Key).Except(left.Select(g => g.Key))]);
        _studio.History.Join(() =>
        {
            if (left.Sum(g => g.Members.Count) != old.Sum(g => g.Members.Count)) AHS.Server.TrackGroups.Save(p, left);
            foreach (string lane in lanes) p.RemoveInstrument(lane);
            foreach (var track in midi) _studio.Midi.Remove(track.Id);
        });
        Editing.SelectedLane = gone.Count == 0 ? groups[0].Members[0] : null;
        _studio.Changed();
        OnEditingChanged();
        Rebuild();
        Say(string.Join(" ", new[]
        {
            gone.Count == 0 ? "" : $"{(gone.Count > 3 ? $"{gone.Count} tracks" : string.Join(", ", gone))} deleted (Ctrl+Z undoes it).",
            groups.Count == 0 ? "" : $"{string.Join(", ", groups.Select(g => g.Name))} ungrouped.",
        }.Where(s => s.Length > 0)));
    }

    private async Task PickSample(string lane)
    {
        if (await SamplePicking.Ask(this, _studio, lane) is { } path) Run(p => p.SetLaneSamples(lane, [path]));
    }

    // ---- View --------------------------------------------------------------------------------

    private static readonly Cursor UpDown = new(StandardCursorType.SizeNorthSouth), Carried = new(StandardCursorType.DragMove), Pointing = new(StandardCursorType.Hand);

    private void OnViewChanged() => Redraw();

    /// <summary>
    /// The tracks left silent, for the rows to draw: worked out again once the project, its tracks, its groups or the switches changed.
    /// The groups' file is looked at only then.
    /// </summary>
    private IReadOnlySet<string> Silent()
    {
        var now = (_studio.Project, _studio.Version, _studio.Midi.Version, _studio.Project is { } p ? AHS.Core.IO.AtomicFile.Version(AHS.Server.TrackGroups.PathOf(p)) : 0, Editing.Muted.Count, Editing.Soloed.Count);
        if (_silent is null || now != _silentAt) (_silentAt, _silent) = (now, Editing.Silenced().ToHashSet(StringComparer.OrdinalIgnoreCase));
        return _silent;
    }
    private HashSet<string>? _silent;
    private (ProjectSession?, int, int, long, int, int) _silentAt;

    private void OnEditingChanged()
    {
        if (_closed) return;
        if (_studio.Project is not null && _heightsFor is not null) SaveHeightsSoon();
        _studio.Loop = Editing.LoopOn && Editing.Loop is { } l ? [l.Start, l.End] : null;
        var silenced = Editing.Silenced();
        _studio.Silenced = silenced;
        _silent = null;
        _studio.Mutes = Editing.Mutes();
        _studio.ApplyMix();
        Redraw();
    }

    public void Redraw()
    {
        _ruler.InvalidateVisual();
        _overview.InvalidateVisual();
        foreach (var child in _tracks.Children.Concat(_pinnedTracks.Children))
            if (child is Border { Child: { } track }) Repaint(track);
        _playhead.InvalidateVisual();
    }

    /// <summary>A track and what lies over it (its curve) drawn again.</summary>
    private static void Repaint(Control layer)
    {
        layer.InvalidateVisual();
        if (layer is Panel panel) foreach (var child in panel.Children) Repaint(child);
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (!e.IsIn(this)) return;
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

    /// <summary>Puts the start point at a time; while playing, plays on from there.</summary>
    public void SeekTo(double t)
    {
        t = Math.Clamp(t, 0, _view.Duration);
        _setCursor(t);
        if (_studio.PlayingOrStarting) _studio.Play(t);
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
                Item($"Split at bar {bar}", bar > section.FirstBar && bar <= section.LastBar, () =>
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
                Item($"Start at bar {bar}", index > 0 && bar > entries[index - 1].FirstBar && bar <= section.LastBar && bar != section.FirstBar, () =>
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
    /// Ctrl+U (Live's Quantize): the hits in the time selection onto the grid, on the selection's lanes (not the MIDI tracks);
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
            Say($"Quantised {moved} note{(moved == 1 ? "" : "s")} in {clip.Name ?? "the clip"}.");
            return;
        }
        var lanes = Editing.Selection is null
            ? (Editing.SelectedLane is { } one && p.Instruments.Contains(one, StringComparer.OrdinalIgnoreCase) ? [one] : [])
            : Editing.HitLanes;
        if (lanes.Count == 0) { Say("Select time or a lane to quantise."); return; }
        var span = Editing.Selection ?? new Span(0, _view.Duration + 1);
        int division = Editing.Division(p.Grid);
        if (division < 1) { Say("Snap is off (Ctrl+4)."); return; }
        try
        {
            int moved = p.QuantiseHits(lanes, span.Start, span.End, division);
            _studio.Changed();
            Say($"Quantised {moved} hit{(moved == 1 ? "" : "s")}.");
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
        // Where it is heard now, less the tap offset in Settings (the key's and your own delay, in which a slower song gets less far).
        double t = Math.Max(0, PlayheadTime() - _studio.RecordOffsetMs / 1000 * _studio.Speed);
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
            Say($"Recorded {added} hit{(added == 1 ? "" : "s")} on {string.Join(", ", take.Keys.Select(_studio.NameOf))} (Ctrl+U quantises).");
        }
        catch (ArgumentException e) { _studio.Say(e.Message); }
        Redraw();
    }

    // ---- Stem waveforms ----------------------------------------------------------------------

    /// <summary>The stem waveforms behind the lanes on or off: G, or the transport's Waveform switch; kept with the project.</summary>
    public void SetWaveformsShown(bool shown)
    {
        Editing.Overlay!.Shown = shown;
        Say(shown ? "Stem waveforms on." : "Stem waveforms off.");
        WaveformsToggled?.Invoke(shown);
        SaveHeightsSoon();
        Redraw();
    }

    public event Action<bool>? WaveformsToggled;

    /// <summary>Recording started or stopped (the transport's Rec lights up).</summary>
    public event Action<bool>? RecordingChanged;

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
    private static int BarAt(AHS.Server.ProjectSession p, double time)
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

    // ---- Track keys: S, C, U, 0 ----------------------------------------------------------------

    /// <summary>The selected tracks a key works on; none of the kind says so. Switched together, to what the first of them is not.</summary>
    private List<string> Selected(Func<string, bool> can, string none)
    {
        var tracks = Editing.SelectedTracks.ToList();
        var able = tracks.Where(can).ToList();
        if (able.Count == 0) Say(tracks.Count == 0 && Editing.SelectedLane != MainTrack.Id ? "Select a track first." : none);
        return able;
    }

    private static bool IsGroup(string key) => key.StartsWith("group:", StringComparison.Ordinal);

    private static void Switch(HashSet<string> set, List<string> tracks)
    {
        if (set.Contains(tracks[0])) set.ExceptWith(tracks); else set.UnionWith(tracks);
    }

    private void SoloSelected()
    {
        if (Selected(k => k != MainTrack.Id, "Main has no solo.") is not { Count: > 0 } tracks) return;
        Switch(Editing.Soloed, tracks);
        OnEditingChanged();
        Rebuild();
    }

    private void MuteSelected()
    {
        if (Selected(k => k != MainTrack.Id, "Main can't be muted.") is not { Count: > 0 } tracks) return;
        bool Muted(string k) => Midi.MidiStore.TrackOf(k) is { } id ? _studio.Midi.Track(id)?.Muted == true : Editing.Muted.Contains(k);
        bool mute = !Muted(tracks[0]);
        foreach (string k in tracks.Where(k => Muted(k) != mute))
            if (Midi.MidiStore.TrackOf(k) is { } id) _studio.Midi.Mute(id);
            else Editing.Toggle(Editing.Muted, k);
        Rebuild();
    }

    private void ArmSelected()
    {
        if (Selected(k => k != MainTrack.Id && !IsGroup(k) && Midi.MidiStore.TrackOf(k) is null, "Only Sample lanes can be armed.") is not { Count: > 0 } lanes) return;
        Switch(Editing.Armed, lanes);
        ArmChanged();
    }

    private void ArmChanged()
    {
        _studio.Recording = Editing.AnyArmed;
        SaveHeightsSoon();
        Rebuild();
    }

    private void FoldSelected()
    {
        if (Selected(k => k != MainTrack.Id, "Main does not fold.") is not { Count: > 0 } tracks || _studio.Project is not { } p) return;
        var groups = AHS.Server.TrackGroups.Load(p);
        bool IsFolded(string k) => IsGroup(k) ? groups.FirstOrDefault(g => g.Key == k)?.Folded == true : Folded(k);
        bool fold = !IsFolded(tracks[0]);
        if (tracks.Any(k => IsGroup(k) && IsFolded(k) != fold))
        {
            AHS.Server.TrackGroups.Save(p, [.. groups.Select(g => tracks.Contains(g.Key) ? g with { Folded = fold } : g)]);
            _studio.Changed();
            OnEditingChanged();
        }
        foreach (string k in tracks.Where(k => !IsGroup(k) && Folded(k) != fold)) ToggleFold(k);
        Rebuild();
    }

    private void ToggleAutomation(string lane)
    {
        if (!Editing.AutomationShown.Remove(lane)) Editing.AutomationShown.Add(lane);
        SaveHeightsSoon();
        Rebuild();
    }

    // ---- Keys ----------------------------------------------------------------------------------

    /// <summary>The arrangement's keys (Live's where it has them). Returns false for a key it does not use.</summary>
    public bool Key(KeyEventArgs e)
    {
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control), shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        // Automation points selected: the editing keys are for them, never for what else is selected.
        if (Editing.PickedPoints is { } picked && _curves.GetValueOrDefault(picked.Lane) is { } points && PointsKey(points, e.Key, ctrl) is { } done) { Say(done); return true; }
        // The last thing copied was automation: that is what is pasted.
        if (ctrl && e.Key == Avalonia.Input.Key.V && CopiedLast.IsAutomation) { Say(PasteAutomation(Editing.SelectedLane)); return true; }
        // A MIDI track selected: its selected clips take the editing keys.
        if (Editing.Selection is null && !(ctrl && e.Key == Avalonia.Input.Key.V && CopiedLast.IsSection) && Midi.MidiLane.Key(_studio.Midi, Editing, e, _cursor()) is { } said) { Say(said); return true; }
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
            // Live's track keys, on every selected track.
            case Avalonia.Input.Key.S when e.KeyModifiers == KeyModifiers.None: SoloSelected(); return true;
            case Avalonia.Input.Key.C when e.KeyModifiers == KeyModifiers.None: ArmSelected(); return true;
            case Avalonia.Input.Key.U when e.KeyModifiers == KeyModifiers.None: FoldSelected(); return true;
            case Avalonia.Input.Key.D0 or Avalonia.Input.Key.NumPad0 when e.KeyModifiers == KeyModifiers.None: MuteSelected(); return true;
            case Avalonia.Input.Key.W when !ctrl: _view.Fit(); return true;
            case Avalonia.Input.Key.H when !ctrl: FitHeights(); return true;
            case Avalonia.Input.Key.F when !ctrl: _view.Follow = !_view.Follow; Say($"Follow {(_view.Follow ? "on" : "off")}"); return true;
            // Nothing selected on a track that shows a curve: the whole curve.
            case Avalonia.Input.Key.C when ctrl && Editing.Selection is null && ShownCurve() is { } whole: Say(whole.CopyCurve()); return true;
            case Avalonia.Input.Key.X when ctrl && Editing.Selection is null && ShownCurve() is not null: Say("Select automation points first: Ctrl+drag over them."); return true;
            case Avalonia.Input.Key.C when ctrl: Say(Editing.Copy()); return true;
            case Avalonia.Input.Key.X when ctrl: Say(Editing.Cut()); return true;
            case Avalonia.Input.Key.V when ctrl: Say(Editing.Paste(_cursor())); return true;
            case Avalonia.Input.Key.D when ctrl:
                Say(Editing.Duplicate());
                if (Editing.Selection is null) Rebuild();
                return true;
            case Avalonia.Input.Key.A when ctrl: Editing.SelectAll(); return true;
            case Avalonia.Input.Key.Delete or Avalonia.Input.Key.Back:
                if (_headPressed && Editing.Selection is null && Editing.HitsToCheck.Count == 0) DeleteTracks(Editing.SelectedTracks);
                else Say(Editing.Delete());
                return true;
            case Avalonia.Input.Key.G when ctrl && shift: UngroupSelected(); return true;
            case Avalonia.Input.Key.G when ctrl: GroupSelected(); return true;
            case Avalonia.Input.Key.G when !ctrl:
                SetWaveformsShown(!Editing.Overlay!.Shown);
                return true;
            case Avalonia.Input.Key.Escape: Editing.Select(null, null); Editing.PickedPoints = null; _studio.Midi.PickOne(); return true;
            case Avalonia.Input.Key.L when ctrl && shift: Editing.SelectLoop(); return true;
            case Avalonia.Input.Key.L when ctrl: Editing.LoopSelection(_cursor()); return true;
            case Avalonia.Input.Key.D1 or Avalonia.Input.Key.D2 or Avalonia.Input.Key.D3 or Avalonia.Input.Key.D4 or Avalonia.Input.Key.D5 when ctrl:
                Say(Editing.GridKey(e.Key - Avalonia.Input.Key.D0));
                return true;
            case Avalonia.Input.Key.A when !ctrl:
            {
                // The focused lane's automation row (as Live's A shows the selected track's).
                string? focused = Editing.SelectedLane;
                if (focused is null || !TakesAutomation(focused))
                {
                    Say("Select a track first.");
                    return true;
                }
                ToggleAutomation(focused);
                return true;
            }
            case Avalonia.Input.Key.B when !ctrl:
                Editing.DrawMode = !Editing.DrawMode;
                Say($"Draw mode {(Editing.DrawMode ? "on: click a lane to add or delete a hit, drag to fill the grid" : "off")}");
                return true;
            case Avalonia.Input.Key.T when ctrl && shift:
            {
                var added = _studio.Midi.Add();
                Editing.SelectedLane = Midi.MidiStore.LaneOf(added.Id);
                Rebuild();
                return true;
            }
            case Avalonia.Input.Key.T when ctrl: _studio.Start(NewLane); return true;
            case Avalonia.Input.Key.E when ctrl: SplitSection(); return true;
            case Avalonia.Input.Key.U when ctrl: Quantise(); return true;
            case Avalonia.Input.Key.R when ctrl && !shift:
                if (Editing.SelectedLane is { } named) _studio.Start(() => Rename(named));
                return true;
            case Avalonia.Input.Key.Z when !ctrl: ZoomToSelection(); return true;
            case Avalonia.Input.Key.X when !ctrl:
                if (_zoomBefore is { } before) { _view.Set(before.Start, before.PxPerSec); _zoomBefore = null; }
                return true;
        }
        return false;
    }

    /// <summary>What an editing key does with the selected automation points; null: it is another key, or none of them is on the curve that shows.</summary>
    private static string? PointsKey(AutomationTrack points, Avalonia.Input.Key key, bool ctrl) => key switch
    {
        Avalonia.Input.Key.Delete or Avalonia.Input.Key.Back => points.DeletePicked() is > 0 and var gone ? $"Deleted {gone} automation point{(gone == 1 ? "" : "s")}." : null,
        Avalonia.Input.Key.C when ctrl => points.CopyPicked(),
        Avalonia.Input.Key.X when ctrl => points.CutPicked(),
        Avalonia.Input.Key.D when ctrl => points.DuplicatePicked(),
        _ => null,
    };

    /// <summary>The curve the selected track shows.</summary>
    private AutomationTrack? ShownCurve() => Editing.SelectedLane is { } lane && _curves.GetValueOrDefault(lane) is { } curve && TargetOf(lane).Shows ? curve : null;

    /// <summary>Ctrl+T: pick the new lane's sound type (or another sound, by name).</summary>
    private async Task NewLane()
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || _studio.Project is null) return;
        var choice = await NewLaneDialog.Ask(owner, _studio.Project);
        if (choice is not { } c) return;
        Run(p => Editing.SelectedLane = c.Type == "perc" ? p.AddInstrument("perc", c.Name) : p.AddInstrument(c.Type));
    }

    // ---- Playhead ----------------------------------------------------------------------------

    internal double PlayheadTime()
    {
        if (!_clock.Playing) return _cursor();
        double t = _clock.Position + Stopwatch.GetElapsedTime(_clock.At).TotalSeconds * _studio.Speed;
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
        _clock = (s.Position, s.At, s.Playing);          // not from now: a busy window hears of it late, and a tap would land early
        if (s.Playing && !_animating) Animate();
        if (was && !s.Playing) { _playhead.InvalidateVisual(); CommitTake(); }
    }

    /// <summary>While playing: every display frame moves the playhead (and turns the page with Follow on).</summary>
    private long _lastFrame;

    /// <summary>Every display frame while playing (or while a meter still falls): the playhead, the page, the meters.</summary>
    private void Animate()
    {
        // Not in the window: no frame comes. The first is asked for as it gets there (OnAttachedToVisualTree).
        if (TopLevel.GetTopLevel(this) is not { } window) return;
        _animating = true;
        window.RequestAnimationFrame(_ =>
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

    /// <summary>It may have heard that the song plays before it was in the window.</summary>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!_animating && (_clock.Playing || _meters.Values.Any(m => !m.Quiet))) Animate();
    }

    /// <summary>For the bench: animate as if playing from <paramref name="from"/> (no sound), for scroll and zoom numbers.</summary>
    public void SimulatePlay(double from, bool on)
    {
        _simulated = on;
        _clock = (from, Stopwatch.GetTimestamp(), on);
        if (on && !_animating) Animate();
    }
}
