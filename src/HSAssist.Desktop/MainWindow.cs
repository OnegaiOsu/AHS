using Avalonia.VisualTree;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using HSAssist.Server;
using HSAssist.Server.Playback;

namespace HSAssist.Desktop;

/// <summary>
/// The window: the transport bar on top, the status bar at the bottom, and in between the open
/// screen, the opening progress or the project (Live's fixed layout: browser left, arrangement in the
/// middle, detail view below).
/// </summary>
public sealed class MainWindow : Window
{
    private readonly Studio _studio;
    private readonly TransportBar _transport;
    private readonly StatusBar _status;
    private readonly ContentControl _content = new();
    /// <summary>Where Play starts: where playback last stopped (Home: the song's start).</summary>
    private double _cursor;

    public MainWindow(Studio studio)
    {
        _studio = studio;
        Title = "AHS";
        Width = 1500;
        Height = 900;
        MinWidth = 900;       // until the bar is measured: then UpdateMinimums sets the real ones
        MinHeight = 560;
        Background = Look.BgBrush;
        FontFamily = Look.Ui;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        // No separate title strip: the transport bar is the title bar, with the window's own buttons at its right.
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = TransportBar.BarHeight;
        // The menu sits where a title would: the drawn title bar shows only the three buttons.
        Avalonia.Controls.Chrome.WindowDrawnDecorations.SetTitleBarDecorations(this,
            Avalonia.Controls.Chrome.TitleBarDecorations.MinimizeButton | Avalonia.Controls.Chrome.TitleBarDecorations.MaximizeButton | Avalonia.Controls.Chrome.TitleBarDecorations.CloseButton);

        _transport = new TransportBar(studio, () => _cursor, OpenSettings, () => _content.Content as ProjectView, Menu(), () => _ = ExportOsu(), ToStart);
        _status = new StatusBar();
        _transport.Undone += () => (_content.Content as ProjectView)?.Refresh();
        _transport.MinimumChanged += UpdateMinimums;
        var root = new DockPanel();
        DockPanel.SetDock(_transport, Dock.Top);
        DockPanel.SetDock(_status, Dock.Bottom);
        root.Children.Add(_transport);
        root.Children.Add(_status);
        root.Children.Add(_content);
        _scale = new LayoutTransformControl { Child = root };
        Content = _scale;
        Scale(AppSettings.Load().UiScale, save: false);

        studio.Message += (text, info, reveal) => _status.Say(text, info, reveal);
        studio.JobChanged += () => _status.ShowJob(studio.Job);
        studio.SlowChanged += () => _status.ShowSlow(studio.SlowPlugin is { } slow ? studio.SlowText(slow) : null, studio.SlowPlugin is { } at && HSAssist.Plugins.PluginSlow.Loads(at.Step));
        _status.StopClicked += studio.StopSlow;
        // Not under a hand that drags something: the rows are built anew.
        studio.DevicesChanged += () => { if (_pressed) _devicesChanged = true; else (_content.Content as ProjectView)?.Refresh(); };
        AddHandler(PointerPressedEvent, (_, _) => _pressed = true, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, (_, _) =>
        {
            _pressed = false;
            if (_devicesChanged) Dispatcher.UIThread.Post(() => { _devicesChanged = false; (_content.Content as ProjectView)?.Refresh(); });
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        _status.CancelClicked += studio.CancelJob;
        studio.Updates.Changed += () => _status.ShowUpdate(studio.Updates.Update, studio.Updates.State);
        _status.UpdateClicked += () => ShowSettings("Updates");
        studio.Downloads.Changed += () => _status.ShowDownload(studio.Downloads);
        _status.DownloadClicked += () => ShowSettings("Components");
        studio.StatusChanged += s =>
        {
            if (!s.Playing && _wasPlaying)
            {
                var back = _studio.TakeComeBack();
                _cursor = back ?? s.Position;
                _studio.RestAt(_cursor);
                if (back is { } place && ProjectView is { Timeline.View: { Follow: true } view }) view.Reveal(place);
            }
            _wasPlaying = s.Playing;
            _transport.Show(s);
            _status.Show(s);
        };
        studio.Opened += job =>
        {
            if (job.Error is { } error) { ShowOpenScreen(); _status.Say($"Could not open the project: {error}"); return; }
            _cursor = 0;
            _studio.RestAt(0);
            ShowProject();
            CountBudget();
            if (_studio.Project is { Damaged: { Count: > 0 } damaged } p)
            {
                var (title, text) = ProjectFormat.About(damaged);
                _ = Notice.Show(this, title, text, damaged.Select(d => d.Copy).FirstOrDefault(c => c is not null) ?? p.OutDir);
            }
        };
        // An edit redraws (the tracks read the project as they draw); undo and redo rebuild, as lanes may come and go.
        studio.ProjectChanged += () => { if (_content.Content is ProjectView view) view.Timeline.Redraw(); _transport.Refresh(); CountBudget(); };
        _status.ExportClicked += () => _ = ExportOsu();
        _budgetTimer.Tick += (_, _) =>
        {
            _budgetTimer.Stop();
            if (_studio.Project is not { } p) { _status.ShowBudget(null); return; }
            var mutes = _studio.Mutes;
            _ = Task.Run(() =>
            {
                try { var b = AutomationEndpoints.BudgetOf(p, mutes); Dispatcher.UIThread.Post(() => { if (_studio.Project == p) _status.ShowBudget(b); }); }
                catch (Exception e) when (e is InvalidOperationException or IOException or ArgumentException) { App.Trace($"budget: {e.Message}"); }
            });
        };
        Opened += (_, _) =>
        {
            // Plug-in windows float over this window while it is in front.
            if (TryGetPlatformHandle() is { } handle) studio.Plugins.Owner = handle.Handle.ToInt64();
        };
        KeyDown += OnKey;
        // Space is play/stop only: caught before a focused button, toggle or list would take it
        // (a clicked Loop or Follow kept the keyboard focus and Space toggled it). Text fields keep it.
        AddHandler(KeyDownEvent, OnSpaceDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnSpaceUp, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Deactivated += (_, _) => _spaceDown = false;      // the release goes to another window
        Activated += (_, _) => ProjectView?.Follower.Look();      // back from osu!, where the timing may have been changed
        Loaded += (_, _) => GuardCaptionButtons();
        PropertyChanged += (_, e) => { if (e.Property == WindowStateProperty) Dispatcher.UIThread.Post(GuardCaptionButtons, DispatcherPriority.Loaded); };
        ShowOpenScreen();
    }

    private bool _spaceDown;
    /// <summary>A mouse button is down, and the devices have changed since.</summary>
    private bool _pressed, _devicesChanged;

    private void OnSpaceDown(object? sender, KeyEventArgs e)
    {
        // While recording, an armed lane's record key records first, whatever has the focus.
        // (A field in an open list or menu has the focus of its own window: the key's source tells.)
        bool typing = e.Source is TextBox || FocusManager?.GetFocusedElement() is TextBox;
        if (!typing && _content.Content is ProjectView rv && rv.Timeline.TryRecord(e)) { e.Handled = true; return; }
        // Tab switches the detail view: caught here too, as the window's own Tab (the next control) would take it first.
        if (!typing && IsViewTab(e) && _content.Content is ProjectView tabbed) { tabbed.Detail.Toggle(); e.Handled = true; return; }
        if (e.Key != Key.Space || e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Control) || _studio.Project is null) return;
        if (typing) return;
        e.Handled = true;
        if (_spaceDown) return;           // held down: once
        _spaceDown = true;
        _studio.PlayStop(_cursor, comeBack: e.KeyModifiers == KeyModifiers.Control);
    }

    /// <summary>A plain Tab outside menus and open lists (Shift+Tab still steps back through the controls).</summary>
    internal static bool IsViewTab(KeyEventArgs e)
    {
        if (e.Key != Key.Tab || e.KeyModifiers != KeyModifiers.None) return false;
        var from = e.Source as Avalonia.LogicalTree.ILogical;
        return Avalonia.LogicalTree.LogicalExtensions.FindLogicalAncestorOfType<MenuItem>(from!, includeSelf: true) is null
            && Avalonia.LogicalTree.LogicalExtensions.FindLogicalAncestorOfType<ComboBox>(from!, includeSelf: true) is not { IsDropDownOpen: true };
    }

    /// <summary>The key's release goes the way its press went: a button that never saw the press must not see the release, and one that did must.</summary>
    private void OnSpaceUp(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || !_spaceDown) return;
        _spaceDown = false;
        e.Handled = true;
    }

    private Avalonia.Input.InputElement? _guarded;

    /// <summary>
    /// The window's own minimise, maximise and close buttons are not inside the window but beside it, so its handler above
    /// never saw a Space pressed on them: once clicked they kept the keyboard, and Space maximised the window. They no
    /// longer take the focus, and what holds them handles Space too.
    /// </summary>
    private void GuardCaptionButtons()
    {
        if (this.GetVisualParent() is not Avalonia.Input.InputElement host) return;
        if (!ReferenceEquals(host, _guarded))
        {
            _guarded = host;
            host.AddHandler(KeyDownEvent, OnSpaceDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
            host.AddHandler(KeyUpEvent, OnSpaceUp, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        }
        foreach (var beside in host.GetVisualChildren().Where(c => !ReferenceEquals(c, this)))
            foreach (var button in beside.GetSelfAndVisualDescendants().OfType<Button>())
            {
                button.Focusable = false;
                button.IsTabStop = false;
            }
    }

    private bool _wasPlaying;
    private readonly DispatcherTimer _budgetTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };

    /// <summary>The status bar's export count, a moment after the last edit (counted off the UI thread).</summary>
    private void CountBudget() { _budgetTimer.Stop(); _budgetTimer.Start(); }

    /// <summary>Undo or redo of the project's last edit, whatever it was (hits, MIDI, devices, automation, levels...).</summary>
    private void Step(bool undo)
    {
        var view = _content.Content as ProjectView;
        if (undo ? _studio.Undo() : _studio.Redo()) view?.Refresh();
    }

    internal TransportBar Transport => _transport;

    /// <summary>The open project's view, if one is showing.</summary>
    public ProjectView? ProjectView => _content.Content as ProjectView;

    private readonly LayoutTransformControl _scale;
    private double _uiScale = 1;

    /// <summary>
    /// The smallest the window can be: what the content needs (the transport bar with everything optional dropped,
    /// the browser, the arrangement and the detail view at their minimums) times the UI size, as the content is
    /// scaled inside the window; never more than the screen holds.
    /// </summary>
    internal void UpdateMinimums()
    {
        double width = Math.Max(_transport.MinimumWidth, ProjectView.MinimumWidth), height = ProjectView.MinimumHeight + TransportBar.BarHeight + StatusBar.BarHeight;
        var area = Screens.ScreenFromWindow(this)?.WorkingArea;
        double screen = Screens.ScreenFromWindow(this)?.Scaling ?? 1;
        double maxWidth = area is { } a ? a.Width / screen : double.PositiveInfinity, maxHeight = area is { } b ? b.Height / screen : double.PositiveInfinity;
        MinWidth = Math.Min(Math.Ceiling(width * _uiScale), maxWidth);
        MinHeight = Math.Min(Math.Ceiling(height * _uiScale), maxHeight);
    }
    private static readonly double[] Sizes = [0.67, 0.75, 0.8, 0.9, 1, 1.1, 1.25, 1.5, 1.75, 2];

    /// <summary>The UI size (Ctrl+= larger, Ctrl+- smaller, Ctrl+0 100 %), kept in the settings.</summary>
    internal void Scale(double size, bool save = true)
    {
        size = Math.Clamp(size, Sizes[0], Sizes[^1]);
        _scale.LayoutTransform = Math.Abs(size - 1) < 0.001 ? null : new ScaleTransform(size, size);
        _uiScale = size;
        UpdateMinimums();
        if (!save) return;
        (AppSettings.Load() with { UiScale = size }).Save();
        _status.Say($"UI size {size * 100:0} %", info: true);
    }

    private void StepScale(int dir)
    {
        double now = AppSettings.Load().UiScale;
        int i = Array.FindIndex(Sizes, s => s >= now - 0.001);
        if (i < 0) i = Sizes.Length - 1;
        bool exact = Math.Abs(Sizes[i] - now) < 0.001;
        Scale(Sizes[Math.Clamp(dir > 0 ? (exact ? i + 1 : i) : i - 1, 0, Sizes.Length - 1)]);
    }

    /// <summary>
    /// The menus, as Live's menu bar: File (projects, saving, exports, settings), Edit (undo, the
    /// clipboard, sections, quantise), Create (lanes and MIDI tracks), View (the views, follow, stem waveforms,
    /// zoom, UI size) and Help. An item with a key does what that key does, through the same handler.
    /// </summary>
    private MenuItem[] Menu()
    {
        bool Open() => _studio.Project is not null && _content.Content is ProjectView;
        MenuItem Item(string header, string? keys, Action action, Func<bool>? enabled = null)
        {
            var item = new MenuItem { Header = header, InputGesture = keys is null ? null : KeyGesture.Parse(keys) };
            item.Click += (_, _) => action();
            if (enabled is not null) item.AttachedToVisualTree += (_, _) => item.IsEnabled = enabled();
            return item;
        }
        // A switch: a check mark while it is on, looked up each time the menu opens.
        MenuItem On(MenuItem item, Func<ProjectView, bool> on)
        {
            item.ToggleType = MenuItemToggleType.CheckBox;
            item.AttachedToVisualTree += (_, _) => item.IsChecked = _content.Content is ProjectView view && on(view);
            return item;
        }
        bool Shows(ProjectView view, string what) => view.Detail.IsVisible && view.Detail.View == what;
        // An item that presses its key: the window's key handler does the rest (one place for each action).
        MenuItem KeyItem(string header, string keys, Func<bool>? enabled = null) =>
            Item(header, keys, () => Press(KeyGesture.Parse(keys)), enabled ?? Open);
        MenuItem Top(string header, params object[] items)
        {
            var top = new MenuItem { Header = header };
            foreach (var i in items) top.Items.Add(i is MenuItem m ? m : new Separator());
            return top;
        }
        const string Line = "-";
        return
        [
            Top("File",
                Item("Projects…", "Ctrl+O", ShowOpenScreen),
                Item("Import a song…", null, Import),
                Item("Import MIDI…", null, () => _ = ImportMidi(), Open),
                Line,
                Item("Save", "Ctrl+S", _studio.Save, Open),
                Item("Save as…", "Ctrl+Shift+S", () => _ = SaveAs(), Open),
                Item("Open project folder", null, OpenProjectFolder, Open),
                Line,
                Item("Export to osu!…", "Ctrl+Shift+R", () => _ = ExportOsu(), Open),
                Item("Export MIDI", null, ExportMidi, Open),
                Item("Export MP3 (what you hear)", null, ExportMp3, Open),
                Line,
                Item("Settings…", "Ctrl+OemComma", OpenSettings)),
            Top("Edit",
                Item("Undo", "Ctrl+Z", () => Step(undo: true), () => Open() && _studio.History.CanUndo),
                Item("Redo", "Ctrl+Y", () => Step(undo: false), () => Open() && _studio.History.CanRedo),
                Line,
                KeyItem("Cut", "Ctrl+X"),
                KeyItem("Copy", "Ctrl+C"),
                KeyItem("Paste", "Ctrl+V"),
                KeyItem("Duplicate", "Ctrl+D"),
                KeyItem("Delete", "Delete"),
                KeyItem("Select all", "Ctrl+A"),
                Line,
                KeyItem("Split section at the start point", "Ctrl+E"),
                KeyItem("Quantise", "Ctrl+U"),
                Line,
                KeyItem("Rename track…", "Ctrl+R"),
                KeyItem("Group tracks", "Ctrl+G"),
                KeyItem("Ungroup", "Ctrl+Shift+G"),
                Line,
                KeyItem("Loop selection", "Ctrl+L"),
                On(KeyItem("Draw mode", "B"), v => v.Timeline.Editing.DrawMode)),
            Top("Create",
                KeyItem("Sample lane…", "Ctrl+T"),
                KeyItem("MIDI track", "Ctrl+Shift+T")),
            Top("View",
                On(KeyItem("Browser", "Ctrl+Alt+B"), v => v.Browser.IsVisible),
                KeyItem("Search the browser", "Ctrl+F"),
                On(KeyItem("Clip view", "Ctrl+Alt+D3"), v => Shows(v, "clip")),
                On(KeyItem("Device view", "Ctrl+Alt+D4"), v => Shows(v, "device")),
                On(Item("Timing", null, () => (_content.Content as ProjectView)?.ToggleTiming(), Open), v => Shows(v, "timing")),
                Line,
                On(KeyItem("Automation", "A"), v => v.Timeline.Editing is { SelectedLane: { } lane } editing && editing.AutomationShown.Contains(lane)),
                On(KeyItem("Stem waveforms", "G"), v => v.Timeline.Editing.Overlay?.Shown != false),
                On(KeyItem("Follow", "F"), v => v.Timeline.View.Follow),
                Line,
                KeyItem("Zoom in", "OemPlus"),
                KeyItem("Zoom out", "OemMinus"),
                KeyItem("Song into the width", "W"),
                KeyItem("Tracks into the height", "H"),
                KeyItem("Zoom to selection", "Z"),
                Line,
                KeyItem("Larger UI", "Ctrl+OemPlus", () => true),
                KeyItem("Smaller UI", "Ctrl+OemMinus", () => true),
                KeyItem("UI at 100 %", "Ctrl+D0", () => true)),
            Top("Help",
                KeyItem("Keyboard shortcuts", "Shift+OemQuestion", () => true),
                Item("Check for updates…", null, () => { _ = _studio.Updates.CheckAsync(); ShowSettings("Updates"); }),
                Item("About AHS", null, () => ShowSettings("About"))),
        ];
    }

    /// <summary>A menu item's key, handled as if it had been pressed in the window.</summary>
    private void Press(KeyGesture gesture)
    {
        var e = new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = gesture.Key, KeyModifiers = gesture.KeyModifiers, Source = this };
        OnKey(this, e);
    }

    /// <summary>The open project's folder in Explorer.</summary>
    private void OpenProjectFolder()
    {
        if (_studio.Project is not { } p || !Directory.Exists(p.OutDir)) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{p.OutDir}\""))?.Dispose(); }
        catch (System.ComponentModel.Win32Exception e) { _status.Say(e.Message); }
    }

    private async Task SaveAs()
    {
        if (_studio.Project is not { } p) return;
        if (await Prompt.Ask(this, "Name of the copy (it opens as a new project)", $"{Path.GetFileName(p.OutDir)} copy") is not { Length: > 0 } name) return;
        try { ShowJob(_studio.SaveAs(name)); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException) { _status.Say(e.Message); }
    }

    private async Task ExportOsu()
    {
        if (_studio.Project is null) return;
        if (_studio.Status?.Playing == true) _studio.Stop();
        var export = new ExportDialog(_studio, ProjectView?.Follower);
        await export.Scaled(this).ShowDialog(this);
        if (export.GoTo is { } time) ProjectView?.GoTo(time);
        if (export.SelectTrack is { } track) ProjectView?.Timeline.SelectTrack(track);
    }

    /// <summary>A .mid onto the selected MIDI track; with none selected, onto a new one.</summary>
    private async Task ImportMidi()
    {
        if (ProjectView?.Timeline is not { } timeline) return;
        await Midi.MidiImportDialog.Run(this, _studio, Midi.MidiStore.TrackOf(timeline.Editing.SelectedLane), timeline.StartPoint(), timeline);
    }

    private void ExportMidi()
    {
        try { string file = _studio.ExportMidi(); _status.Say($"MIDI written: {Path.GetFileName(file)}", info: true, reveal: file); }
        catch (Exception e) when (e is InvalidOperationException or IOException) { _status.Say(e.Message); }
    }

    private async void ExportMp3()
    {
        if (_studio.Project is null) { _status.Say("No project is open."); return; }
        var mix = _studio.Mix();
        var done = await _studio.RunJob("Exporting the MP3", (progress, cancel) =>
        {
            void Report(double f) => progress.Report(f * 0.95);
            _studio.Engine.RenderProgress += Report;
            try { return ((string Path, double Limited)?)_studio.ExportMp3(mix, cancel); }
            finally { _studio.Engine.RenderProgress -= Report; }
        });
        if (done is { } r)
            _studio.Say($"MP3 written: {Path.GetFileName(r.Path)}{(r.Limited > 0 ? $" (limited {r.Limited:0.#} dB)" : "")}", info: true, reveal: r.Path);
    }

    private void ShowOpenScreen()
    {
        if (_studio.PlayingOrStarting) _studio.Stop();
        _status.Say("");      // what was said was about the project
        Show(new OpenScreen(_studio, OpenFolder, Import, () =>
        {
            // The open project was renamed or deleted, so it was closed.
            _transport.Refresh();
            CountBudget();
            Title = "AHS";
        }));
        _transport.Refresh();
    }

    /// <summary>What the window shows. The view before lets go of the studio: it stayed in memory with its whole song, and kept drawing.</summary>
    private void Show(Control view)
    {
        var before = _content.Content as IDisposable;
        _content.Content = view;
        before?.Dispose();
    }

    private void OpenFolder(string folder)
    {
        // A second Open while one is still opening (a double click, or a click during a long open) is told, not thrown.
        try { ShowJob(_studio.OpenProject(folder)); }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { _status.Say(e.Message); }
    }

    internal static readonly FilePickerFileType SongFiles = new("Audio") { Patterns = ["*.mp3", "*.ogg", "*.wav", "*.flac", "*.m4a", "*.aac"] };

    private async void Import()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import a song",
            AllowMultiple = false,
            FileTypeFilter = [SongFiles],
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
        try { ShowJob(_studio.ImportSong(path)); }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { _status.Say(e.Message); }
    }

    private void ShowJob(OpenJob job) => Show(new ProcessingView(job));

    private void ShowProject()
    {
        var view = new ProjectView(_studio, () => _cursor, t => { _cursor = t; _studio.MovedPlayhead(t); _transport.ShowCursor(t); });
        view.Timeline.WaveformsToggled += _ => _transport.Refresh();
        view.Timeline.RecordingChanged += _transport.ShowRecording;
        view.Timeline.Editing.Changed += _transport.ShowSwitches;
        view.Timeline.View.FollowChanged += _transport.ShowSwitches;
        Show(view);
        _transport.Refresh();
        Title = _studio.Project is { } p ? $"{AppState.DisplayName(p.OutDir, p.Refine.SourcePath ?? p.AudioPath)} - AHS" : "AHS";
    }

    /// <summary>The playhead to the song's start; playing goes on from there.</summary>
    private void ToStart()
    {
        _cursor = 0;
        _studio.MovedPlayhead(0);
        if (_studio.PlayingOrStarting) _studio.Play(0);
        _transport.ShowCursor(0);
        ProjectView?.Timeline.Redraw();
    }

    private void OpenSettings() => ShowSettings(null);

    /// <summary>Settings, at one of its pages when named.</summary>
    private async void ShowSettings(string? page)
    {
        var dialog = new SettingsDialog(_studio);
        if (page is not null) dialog.ShowPage(page);
        await dialog.Scaled(this).ShowDialog(this);
        _transport.Refresh();
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Source is TextBox) return;
        // While recording, an armed lane's record key records before any shortcut it also is.
        if (_content.Content is ProjectView recording && recording.Timeline.TryRecord(e)) { e.Handled = true; return; }
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control), shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        switch (e.Key)
        {
            case Key.Space when _studio.Project is not null:
                _studio.PlayStop(_cursor, comeBack: ctrl);
                break;
            case Key.Home when _studio.Project is not null: ToStart(); break;
            case Key.Z when ctrl && !shift: Step(undo: true); break;
            case Key.Y when ctrl:
            case Key.Z when ctrl && shift: Step(undo: false); break;
            case Key.S when ctrl && shift: _ = SaveAs(); break;
            case Key.S when ctrl: _studio.Save(); break;
            case Key.R when ctrl && shift: _ = ExportOsu(); break;
            case Key.OemQuestion when shift && !ctrl: _ = Shortcuts.Show(this); break;
            case Key.O when !ctrl && _studio.Project is not null: _transport.ToggleClick(); break;
            case Key.T when e.KeyModifiers == KeyModifiers.None && _studio.Project is not null: _studio.SwitchSpeed(); break;
            case Key.OemComma when ctrl: OpenSettings(); break;
            case Key.OemPlus or Key.Add when ctrl: StepScale(1); break;
            case Key.OemMinus or Key.Subtract when ctrl: StepScale(-1); break;
            case Key.D0 or Key.NumPad0 when ctrl: Scale(1); break;
            case Key.Escape when _studio.Project is not null && _studio.PlayingOrStarting && _content.Content is ProjectView { Timeline.Editing: { Selection: null, PickedPoints: null } }: _studio.Stop(); break;
            case Key.O when ctrl: ShowOpenScreen(); break;
            default:
                if (_content.Content is ProjectView view && view.Key(e)) break;
                return;
        }
        e.Handled = true;
    }
}

/// <summary>
/// The control bar, one 32 px row grouped as in Live: the menus, tempo and metronome on the left;
/// transport, position, loop and Follow in the middle; the waveform switch, the output, the global volume,
/// export and settings on the right. Undo and redo are in the menu and on Ctrl+Z / Ctrl+Y.
/// </summary>
public sealed class TransportBar : Border
{
    private readonly Studio _studio;
    private readonly Func<double> _cursor;
    private readonly Func<ProjectView?> _view;
    /// <summary>Every control in the bar is this tall (the design system's control size).</summary>
    public const double ControlHeight = 24;
    /// <summary>The bar's height, which is also the window's title bar height.</summary>
    public const double BarHeight = 32;
    /// <summary>Room kept at the bar's right for the window's minimise, maximise and close buttons.</summary>
    public const double CaptionButtons = 140;
    private readonly Button _play = new() { Content = Icons.Get("play", 14), Classes = { "primary" }, MinWidth = 36, Padding = new Thickness(8, 0) };
    private readonly TextBlock _position = new() { FontFamily = Look.Mono, FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _clock = new() { FontFamily = Look.Mono, FontSize = 12, Foreground = Look.MutedBrush, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _tempo = new() { FontFamily = Look.Mono, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _meter = new() { FontFamily = Look.Mono, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    /// <summary>How fast the song plays: lit while it is slowed down.</summary>
    private readonly Button _speed = new() { FontFamily = Look.Mono, FontSize = 12, Padding = new Thickness(6, 0), MinWidth = 50, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly Avalonia.Controls.Primitives.ToggleButton _loop = Tool("loop", "solid"), _follow = Tool("follow", on: true), _draw = Tool("draw"), _click = Tool("metronome"),
        _countIn = Tool("count-in"), _waves = Tool("waveform", on: true), _rec = Tool("record", "rec"), _recQuantise = Tool("quantise");

    /// <summary>An icon-only transport toggle (its tooltip is set where it is wired).</summary>
    private static Avalonia.Controls.Primitives.ToggleButton Tool(string icon, string? style = null, bool on = false)
    {
        var t = new Avalonia.Controls.Primitives.ToggleButton { Content = icon == "record" ? Icons.Get(icon, 12, Look.RecordBrush) : Icons.Get(icon, 14), IsChecked = on, Padding = new Thickness(6, 0) };
        if (style is not null) t.Classes.Add(style);
        return t;
    }
    /// <summary>The master volume (Main's volume box, kept with the project), as a lane's box.</summary>
    private readonly ContentControl _masterBox = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _masterLabel = Look.Dim("Global", 11), _bpmLabel = Look.Dim("BPM", 11);
    private readonly Button _export;
    private readonly Control _exportLabel;
    private readonly TransportLayout _layout = new();

    /// <summary>Live's Re-Enable Automation: lit while any automated control is overridden by hand.</summary>
    private readonly Button _reenable = new() { Content = "Re-enable", IsVisible = false };
    private readonly TextBlock _live = MakeLive();
    private static TextBlock MakeLive() { var t = Look.Dim(""); t.MinWidth = 150; t.MaxWidth = 280; t.TextTrimming = TextTrimming.CharacterEllipsis; return t; }
    /// <summary>After Undo or Redo from the buttons.</summary>
    public event Action? Undone;

    public TransportBar(Studio studio, Func<double> cursor, Action settings, Func<ProjectView?> view, MenuItem[] menus, Action exportOsu, Action toStartAction)
    {
        _studio = studio;
        _cursor = cursor;
        _view = view;
        Background = Look.SurfaceBrush;
        BorderBrush = Look.LineBrush;
        BorderThickness = new Thickness(0, 0, 0, 1);
        Height = BarHeight;
        Padding = new Thickness(8, 0, CaptionButtons, 0);
        // Its empty space moves the window (double-click: maximise); the controls in it stay controls.
        Avalonia.Controls.Chrome.WindowDecorationProperties.SetElementRole(this, Avalonia.Input.WindowDecorationsElementRole.TitleBar);
        // Live's menu bar, in the bar's left corner (it costs no row of its own).
        var home = new Menu { ItemsSource = menus, VerticalAlignment = VerticalAlignment.Center, Height = ControlHeight, FontSize = 12 };
        home.Styles.Add(new Avalonia.Styling.Style(x => x.OfType<Menu>().Child().OfType<MenuItem>())
        {
            Setters = { new Avalonia.Styling.Setter(MenuItem.PaddingProperty, new Thickness(8, 2)), new Avalonia.Styling.Setter(MenuItem.HeightProperty, ControlHeight) },
        });
        var toStart = new Button { Content = Icons.Get("to-start", 14), Padding = new Thickness(6, 0) };
        ToolTip.SetTip(toStart, "To start (Home)");
        toStart.Click += (_, _) => { if (studio.Project is not null) toStartAction(); };
        _play.Click += (_, _) => studio.PlayStop(_cursor());
        ToolTip.SetTip(_play, "Play / stop (Space; Ctrl+Space: comes back here after)");
        ToolTip.SetTip(_loop, "Loop (Ctrl+L)");
        _loop.Click += (_, _) => { if (_view()?.Timeline.Editing is { } e) { if (e.Loop is null) e.LoopSelection(_cursor()); else e.SwitchLoop(); } Refresh(); };
        ToolTip.SetTip(_follow, "Follow (F)");
        _follow.Click += (_, _) => { if (_view()?.Timeline.View is { } v) v.Follow = _follow.IsChecked == true; };
        ToolTip.SetTip(_draw, "Draw hits and notes with a click (B)");
        _draw.Click += (_, _) => { if (_view()?.Timeline.Editing is { } e) e.DrawMode = _draw.IsChecked == true; ShowSwitches(); };
        ToolTip.SetTip(_click, "Metronome (O)");
        ToolTip.SetTip(_speed, "Playback speed (T: slower / full)");
        _speed.Click += (_, _) => SpeedMenu().Open(_speed);
        studio.SpeedChanged += ShowSpeed;
        ToolTip.SetTip(_countIn, "Count-in");
        _countIn.Click += (_, _) => studio.CountIn = _countIn.IsChecked == true;
        ToolTip.SetTip(_rec, "Record");
        _rec.Click += (_, _) =>
        {
            studio.RecordOn = _rec.IsChecked == true;
            if (studio.RecordOn && !studio.Recording) studio.Say("Arm a lane to record.", info: true);
        };
        ToolTip.SetTip(_recQuantise, "Record quantise");
        _recQuantise.Click += (_, _) => studio.QuantiseRecording = _recQuantise.IsChecked == true;
        ToolTip.SetTip(_waves, "Stem waveforms behind the lanes (G)");
        _waves.Click += (_, _) => _view()?.Timeline.SetWaveformsShown(_waves.IsChecked == true);
        _reenable.Background = Look.RecordBrush;
        _reenable.Foreground = Look.OnLaneBrush;
        _reenable.Click += (_, _) =>
        {
            if (studio.Project is not { } p) return;
            int n = AutomationEndpoints.ReenableAll(p);
            studio.Changed();
            Undone?.Invoke();       // the heads are built again: their dots go red
            studio.Say($"Automation re-enabled on {n} control{(n == 1 ? "" : "s")}.", info: true);
        };
        _click.Click += (_, _) => { studio.Metronome = _click.IsChecked == true; studio.ApplyMix(); };
        var exportContent = (StackPanel)Icons.WithLabel("export", "Export to osu!");
        _exportLabel = exportContent.Children[1];
        var export = _export = new Button { Content = exportContent, Classes = { "primary" }, Padding = new Thickness(8, 0) };
        ToolTip.SetTip(export, "Export to osu! (Ctrl+Shift+R)");
        export.Click += (_, _) => exportOsu();
        var gear = new Button { Content = Icons.Get("settings", 14), Padding = new Thickness(6, 0) };
        ToolTip.SetTip(gear, "Settings (Ctrl+,)");
        gear.Click += (_, _) => settings();
        ToolTip.SetTip(_tempo, "Tempo, from the project's timing");
        ToolTip.SetTip(_position, "Bar . beat . 1/4 of the beat");
        // Three groups; the middle one stays centred in the window while the sides leave room for it,
        // and when they do not it sits beside them. Narrower still, the secondary items drop out in
        // turn (see Fit), so the groups never overlap.
        Control[][] groups =
        [
            [home, Gap(16), _tempo, _bpmLabel, Gap(6), _meter, Gap(6), _speed, Gap(12), _click, _countIn],
            [toStart, _play, _rec, _recQuantise, Gap(12), _position, Gap(8), _clock, Gap(16), _loop, _follow, _draw],
            [_waves, _reenable, Gap(12), _live, Gap(12), _masterLabel, _masterBox, Gap(12), export, gear],
        ];
        foreach (var g in groups) { _layout.Children.Add(Group(g)); _parts.Add(g); }
        foreach (var (c, step) in new (Control, int)[] { (_live, 1), (_clock, 2), (_masterLabel, 2), (_bpmLabel, 2), (_countIn, 3), (_recQuantise, 3), (_meter, 3), (_speed, 3), (_tempo, 5), (_click, 5) })
            _dropAt[c] = step;
        Child = _layout;
        // The bar fits what it shows to its width whenever the width, or the width of something in it, changes.
        SizeChanged += (_, _) => FitSoon();
        foreach (var c in groups.SelectMany(g => g)) c.SizeChanged += (_, _) => FitSoon();
        ShowSpeed();
        Refresh();
    }

    /// <summary>How many steps of dropping items there are (0: everything shown).</summary>
    private const int Steps = 5;
    private int _step = -1;

    /// <summary>The narrowest the bar can be without its groups overlapping (every secondary item dropped).</summary>
    public double MinimumWidth { get; private set; } = 640;
    /// <summary>The minimum width changed (the window follows it).</summary>
    public event Action? MinimumChanged;

    /// <summary>
    /// What drops out as the bar narrows, in turn: the status readout; the seconds clock, the Global label and the
    /// BPM label; count-in, record-quantise, the meter and the speed (it stays while the song is slowed down); the Export label
    /// (the button stays); the tempo and the metronome (their keys and the Timing view stay). The menus, transport, position, loop, Follow, Draw, the waveform
    /// switch, the global volume, Export and Settings always stay.
    /// </summary>
    private void Drop(int step)
    {
        foreach (var (c, at) in _dropAt) c.IsVisible = step < at || Stays(c);
        _exportLabel.IsVisible = step < 4;
    }

    private bool Stays(Control c) => c == _speed && _studio.Speed < 1;

    /// <summary>The speeds to pick from, the one that is on ticked.</summary>
    internal ContextMenu SpeedMenu() => new()
    {
        Classes = { "compact" }, Placement = PlacementMode.Bottom,
        ItemsSource = Studio.Speeds.Select(s =>
        {
            var item = new MenuItem { Header = $"{s * 100:0} %", Icon = s == _studio.Speed ? Icons.Get("check", 12) : null };
            item.Click += (_, _) => _studio.SetSpeed(s);
            return item;
        }).ToList(),
    };

    private void ShowSpeed()
    {
        bool slow = _studio.Speed < 1;
        _speed.Content = $"{_studio.Speed * 100:0} %";
        if (slow) { _speed.Background = Look.AccentBrush; _speed.Foreground = Look.OnAccentBrush; }
        else { _speed.ClearValue(Button.BackgroundProperty); _speed.ClearValue(Button.ForegroundProperty); }
        _step = -1;          // it may have to come back, or may go
        FitSoon();
    }

    private readonly List<Control[]> _parts = [];
    private readonly Dictionary<Control, int> _dropAt = [];
    private readonly Dictionary<Control, double> _natural = [];
    private bool _fitting;

    private void FitSoon()
    {
        if (_fitting) return;
        _fitting = true;
        Dispatcher.UIThread.Post(() => { _fitting = false; Fit(); }, DispatcherPriority.Loaded);
    }

    /// <summary>The width each step of dropping needs (worked out at the last fit).</summary>
    public double[] Needs { get; } = new double[Steps + 1];

    /// <summary>The width the three groups need side by side at a step, from each item's own width.</summary>
    private double Need(int step)
    {
        double total = 0;
        foreach (var group in _parts)
        {
            double width = 0;
            int shown = 0;
            foreach (var c in group)
            {
                if (_dropAt.TryGetValue(c, out int at) && step >= at && !Stays(c)) continue;
                if (c == _reenable && !c.IsVisible) continue;
                width += _natural.GetValueOrDefault(c);
                shown++;
            }
            total += width + 2 * Math.Max(0, shown - 1);
        }
        if (step >= 4) total -= _exportLabelWidth + 6;
        return total + 12 * 2;
    }

    private double _exportLabelWidth = 80;

    /// <summary>Shows as much as the bar's width holds, and works out the narrowest the bar goes.</summary>
    private void Fit()
    {
        double room = Bounds.Width - Padding.Left - Padding.Right;
        if (room <= 0) return;
        foreach (var c in _parts.SelectMany(g => g))
            if (c.IsVisible && c.DesiredSize.Width > 0 && !(c == _export && !_exportLabel.IsVisible)) _natural[c] = c.DesiredSize.Width;      // Export is measured with its label
        if (_exportLabel.IsVisible && _exportLabel.DesiredSize.Width > 0) _exportLabelWidth = _exportLabel.DesiredSize.Width;
        int step = -1;
        for (int s = 0; s <= Steps; s++)
        {
            Needs[s] = Need(s);
            if (step < 0 && Needs[s] <= room + 0.5) step = s;
        }
        step = step < 0 ? Steps : step;
        if (step != _step) { _step = step; Drop(step); }
        double min = Needs[Steps] + Padding.Left + Padding.Right;
        if (Math.Abs(min - MinimumWidth) > 0.5) { MinimumWidth = min; MinimumChanged?.Invoke(); }
    }

    /// <summary>Whether the Draw button is lit (the unattended check).</summary>
    internal bool DrawLit => _draw.IsChecked == true;

    /// <summary>The step of dropping the bar is at (the unattended check).</summary>
    public int Step => _step;

    /// <summary>The three groups' bounds in the bar (left, middle, right), and whether the bar's own width holds them (the unattended check).</summary>
    public (Rect Left, Rect Centre, Rect Right)[] Groups() =>
        _layout.Children.Count == 3 ? [(_layout.Children[0].Bounds, _layout.Children[1].Bounds, _layout.Children[2].Bounds)] : [];

    /// <summary>Recording now: Rec lights red.</summary>
    public void ShowRecording(bool recording)
    {
        _rec.Classes.Set("recording", recording);
        _rec.Content = Icons.Get("record", 12, recording ? Look.OnLaneBrush : Look.RecordBrush);
    }

    private bool _playing;

    public void ToggleClick() { _click.IsChecked = !(_click.IsChecked == true); _studio.Metronome = _click.IsChecked == true; _studio.ApplyMix(); }

    private static Control Gap(double width) => new Border { Width = width };

    /// <summary>One group of the bar: its controls side by side, each one control high.</summary>
    private static StackPanel Group(params Control[] controls)
    {
        var group = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center, ClipToBounds = false };
        Avalonia.Controls.Chrome.WindowDecorationProperties.SetElementRole(group, Avalonia.Input.WindowDecorationsElementRole.User);
        foreach (var c in controls)
        {
            if (c is Button or Avalonia.Controls.Primitives.ToggleButton) { c.Height = ControlHeight; c.MinHeight = 0; c.VerticalAlignment = VerticalAlignment.Center; }
            group.Children.Add(c);
        }
        return group;
    }

    /// <summary>Loop, Follow and Draw as they are now, however they were switched (Ctrl+L, F, B, the brace, the overview, the detail views).</summary>
    public void ShowSwitches()
    {
        _loop.IsChecked = _view()?.Timeline.Editing.LoopOn == true;
        _draw.IsChecked = _view()?.Timeline.Editing.DrawMode == true;
        if (_view()?.Timeline.View is { } v) _follow.IsChecked = v.Follow;
    }

    /// <summary>After opening a project, an edit or an undo: what can be undone, and the tempo.</summary>
    public void Refresh()
    {
        var p = _studio.Project;
        _play.IsEnabled = p is not null;
        ShowSwitches();
        _waves.IsChecked = _view()?.Timeline.Editing.Overlay?.Shown != false;
        // The global box: the song, the stems and Main together (built again, so it follows undo).
        if (p is null) _masterBox.Content = null;
        else
        {
            const string key = Studio.GlobalKey;
            var box = new Timeline.DragBox(Timeline.DragBox.DbOf(_studio.LevelOf(key, 1)), Timeline.DragBox.Floor, 6, 0, 0.4, Timeline.DragBox.Db, Timeline.DragBox.VolumeFill,
                                           "Global volume: song + Main (double-click: 0 dB)") { Width = 44 };
            box.Changed += db => _studio.PreviewLevel(key, Timeline.DragBox.LevelOf(db));
            box.Committed += db => _studio.SetLevel(key, Timeline.DragBox.LevelOf(db));
            _masterBox.Content = box;
        }
        int overridden = p is null ? 0 : AutomationEndpoints.OverriddenCount(p);
        _reenable.IsVisible = overridden > 0;
        ToolTip.SetTip(_reenable, $"{overridden} overridden");
        _tempo.Text = p is null ? "" : $"{Tempo(p):0.00}";
        _meter.Text = p is null ? "" : $"{p.Grid.BeatsPerBar}/4";
        ShowCursor(_cursor());
    }

    public void Show(EngineStatus s)
    {
        if (_playing != s.Playing) { _playing = s.Playing; _play.Content = Icons.Get(s.Playing ? "stop" : "play", s.Playing ? 14 : 15); }
        if (s.Playing || _studio.Project is not null) ShowCursor(s.Playing ? s.Position : _cursor());
        _live.Text = s.Output.Rate > 0 ? $"{s.Output.Rate / 1000.0:0.#} kHz · {s.Output.LatencyMs:0} ms · CPU {s.Cpu:0}%{(s.Late + s.Overrun > 0 ? $" · {s.Late + s.Overrun} dropouts" : "")}" : "";
        ToolTip.SetTip(_live, s.Late + s.Overrun > 0 ? $"{s.Output.Name}: {s.Late} late (longest gap {s.MaxGapMs:0} ms), {s.Overrun} over time" : s.Output.Name);
    }

    public void ShowCursor(double seconds)
    {
        var p = _studio.Project;
        if (p is null) { _position.Text = _clock.Text = ""; return; }
        double beat = p.Grid.BeatPosition(Math.Max(0, seconds));
        int bar = (int)Math.Floor(beat / p.Grid.BeatsPerBar) + 1, inBar = (int)Math.Floor(beat % p.Grid.BeatsPerBar) + 1;
        int sixteenth = (int)Math.Floor((beat - Math.Floor(beat)) * 4) + 1;
        _position.Text = $"{bar,3}.{inBar}.{sixteenth}";
        _clock.Text = Clock(seconds);
    }

    private static double Tempo(ProjectSession p)
    {
        var t = p.Grid.BeatTimes;
        if (t.Count < 2) return 0;
        var gaps = t.Zip(t.Skip(1), (a, b) => b - a).Order().ToList();
        return 60 / gaps[gaps.Count / 2];
    }

    public static string Clock(double seconds)
    {
        seconds = Math.Max(0, seconds);
        int m = (int)(seconds / 60);
        return $"{m}:{seconds - m * 60:00.00}";
    }
}

/// <summary>Messages (errors stay until the next one), the output and the GPU.</summary>
public sealed class StatusBar : Border
{
    /// <summary>The bar's height (its text, 11 to 12 pt, and the padding).</summary>
    public const double BarHeight = 26;
    private readonly TextBlock _message = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _right = Look.Dim("", 11);
    private readonly Button _budget = new() { FontSize = 11, Padding = new Thickness(8, 1), Margin = new Thickness(8, 0), IsVisible = false, Background = Brushes.Transparent };
    /// <summary>A newer release: its version (hidden until there is one).</summary>
    private readonly Button _update = new() { FontSize = 11, Padding = new Thickness(8, 1), Margin = new Thickness(8, 0), IsVisible = false };
    /// <summary>The newer release was clicked: open Settings > Updates.</summary>
    public event Action? UpdateClicked;
    /// <summary>The component being downloaded (hidden while there is none), and that it was clicked: open Settings > Components.</summary>
    private readonly Button _download = new() { FontSize = 11, Padding = new Thickness(8, 1), Margin = new Thickness(8, 0), IsVisible = false, Background = Brushes.Transparent };
    public event Action? DownloadClicked;
    /// <summary>The export count was clicked: open the export.</summary>
    public event Action? ExportClicked;
    private readonly Button _reveal = new() { Content = "Show in folder", FontSize = 11, Padding = new Thickness(8, 1), Margin = new Thickness(8, 0), IsVisible = false };
    // An export or bounce running: its name, a bar, and Cancel.
    private readonly StackPanel _job = new() { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(8, 0), IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _jobText = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private readonly ProgressBar _jobBar = new() { Width = 160, Height = 6, MinHeight = 6, Minimum = 0, Maximum = 1, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _jobCancel = new() { Content = "Cancel", FontSize = 11, Padding = new Thickness(8, 1) };
    public event Action? CancelClicked;
    // A plug-in that takes long: which, and a way not to wait for it.
    private readonly StackPanel _slow = new() { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(8, 0), IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _slowText = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _slowStop = new() { Content = "Stop it", FontSize = 11, Padding = new Thickness(8, 1) };
    public event Action? StopClicked;

    /// <summary>Says which plug-in takes long (null: none does).</summary>
    /// <param name="loads">It is being loaded: the rest would play without it.</param>
    public void ShowSlow(string? text, bool loads)
    {
        _slow.IsVisible = text is not null;
        _slowText.Text = text;
        _slowText.Foreground = Look.FlagBrush;
        ToolTip.SetTip(_slowStop, loads ? "Stop waiting for it: the other plug-ins are loaded again and play without this one" : "Stop waiting for it: the plug-ins are loaded again with the settings saved last");
    }

    /// <summary>Shows the running export or bounce (null hides it).</summary>
    public void ShowJob(Studio.JobState? job)
    {
        _job.IsVisible = job is not null;
        if (job is null) return;
        _jobText.Text = $"{job.What} {job.Fraction * 100:0} %";
        _jobBar.Value = job.Fraction;
        _jobCancel.IsVisible = job.CanCancel;
    }
    private string? _revealPath;
    private DateTime _infoUntil;

    public StatusBar()
    {
        Background = Look.SurfaceBrush;
        BorderBrush = Look.LineBrush;
        BorderThickness = new Thickness(0, 1, 0, 0);
        Padding = new Thickness(10, 2);
        var bar = new DockPanel();
        // At the edge, where nothing that comes up beside it moves its button away from under the mouse.
        _slow.Children.Add(_slowText);
        _slow.Children.Add(_slowStop);
        _slowStop.Click += (_, _) => StopClicked?.Invoke();
        DockPanel.SetDock(_slow, Dock.Right);
        bar.Children.Add(_slow);
        DockPanel.SetDock(_right, Dock.Right);
        bar.Children.Add(_right);
        DockPanel.SetDock(_budget, Dock.Right);
        bar.Children.Add(_budget);
        _budget.Click += (_, _) =>
        {
            if (_counted is not { } b) return;
            var open = new Button { Content = "Open Export" };
            var about = new Flyout { Placement = PlacementMode.TopEdgeAlignedRight, Content = Look.Explained("What the export needs", false, [.. BudgetLines(b)], open) };
            open.Click += (_, _) => { about.Hide(); ExportClicked?.Invoke(); };
            about.ShowAt(_budget);
        };
        DockPanel.SetDock(_update, Dock.Right);
        bar.Children.Add(_update);
        _update.Click += (_, _) => UpdateClicked?.Invoke();
        DockPanel.SetDock(_download, Dock.Right);
        bar.Children.Add(_download);
        _download.Click += (_, _) => DownloadClicked?.Invoke();
        ToolTip.SetTip(_download, "Goes on while you work (click: Components)");
        DockPanel.SetDock(_reveal, Dock.Right);
        bar.Children.Add(_reveal);
        _job.Children.Add(_jobText);
        _job.Children.Add(_jobBar);
        _job.Children.Add(_jobCancel);
        _jobCancel.Click += (_, _) => CancelClicked?.Invoke();
        DockPanel.SetDock(_job, Dock.Right);
        bar.Children.Add(_job);
        bar.Children.Add(_message);
        _reveal.Click += (_, _) => { if (_revealPath is { } path) Shell.Reveal(path); };
        Child = bar;
        // The GPU (asked off the UI thread: it runs nvidia-smi).
        _ = Task.Run(() =>
        {
            var g = HSAssist.Core.Inference.Gpu.Query();
            Dispatcher.UIThread.Post(() => _right.Text = g is null ? "No GPU" : $"{g.Name} · {g.UsedMiB / 1024.0:0.0} / {g.TotalMiB / 1024.0:0.0} GB");
        });
    }

    /// <summary>The component being downloaded, and how far it is.</summary>
    public void ShowDownload(PackDownloads downloads)
    {
        _download.IsVisible = downloads.Current is not null;
        if (downloads.Current is not { } pack) return;
        string name = pack.Title.Split(" (")[0];
        _download.Content = downloads.Lost is not null ? $"{name}: no connection" : downloads.Progress is { PackSize: > 0 } p ? $"{name} {100.0 * p.TotalBytes / p.PackSize:0} %" : name;
    }

    /// <summary>The newer release found, and how far it is.</summary>
    public void ShowUpdate(HSAssist.Core.Updates.AppUpdate? update, Updater.Step step)
    {
        _update.IsVisible = update is not null;
        if (update is null) return;
        _update.Content = step switch
        {
            Updater.Step.Downloading => $"Downloading {update.Version}",
            Updater.Step.Ready or Updater.Step.Starting => $"Install {update.Version}",
            _ => $"Update to {update.Version}",
        };
    }

    /// <summary>What the osu! export needs, counted as it counts them (as the web build's status bar showed).</summary>
    public void ShowBudget(AutomationBudget? b)
    {
        _budget.IsVisible = b is not null;
        _counted = b;
        if (b is null) return;
        static string N(int n, string one, string more) => $"{n} {(n == 1 ? one : more)}";
        _budget.Content = $"{N(b.Indices, "index", "indices")} · {N(b.SampleFiles, "file", "files")}{(b.Warnings.Count > 0 ? $" · {N(b.Warnings.Count, "warning", "warnings")}" : "")}";
        _budget.Foreground = Look.MutedBrush;
        ToolTip.SetTip(_budget, "What the osu! export needs (click: what it means)");
    }

    private AutomationBudget? _counted;

    private static IEnumerable<string> BudgetLines(AutomationBudget b)
    {
        yield return $"The osu! export would write {b.SampleFiles} hitsound file{(b.SampleFiles == 1 ? "" : "s")} for {b.Moments:N0} moments, numbered with {b.Indices} custom {(b.Indices == 1 ? "index" : "indices")}. Fewer different sounds make a smaller mapset.";
        foreach (string w in b.Warnings) yield return w;
    }

    public void Say(string text, bool info = false, string? reveal = null)
    {
        _revealPath = reveal;
        _reveal.IsVisible = reveal is not null;
        _message.Text = text;
        ToolTip.SetTip(_message, text);         // it is cut off where the bar ends
        _message.Foreground = info ? Look.MutedBrush : Look.ErrorBrush;
        _infoUntil = info ? DateTime.UtcNow.AddSeconds(8) : DateTime.MaxValue;
    }

    /// <summary>The engine's error as it was last shown: it stays in its status for a while, but what is said after it stays on the bar.</summary>
    private string? _engineError;

    public void Show(EngineStatus s)
    {
        string? before = _engineError;
        _engineError = s.Error;
        if (s.Error is { } error && error != before) Say(error);
        else if (_infoUntil < DateTime.UtcNow && _message.Foreground == Look.MutedBrush && _revealPath is null) { _message.Text = ""; ToolTip.SetTip(_message, null); }
    }
}

/// <summary>The opening job's stages and how far each one is.</summary>
public sealed class ProcessingView : Border
{
    public ProcessingView(OpenJob job)
    {
        Padding = new Thickness(40);
        var list = new StackPanel { Spacing = 10, Width = 520, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        Child = list;
        var title = Look.Label($"Opening {Path.GetFileName(job.AudioPath)}", 18, FontWeight.SemiBold);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        void Update()
        {
            list.Children.Clear();
            list.Children.Add(title);
            foreach (var stage in job.Stages)
            {
                var row = new DockPanel();
                var detail = Look.Dim(stage.Done ? $"{stage.Seconds:0.0} s{(stage.Detail is { } d ? " · " + d : "")}" : stage.Detail ?? "", 11);
                DockPanel.SetDock(detail, Dock.Right);
                row.Children.Add(detail);
                row.Children.Add(Look.Label(stage.Name));
                list.Children.Add(row);
                list.Children.Add(new ProgressBar { Value = stage.Fraction * 100, Height = 4, MinHeight = 4, Foreground = stage.Done ? Look.PositiveBrush : Look.AccentBrush });
            }
            list.Children.Add(Look.Dim($"{job.Seconds:0} s"));
        }
        timer.Tick += (_, _) => { Update(); if (job.Finished) timer.Stop(); };
        AttachedToVisualTree += (_, _) => { Update(); timer.Start(); };
        DetachedFromVisualTree += (_, _) => timer.Stop();
    }
}

/// <summary>
/// The transport bar's layout: its left group at the left, its right group at the right and the middle one
/// centred, kept clear of both (it moves aside when they are wide). Desired width: the three side by side.
/// </summary>
public sealed class TransportLayout : Panel
{
    private const double Gap = 12;

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = 0, height = 0;
        foreach (var c in Children)
        {
            c.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            width += c.DesiredSize.Width;
            height = Math.Max(height, c.DesiredSize.Height);
        }
        return new Size(width + Gap * Math.Max(0, Children.Count - 1), height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count != 3) return finalSize;
        var (left, centre, right) = (Children[0], Children[1], Children[2]);
        double lw = left.DesiredSize.Width, cw = centre.DesiredSize.Width, rw = right.DesiredSize.Width;
        double centreX = Math.Clamp((finalSize.Width - cw) / 2, lw + Gap, Math.Max(lw + Gap, finalSize.Width - rw - Gap - cw));
        foreach (var (c, x) in new[] { (left, 0.0), (centre, centreX), (right, finalSize.Width - rw) })
            c.Arrange(new Rect(x, 0, c.DesiredSize.Width, finalSize.Height));
        return finalSize;
    }
}
