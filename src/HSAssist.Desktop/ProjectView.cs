using Avalonia.Controls;

namespace HSAssist.Desktop;

/// <summary>
/// The open project in Live's fixed layout: the browser on the left, the arrangement (timeline) in the
/// middle, the detail view (clip or devices of the selected lane) below it, with splitters between them.
/// </summary>
public sealed class ProjectView : Grid, IDisposable
{
    /// <summary>
    /// The least the open project's layout is given (in the window's own pixels, before the UI size): the
    /// browser, the divide, and the arrangement (a lane head and room for its track) across; the
    /// arrangement and the detail view down.
    /// </summary>
    public const double BrowserMinimum = 200, ArrangementMinimumWidth = 400, ArrangementMinimumHeight = 270, DetailMinimum = 130, DetailDefault = 230, DetailTall = 320;
    public const double MinimumWidth = 270 + 4 + ArrangementMinimumWidth;
    public const double MinimumHeight = ArrangementMinimumHeight + 4 + DetailDefault;

    /// <summary>Puts the start point at a time and shows it.</summary>
    public void GoTo(double time)
    {
        Timeline.View.Reveal(time);
        Timeline.SeekTo(time);
        Timeline.Redraw();
    }

    public ProjectView(Studio studio, Func<double> cursor, Action<double> setCursor)
    {
        ColumnDefinitions = new ColumnDefinitions("270,4,*");
        RowDefinitions = new RowDefinitions("*,4,230");
        ColumnDefinitions[0].MinWidth = BrowserMinimum;
        ColumnDefinitions[2].MinWidth = ArrangementMinimumWidth;
        RowDefinitions[0].MinHeight = ArrangementMinimumHeight;
        RowDefinitions[2].MinHeight = DetailMinimum;

        Timeline = new Timeline.TimelinePanel(studio, cursor, setCursor);
        Browser = new BrowserPanel(studio, () => Timeline.Editing.SelectedLane, Refresh);      // the arrangement and the detail view (a device added shows at once)
        SetColumn(Browser, 0);
        SetRowSpan(Browser, 3);
        Children.Add(Browser);
        Children.Add(Splitter(column: 1, row: 0, rowSpan: 3));

        Follower = new TimingFollower(studio, Timeline.Editing, Refresh);
        TimingBar = new TimingBar(Follower, hit => { Timeline.View.Reveal(hit.Time); Timeline.Redraw(); });
        var middle = new DockPanel();
        DockPanel.SetDock(TimingBar, Dock.Top);
        middle.Children.Add(TimingBar);
        middle.Children.Add(Timeline);
        var arrangement = new Border { Background = Look.BgBrush, Child = middle, ClipToBounds = true };
        SetColumn(arrangement, 2);
        Children.Add(arrangement);
        var split = Splitter(column: 2, row: 1);
        split.ResizeDirection = GridResizeDirection.Rows;
        Children.Add(split);

        (_split, _splitRow, _detailRow) = (split, RowDefinitions[1], RowDefinitions[2]);
        _browserColumn = ColumnDefinitions[0];
        Detail = new DetailPanel(studio, () => Timeline) { Follower = Follower };
        // The Timing view says whether the map still is the project's: it follows what is found out.
        Follower.Changed += () => { if (Detail.ShowingTiming) Detail.Refresh(); };
        SetColumn(Detail, 2);
        SetRow(Detail, 2);
        Children.Add(Detail);
        Timeline.Editing.LaneSelected += () => { Detail.Refresh(); Browser.UpdateHint(); };
        // Another MIDI clip of the same track clicked: the piano roll opens that clip (it kept the first).
        _studio = studio;
        studio.Midi.SelectionChanged += OnClipSelected;
        studio.DeviceAdded += OnDeviceAdded;
        // As the project was left; a new one starts with the detail view closed.
        Detail.View = Timeline.DetailState.View;
        SetDetailOpen(Timeline.DetailState.Open);
        Detail.Asked += () => { SetDetailOpen(true); KeepDetail(); };
        Timeline.Editing.DetailAsked += device => { if (device is { } d) Detail.Show(d); else if (!Detail.IsVisible) Detail.Show(Detail.ShowingDevice); };
        split.DragCompleted += (_, _) => { if (Detail.IsVisible) Timeline.DetailState = Timeline.DetailState with { Height = _detailRow.Height.Value }; };
        Detail.Refresh();
        // A window made lower takes from the detail view once the arrangement is at its least: its foot (the velocities) must not run out of the window.
        SizeChanged += (_, e) => _detailRow.MaxHeight = Math.Max(DetailMinimum, e.NewSize.Height - ArrangementMinimumHeight - 4);
        // Opened before the window's height was known: its height comes now.
        void Sized(object? sender, SizeChangedEventArgs e)
        {
            if (e.NewSize.Height <= 0) return;
            SizeChanged -= Sized;
            if (Detail.IsVisible) SetDetailOpen(true);
        }
        SizeChanged += Sized;
        Follower.Look();
    }

    /// <summary>The detail view open or closed: closed, the arrangement has all of the height.</summary>
    private void SetDetailOpen(bool open)
    {
        _detailRow.MinHeight = open ? DetailMinimum : 0;
        // As it was dragged; else by the window: in a tall one the piano roll shows twice the notes, and the arrangement keeps most of it.
        if (!open) _detailRow.Height = new GridLength(0);
        else if (_detailRow.Height.Value <= 0 || !Detail.IsVisible || !_sized)
            _detailRow.Height = new GridLength(Math.Max(DetailMinimum, Timeline.DetailState.Height ?? (Bounds.Height >= 780 ? DetailTall : DetailDefault)));
        _sized = Bounds.Height > 0;
        _splitRow.Height = new GridLength(open ? 4 : 0);
        _split.IsVisible = open;
        Detail.IsVisible = open;
    }

    private bool _sized;

    /// <summary>Whether the detail view is open and what it shows, kept with the project.</summary>
    private void KeepDetail() => Timeline.DetailState = Timeline.DetailState with { Open = Detail.IsVisible, View = Detail.View };

    private readonly Studio _studio;
    private void OnClipSelected() { if (VisualRoot is not null) Detail.Refresh(); }

    /// <summary>A plug-in added from the browser: the devices of its track, unless another track was picked meanwhile.</summary>
    private void OnDeviceAdded(string lane)
    {
        if (string.Equals(Timeline.Editing.SelectedLane, lane, StringComparison.OrdinalIgnoreCase)) Detail.Show(device: true);
    }

    public void Dispose()
    {
        _studio.Midi.SelectionChanged -= OnClipSelected;
        _studio.DeviceAdded -= OnDeviceAdded;
        Follower.Stop();
        Timeline.Dispose();
    }

    public Timeline.TimelinePanel Timeline { get; }
    public BrowserPanel Browser { get; }
    public DetailPanel Detail { get; }
    public TimingFollower Follower { get; }
    public TimingBar TimingBar { get; }

    private readonly RowDefinition _splitRow, _detailRow;
    private readonly GridSplitter _split;
    private readonly ColumnDefinition _browserColumn;
    private GridLength _browserWidth = new(270);

    /// <summary>Ctrl+Alt+B: the browser shown or hidden (its width is kept).</summary>
    public void ToggleBrowser()
    {
        bool shown = _browserColumn.Width.Value > 0;
        if (shown) _browserWidth = _browserColumn.Width;
        _browserColumn.MinWidth = shown ? 0 : BrowserMinimum;       // a hidden browser has no minimum
        _browserColumn.Width = shown ? new GridLength(0) : _browserWidth;
        Browser.IsVisible = !shown;
    }

    /// <summary>Ctrl+F: the browser (shown if it was hidden) with the cursor in its search box.</summary>
    public void Search()
    {
        if (!Browser.IsVisible) ToggleBrowser();
        Browser.FocusSearch();
    }

    /// <summary>The app menu's Timing: the project's timing in the detail view (shown if it was hidden).</summary>
    public void ShowTiming() => Detail.ShowTiming();

    /// <summary>The menu's Timing: shown, or (showing it already) the detail view hidden.</summary>
    public void ToggleTiming()
    {
        if (!Detail.IsVisible || !Detail.ShowingTiming) { ShowTiming(); return; }
        SetDetailOpen(false);
        KeepDetail();
        Detail.Refresh();
    }

    /// <summary>Ctrl+Alt+3 / Ctrl+Alt+4: the clip or device view; again (already showing it) hides the detail view.</summary>
    public void ToggleDetail(bool device)
    {
        if (!Detail.IsVisible || Detail.ShowingDevice != device || Detail.ShowingTiming) { Detail.Show(device); return; }
        SetDetailOpen(false);
        KeepDetail();
        Detail.Refresh();
    }

    private static GridSplitter Splitter(int column, int row, int rowSpan = 1)
    {
        var s = new GridSplitter { Background = Look.LineBrush };
        SetColumn(s, column);
        SetRow(s, row);
        SetRowSpan(s, rowSpan);
        return s;
    }

    /// <summary>After an edit, undo or redo.</summary>
    public void Refresh()
    {
        if (_studio.Project is { } p)
        {
            var there = p.Instruments.Concat(_studio.Midi.Tracks.Select(t => t.Lane)).Concat(HSAssist.Server.TrackGroups.Load(p).Select(g => g.Key)).Append(HSAssist.Server.Playback.MainTrack.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Timeline.Editing.KeepSelected(there.Contains);
        }
        Timeline.Rebuild();
        Detail.Refresh();
        Browser.UpdateHintOnly();
    }

    /// <summary>Keys for the views around the arrangement: Q uses the browser's sample, Tab switches the detail view.</summary>
    public bool Key(Avalonia.Input.KeyEventArgs e)
    {
        bool ctrl = e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Control);
        bool alt = e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Alt);
        if (ctrl && alt && e.Key == Avalonia.Input.Key.B) { ToggleBrowser(); return true; }
        if (ctrl && alt && e.Key is Avalonia.Input.Key.D3 or Avalonia.Input.Key.D4) { ToggleDetail(e.Key == Avalonia.Input.Key.D4); return true; }
        if (ctrl && !alt && e.Key == Avalonia.Input.Key.F) { Search(); return true; }
        if (e.Key == Avalonia.Input.Key.Q && !ctrl) { Browser.UseSelected(); return true; }
        if (e.Key == Avalonia.Input.Key.Tab && !ctrl) { Detail.Toggle(); return true; }
        return Timeline.Key(e);
    }
}
