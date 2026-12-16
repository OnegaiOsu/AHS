using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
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
        Title = "HSAssist";
        Width = 1500;
        Height = 900;
        MinWidth = 900;
        MinHeight = 560;
        Background = Look.BgBrush;
        FontFamily = Look.Ui;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _transport = new TransportBar(studio, () => _cursor, OpenSettings, () => _content.Content as ProjectView, Menu());
        _status = new StatusBar();
        _transport.Undone += () => (_content.Content as ProjectView)?.Refresh();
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
        studio.StatusChanged += s =>
        {
            if (!s.Playing && _wasPlaying) _cursor = s.Position;
            _wasPlaying = s.Playing;
            _transport.Show(s);
            _status.Show(s);
        };
        studio.Opened += job =>
        {
            if (job.Error is { } error) { _status.Say($"Could not open the project: {error}"); ShowOpenScreen(); return; }
            _cursor = 0;
            ShowProject();
            CountBudget();
        };
        // An edit redraws (the tracks read the project as they draw); undo and redo rebuild, as lanes may come and go.
        studio.ProjectChanged += () => { if (_content.Content is ProjectView view) view.Timeline.Redraw(); _transport.Refresh(); CountBudget(); };
        _status.ExportClicked += () => _ = ExportOsu();
        _budgetTimer.Tick += (_, _) =>
        {
            _budgetTimer.Stop();
            if (_studio.Project is not { } p) { _status.ShowBudget(null); return; }
            _ = Task.Run(() =>
            {
                try { var b = AutomationEndpoints.BudgetOf(p); Dispatcher.UIThread.Post(() => { if (_studio.Project == p) _status.ShowBudget(b); }); }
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
        AddHandler(KeyDownEvent, (_, e) =>
        {
            // While recording, an armed lane's record key records first, whatever has the focus.
            if (FocusManager?.GetFocusedElement() is not TextBox && _content.Content is ProjectView rv && rv.Timeline.TryRecord(e)) { e.Handled = true; return; }
            if (e.Key != Key.Space || e.KeyModifiers != KeyModifiers.None || _studio.Project is null) return;
            if (FocusManager?.GetFocusedElement() is TextBox) return;
            _studio.PlayStop(_cursor);
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, (_, e) => { if (e.Key == Key.Space && FocusManager?.GetFocusedElement() is not TextBox) e.Handled = true; }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        ShowOpenScreen();
    }

    private bool _wasPlaying;
    private readonly DispatcherTimer _budgetTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };

    /// <summary>The status bar's export count, a moment after the last edit (counted off the UI thread).</summary>
    private void CountBudget() { _budgetTimer.Stop(); _budgetTimer.Start(); }

    /// <summary>Undo or redo: of the MIDI tracks while one is selected (they keep their own history), else of the project.</summary>
    private void Step(bool undo)
    {
        var view = _content.Content as ProjectView;
        if (Midi.MidiStore.TrackOf(view?.Timeline.Editing.SelectedLane) is not null && (undo ? _studio.Midi.Undo() : _studio.Midi.Redo())) { view?.Refresh(); return; }
        if (undo) _studio.Undo(); else _studio.Redo();
        view?.Refresh();
    }

    /// <summary>The open project's view, if one is showing.</summary>
    public ProjectView? ProjectView => _content.Content as ProjectView;

    private readonly LayoutTransformControl _scale;
    private static readonly double[] Sizes = [0.67, 0.75, 0.8, 0.9, 1, 1.1, 1.25, 1.5, 1.75, 2];

    /// <summary>The UI size (Ctrl+= larger, Ctrl+- smaller, Ctrl+0 100 %), kept in the settings.</summary>
    internal void Scale(double size, bool save = true)
    {
        size = Math.Clamp(size, Sizes[0], Sizes[^1]);
        _scale.LayoutTransform = Math.Abs(size - 1) < 0.001 ? null : new ScaleTransform(size, size);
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

    /// <summary>The app menu (the HSAssist button): projects, saving, exports, settings, keys.</summary>
    private MenuItem[] Menu()
    {
        MenuItem Item(string header, string? keys, Action action, Func<bool>? enabled = null)
        {
            var item = new MenuItem { Header = header, InputGesture = keys is null ? null : KeyGesture.Parse(keys) };
            item.Click += (_, _) => action();
            if (enabled is not null) item.AttachedToVisualTree += (_, _) => item.IsEnabled = enabled();
            return item;
        }
        bool Open() => _studio.Project is not null && _content.Content is ProjectView;
        return
        [
            Item("Projects…", "Ctrl+O", ShowOpenScreen),
            Item("Import a song…", null, Import),
            Item("Save", "Ctrl+S", _studio.Save, Open),
            Item("Save as…", "Ctrl+Shift+S", () => _ = SaveAs(), Open),
            Item("Open project folder", null, OpenProjectFolder, Open),
            Item("Export to osu!…", "Ctrl+Shift+R", () => _ = ExportOsu(), Open),
            Item("Export MIDI", null, ExportMidi, Open),
            Item("Export MP3 (what you hear)", null, ExportMp3, Open),
            Item("Settings…", "Ctrl+OemComma", OpenSettings),
            Item("Keyboard shortcuts", "Shift+OemQuestion", () => _ = Shortcuts.Show(this)),
        ];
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
        await new ExportDialog(_studio).ShowDialog(this);
    }

    private void ExportMidi()
    {
        try { string file = _studio.ExportMidi(); _status.Say($"MIDI written: {Path.GetFileName(file)} (with song_aligned_to_midi.wav: put both at bar 1)", info: true, reveal: file); }
        catch (Exception e) when (e is InvalidOperationException or IOException) { _status.Say(e.Message); }
    }

    private void ExportMp3()
    {
        _status.Say("Rendering the MP3…", info: true);
        _ = Task.Run(() =>
        {
            try
            {
                var (path, limited) = _studio.ExportMp3();
                _studio.Say($"MP3 written: {Path.GetFileName(path)}{(limited > 0 ? $" (peaks limited by up to {limited:0.#} dB so it does not clip)" : "")}", info: true, reveal: path);
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or ArgumentException or System.Runtime.InteropServices.COMException) { _studio.Say(e.Message); }
        });
    }

    private void ShowOpenScreen()
    {
        if (_studio.Status?.Playing == true) _studio.Stop();
        _content.Content = new OpenScreen(_studio, OpenFolder, Import);
        _transport.Refresh();
    }

    private void OpenFolder(string folder)
    {
        // A second Open while one is still opening (a double click, or a click during a long open) is told, not thrown.
        try { ShowJob(_studio.OpenProject(folder)); }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { _status.Say(e.Message); }
    }

    private async void Import()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import a song",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Audio") { Patterns = ["*.mp3", "*.ogg", "*.wav", "*.flac", "*.m4a"] }],
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
        try { ShowJob(_studio.ImportSong(path)); }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { _status.Say(e.Message); }
    }

    private void ShowJob(OpenJob job) => _content.Content = new ProcessingView(job);

    private void ShowProject()
    {
        var view = new ProjectView(_studio, () => _cursor, t => { _cursor = t; _transport.ShowCursor(t); });
        view.Timeline.GhostsToggled += _ => _transport.Refresh();
        view.Timeline.RecordingChanged += _transport.ShowRecording;
        _content.Content = view;
        _transport.Refresh();
        Title = _studio.Project is { } p ? $"{AppState.DisplayName(p.OutDir, p.Refine.SourcePath ?? p.AudioPath)} - HSAssist" : "HSAssist";
    }

    private async void OpenSettings()
    {
        await new SettingsDialog(_studio).ShowDialog(this);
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
                _studio.PlayStop(_cursor);
                break;
            case Key.Home when _studio.Project is not null:
                _cursor = 0;
                if (_studio.Status?.Playing == true) _studio.Background(() => _studio.Engine.Play(_studio.Project!, 0, _studio.Mix()), "Play");
                _transport.ShowCursor(0);
                break;
            case Key.Z when ctrl && !shift: Step(undo: true); break;
            case Key.Y when ctrl:
            case Key.Z when ctrl && shift: Step(undo: false); break;
            case Key.S when ctrl && shift: _ = SaveAs(); break;
            case Key.S when ctrl: _studio.Save(); break;
            case Key.R when ctrl && shift: _ = ExportOsu(); break;
            case Key.OemQuestion when shift && !ctrl: _ = Shortcuts.Show(this); break;
            case Key.O when !ctrl && _studio.Project is not null: _transport.ToggleClick(); break;
            case Key.OemComma when ctrl: OpenSettings(); break;
            case Key.OemPlus or Key.Add when ctrl: StepScale(1); break;
            case Key.OemMinus or Key.Subtract when ctrl: StepScale(-1); break;
            case Key.D0 or Key.NumPad0 when ctrl: Scale(1); break;
            case Key.Escape when _studio.Project is not null && _studio.Status?.Playing == true && _content.Content is ProjectView { Timeline.Editing.Selection: null }: _studio.Stop(); break;
            case Key.O when ctrl: ShowOpenScreen(); break;
            default:
                if (_content.Content is ProjectView view && view.Key(e)) break;
                return;
        }
        e.Handled = true;
    }
}

/// <summary>Play and stop, the position (bars and time), tempo, Live state, undo and redo, settings.</summary>
public sealed class TransportBar : Border
{
    private readonly Studio _studio;
    private readonly Func<double> _cursor;
    private readonly Func<ProjectView?> _view;
    private readonly Button _play = new() { Content = Icons.Get("play", 15), Classes = { "primary" }, MinWidth = 40, Padding = new Thickness(10, 5) };
    private readonly TextBlock _position = new() { FontFamily = Look.Mono, FontSize = 15, VerticalAlignment = VerticalAlignment.Center, MinWidth = 190 };
    private readonly TextBlock _tempo = Look.Dim("");
    private readonly Button _undo = Icons.On(new Button { Padding = new Thickness(7, 5) }, "undo", "Undo (Ctrl+Z)"), _redo = Icons.On(new Button { Padding = new Thickness(7, 5) }, "redo", "Redo (Ctrl+Y)");
    private readonly Avalonia.Controls.Primitives.ToggleButton _loop = Tool("loop", "solid"), _follow = Tool("follow", on: true), _click = Tool("metronome"),
        _countIn = Tool("count-in"), _ghosts = Tool("ghost", on: true), _rec = Tool("record", "rec"), _recQuantise = Tool("quantise");

    /// <summary>An icon-only transport toggle (its tooltip is set where it is wired).</summary>
    private static Avalonia.Controls.Primitives.ToggleButton Tool(string icon, string? style = null, bool on = false)
    {
        var t = new Avalonia.Controls.Primitives.ToggleButton { Content = icon == "record" ? Icons.Get(icon, 12, Look.RecordBrush) : Icons.Get(icon, 15), IsChecked = on, Padding = new Thickness(7, 5) };
        if (style is not null) t.Classes.Add(style);
        return t;
    }
    /// <summary>The master volume (Main's volume box, kept with the project), as a lane's box.</summary>
    private readonly ContentControl _masterBox = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _masterLabel = Look.Dim("Global", 12);

    /// <summary>Live's Re-Enable Automation: lit while any automated control is overridden by hand.</summary>
    private readonly Button _reenable = new() { Content = "Re-enable automation", IsVisible = false };
    private readonly TextBlock _live = Look.Dim("");
    /// <summary>After Undo or Redo from the buttons.</summary>
    public event Action? Undone;

    public TransportBar(Studio studio, Func<double> cursor, Action settings, Func<ProjectView?> view, MenuItem[] menu)
    {
        _studio = studio;
        _cursor = cursor;
        _view = view;
        Background = Look.SurfaceBrush;
        BorderBrush = Look.LineBrush;
        BorderThickness = new Thickness(0, 0, 0, 1);
        Padding = new Thickness(10, 6);
        var home = new Button { Content = Icons.WithLabel("menu", "HSAssist") };
        home.Flyout = new MenuFlyout { ItemsSource = menu };
        var toStart = new Button { Content = Icons.Get("to-start", 14), Padding = new Thickness(7, 5) };
        ToolTip.SetTip(toStart, "To the start (Home)");
        toStart.Click += (_, _) => { if (studio.Project is { } p && studio.Status?.Playing == true) studio.Background(() => studio.Engine.Play(p, 0, studio.Mix()), "Play"); };
        _play.Click += (_, _) => studio.PlayStop(_cursor());
        ToolTip.SetTip(_play, "Play or stop (Space)");
        _undo.Click += (_, _) => { studio.Undo(); Undone?.Invoke(); };
        _redo.Click += (_, _) => { studio.Redo(); Undone?.Invoke(); };
        ToolTip.SetTip(_loop, "Loop switch: loops the brace (Ctrl+L loops the time selection)");
        _loop.Click += (_, _) => { if (_view()?.Timeline.Editing is { } e) { if (e.Loop is null) e.LoopSelection(_cursor()); else e.SwitchLoop(); } Refresh(); };
        ToolTip.SetTip(_follow, "Scroll with the playhead while playing (F)");
        _follow.Click += (_, _) => { if (_view()?.Timeline.View is { } v) v.Follow = _follow.IsChecked == true; };
        ToolTip.SetTip(_click, "Metronome (O)");
        ToolTip.SetTip(_countIn, "Count-in: with a lane armed (●), Play starts one bar early with the click");
        _countIn.Click += (_, _) => studio.CountIn = _countIn.IsChecked == true;
        ToolTip.SetTip(_rec, "Record (as Live's arrangement record): with it on, playing records the armed lanes (●); each lane's record key is its number unless you pick another (right-click its ●)");
        _rec.Click += (_, _) =>
        {
            studio.RecordOn = _rec.IsChecked == true;
            if (studio.RecordOn && !studio.Recording) studio.Say("Arm a lane (its ●) to record into it.", info: true);
        };
        ToolTip.SetTip(_recQuantise, "Record quantisation: recorded hits land on the grid bar's grid (off: where you tapped; Ctrl+U quantises later)");
        _recQuantise.Click += (_, _) => studio.QuantiseRecording = _recQuantise.IsChecked == true;
        ToolTip.SetTip(_ghosts, "Predictions: ghost hits where a bar you filled repeats in the stems (G). Kept with the project");
        _ghosts.Click += (_, _) => _view()?.Timeline.SetGhostsShown(_ghosts.IsChecked == true);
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
        var export = new Button { Content = Icons.WithLabel("export", "Export to osu!"), Classes = { "primary" } };
        ToolTip.SetTip(export, "Export the hitsounds to an osu! mapset (Ctrl+Shift+R)");
        export.Click += (_, _) => (menu.First(m => m.Header as string == "Export to osu!…")).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        var gear = new Button { Content = Icons.Get("settings", 15), Padding = new Thickness(7, 5) };
        ToolTip.SetTip(gear, "Audio output and folders (Ctrl+,)");
        gear.Click += (_, _) => settings();
        var bar = new DockPanel { LastChildFill = false };
        foreach (var c in new Control[] { home, Gap(12), toStart, Gap(4), _play, Gap(14), _position, Gap(10), _tempo, Gap(14), _loop, Gap(4), _follow, Gap(4), _click, Gap(4), _countIn, Gap(4), _rec, Gap(2), _recQuantise, Gap(4), _ghosts, Gap(10), _reenable })
        {
            DockPanel.SetDock(c, Dock.Left);
            bar.Children.Add(c);
        }
        foreach (var c in new Control[] { gear, Gap(8), export, Gap(8), _redo, Gap(4), _undo, Gap(12), _masterBox, Gap(4), _masterLabel, Gap(12), _live })
        {
            DockPanel.SetDock(c, Dock.Right);
            bar.Children.Add(c);
        }
        Child = bar;
        Refresh();
    }

    /// <summary>Recording now: Rec lights red.</summary>
    public void ShowRecording(bool recording)
    {
        _rec.Classes.Set("recording", recording);
        _rec.Content = Icons.Get("record", 12, recording ? Look.OnLaneBrush : Look.RecordBrush);
    }

    private bool _playing;

    public void ToggleClick() { _click.IsChecked = !(_click.IsChecked == true); _studio.Metronome = _click.IsChecked == true; _studio.ApplyMix(); }

    private static Control Gap(double width) => new Border { Width = width };

    /// <summary>After opening a project, an edit or an undo: what can be undone, and the tempo.</summary>
    public void Refresh()
    {
        var p = _studio.Project;
        _play.IsEnabled = p is not null;
        _undo.IsEnabled = p?.UndoLabel is not null;
        _redo.IsEnabled = p?.RedoLabel is not null;
        ToolTip.SetTip(_undo, p?.UndoLabel is { } u ? $"Undo: {u} (Ctrl+Z)" : "Nothing to undo");
        ToolTip.SetTip(_redo, p?.RedoLabel is { } r ? $"Redo: {r} (Ctrl+Y)" : "Nothing to redo");
        _loop.IsChecked = _view()?.Timeline.Editing.LoopOn == true;
        _ghosts.IsChecked = _view()?.Timeline.Editing.ShowGhosts != false;
        // The global box: the song, the stems and Main together (built again, so it follows undo).
        if (p is null) _masterBox.Content = null;
        else
        {
            const string key = Studio.GlobalKey;
            var box = new Timeline.DragBox(Timeline.DragBox.DbOf(_studio.LevelOf(key, 1)), Timeline.DragBox.Floor, 6, 0, 0.4, Timeline.DragBox.Db, Timeline.DragBox.VolumeFill,
                                           "Global volume, -inf to +6 dB: the song, the stems and Main together (Main's own box is all the tracks only): drag up or down, double-click for 0 dB") { Width = 44 };
            box.Changed += db => _studio.PreviewLevel(key, Timeline.DragBox.LevelOf(db));
            box.Committed += db => _studio.SetLevel(key, Timeline.DragBox.LevelOf(db));
            _masterBox.Content = box;
        }
        int overridden = p is null ? 0 : AutomationEndpoints.OverriddenCount(p);
        _reenable.IsVisible = overridden > 0;
        ToolTip.SetTip(_reenable, $"{overridden} automated control{(overridden == 1 ? " is" : "s are")} overridden by hand: click to make every one follow its automation again (one control: right-click it)");
        _tempo.Text = p is null ? "" : $"{Tempo(p):0.##} BPM  {p.Grid.BeatsPerBar}/4";
        ShowCursor(_cursor());
    }

    public void Show(EngineStatus s)
    {
        if (_playing != s.Playing) { _playing = s.Playing; _play.Content = Icons.Get(s.Playing ? "stop" : "play", s.Playing ? 14 : 15); }
        if (s.Playing || _studio.Project is not null) ShowCursor(s.Playing ? s.Position : _cursor());
        _live.Text = s.Output.Rate > 0 ? $"Live · {s.Output.Name} · {s.Output.Rate / 1000.0:0.#} kHz · {s.Output.LatencyMs:0} ms · CPU {s.Cpu:0}%{(s.Late + s.Overrun > 0 ? $" · {s.Late + s.Overrun} dropouts" : "")}" : "Live · idle";
        ToolTip.SetTip(_live, s.Late + s.Overrun > 0 ? $"Since the output opened: {s.Late} late callbacks (longest gap {s.MaxGapMs:0} ms), {s.Overrun} callbacks over their time" : "Live playback output");
    }

    public void ShowCursor(double seconds)
    {
        var p = _studio.Project;
        if (p is null) { _position.Text = ""; return; }
        double beat = p.Grid.BeatPosition(Math.Max(0, seconds));
        int bar = (int)Math.Floor(beat / p.Grid.BeatsPerBar) + 1, inBar = (int)Math.Floor(beat % p.Grid.BeatsPerBar) + 1;
        int sixteenth = (int)Math.Floor((beat - Math.Floor(beat)) * 4) + 1;
        _position.Text = $"{bar,3}.{inBar}.{sixteenth}   {Clock(seconds)}";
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
    private readonly TextBlock _message = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _right = Look.Dim("", 11);
    private readonly Button _budget = new() { FontSize = 11, Padding = new Thickness(8, 1), Margin = new Thickness(8, 0), IsVisible = false, Background = Brushes.Transparent };
    /// <summary>The export count was clicked: open the export.</summary>
    public event Action? ExportClicked;
    private readonly Button _reveal = new() { Content = "Show in folder", FontSize = 11, Padding = new Thickness(8, 1), Margin = new Thickness(8, 0), IsVisible = false };
    private string? _revealPath;
    private DateTime _infoUntil;

    public StatusBar()
    {
        Background = Look.SurfaceBrush;
        BorderBrush = Look.LineBrush;
        BorderThickness = new Thickness(0, 1, 0, 0);
        Padding = new Thickness(10, 3);
        var bar = new DockPanel();
        DockPanel.SetDock(_right, Dock.Right);
        bar.Children.Add(_right);
        DockPanel.SetDock(_budget, Dock.Right);
        bar.Children.Add(_budget);
        _budget.Click += (_, _) => ExportClicked?.Invoke();
        DockPanel.SetDock(_reveal, Dock.Right);
        bar.Children.Add(_reveal);
        bar.Children.Add(_message);
        _reveal.Click += (_, _) =>
        {
            if (_revealPath is not { } path) return;
            // Explorer with the file selected (a folder opens as itself).
            var start = File.Exists(path) ? new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
                                          : new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{path}\"");
            try { System.Diagnostics.Process.Start(start)?.Dispose(); } catch (System.ComponentModel.Win32Exception) { }
        };
        Child = bar;
        // The GPU (asked off the UI thread: it runs nvidia-smi).
        _ = Task.Run(() =>
        {
            var g = HSAssist.Core.Inference.Gpu.Query();
            Dispatcher.UIThread.Post(() => _right.Text = g is null ? "No NVIDIA GPU found" : $"{g.Name} · {g.UsedMiB / 1024.0:0.0} / {g.TotalMiB / 1024.0:0.0} GB");
        });
    }

    /// <summary>What the osu! export needs, counted as it counts them (as the web build's status bar showed).</summary>
    public void ShowBudget(AutomationBudget? b)
    {
        _budget.IsVisible = b is not null;
        if (b is null) return;
        _budget.Content = $"Export: {b.Indices} custom indices, {b.SampleFiles} hitsound files, {b.Moments} moments{(b.Warnings.Count > 0 ? $" · {b.Warnings.Count} warning{(b.Warnings.Count == 1 ? "" : "s")}" : "")}";
        _budget.Foreground = b.Warnings.Count > 0 ? Look.FlagBrush : Look.MutedBrush;
        ToolTip.SetTip(_budget, string.Join("\n", ["What the osu! export needs, counted as it counts them. Click to open the export.", .. b.Warnings]));
    }

    public void Say(string text, bool info = false, string? reveal = null)
    {
        _revealPath = reveal;
        _reveal.IsVisible = reveal is not null;
        _message.Text = text;
        _message.Foreground = info ? Look.MutedBrush : Look.ErrorBrush;
        _infoUntil = info ? DateTime.UtcNow.AddSeconds(8) : DateTime.MaxValue;
    }

    public void Show(EngineStatus s)
    {
        if (s.Error is { } error && _message.Text != error) Say(error);
        else if (_infoUntil < DateTime.UtcNow && _message.Foreground == Look.MutedBrush && _revealPath is null) _message.Text = "";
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
