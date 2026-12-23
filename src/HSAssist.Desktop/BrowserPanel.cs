using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HSAssist.Osu.Effects;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>
/// Live's browser, on the left: a column of places (Closest, Samples, Plug-ins) beside one list of
/// one-line rows, with the highlighted row's folder or maker in the footer. Samples (the library and the song's own folder, searched; click to
/// hear, double-click or Enter to use on the selected lane, Q too) and Plug-ins (the built-in devices
/// and every scanned VST3; double-click adds an effect to the selected lane's chain, or makes an
/// instrument play a MIDI track). Scan finds new plug-ins.
/// </summary>
public sealed class BrowserPanel : DockPanel
{
    private readonly Studio _studio;
    private readonly Func<string?> _lane;
    private readonly Action _changed;
    private readonly TextBox _search = new() { PlaceholderText = "Search samples", Classes = { "compact" }, Height = 24 };
    /// <summary>It can hold the keyboard itself, for when none of its rows is the one meant.</summary>
    private readonly ListBox _samples = new() { Background = Brushes.Transparent, Focusable = true, IsTabStop = false };
    private readonly ListBox _plugins = new() { Background = Brushes.Transparent, IsVisible = false };
    private readonly TreeView _pluginTree = new() { Background = Brushes.Transparent };
    private readonly TextBox _pluginSearch = new() { PlaceholderText = "Search plug-ins", Classes = { "compact" }, Height = 24 };
    /// <summary>The Closest place: with no search, samples sorted by how close they sound to the selected lane.</summary>
    private readonly CheckBox _closest = new() { IsChecked = true };
    private List<PluginItem> _pluginItems = [];
    private readonly TextBlock _hint = Look.Dim("", 11);
    /// <summary>The highlighted row's folder (a sample) or maker and kind (a plug-in).</summary>
    private readonly TextBlock _detail = new() { FontSize = 11, Foreground = Look.FaintBrush, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Button _scan = new() { Content = "Scan", FontSize = 11, Height = 24, MinHeight = 0, Padding = new Thickness(8, 0) };
    private readonly ToggleButton _closestTab = Place("Closest"), _samplesTab = Place("Samples"), _pluginsTab = Place("Plug-ins");

    /// <summary>One place in the left column: a full-width, one-line toggle.</summary>
    private static ToggleButton Place(string name) => new()
    {
        Content = name, FontSize = 12, Height = 22, MinHeight = 0, Padding = new Thickness(8, 0), CornerRadius = new CornerRadius(0),
        HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
        Background = Brushes.Transparent, BorderThickness = new Thickness(0),
    };

    /// <summary>One-line rows, about 20 px each (Fluent's list and tree rows are 32 px and more).</summary>
    private static void Dense(Control list)
    {
        list.Resources["TreeViewItemMinHeight"] = 20.0;
        list.Styles.Add(new Avalonia.Styling.Style(x => x.OfType<ListBoxItem>())
        {
            Setters = { new Avalonia.Styling.Setter(ListBoxItem.PaddingProperty, new Thickness(8, 2)), new Avalonia.Styling.Setter(MinHeightProperty, 0.0) },
        });
        list.Styles.Add(new Avalonia.Styling.Style(x => x.OfType<TreeViewItem>())
        {
            Setters = { new Avalonia.Styling.Setter(MinHeightProperty, 0.0) },
        });
    }

    private static readonly IBrush PlaceOn = Look.AccentBrush;
    private DispatcherTimer? _searchDelay, _scanWatch;

    private sealed record PluginItem(string Path, string ClassId, string Name, string Detail, bool Instrument)
    {
        public override string ToString() => Name;
    }

    public BrowserPanel(Studio studio, Func<string?> selectedLane, Action changed)
    {
        _studio = studio;
        _lane = selectedLane;
        _changed = changed;
        Background = Look.SurfaceBrush;
        // Footer: the highlighted row's folder, then what a double-click does.
        var footer = new StackPanel { Margin = new Thickness(8, 4), Spacing = 1, Children = { _detail, _hint } };
        _hint.TextTrimming = TextTrimming.CharacterEllipsis;
        var footerBox = new Border { BorderBrush = Look.LineBrush, BorderThickness = new Thickness(0, 1, 0, 0), Child = footer };
        SetDock(footerBox, Dock.Bottom);
        Children.Add(footerBox);

        // The places column, as Live's sidebar.
        var places = new StackPanel { Width = 76, Margin = new Thickness(0, 4), Children = { _closestTab, _samplesTab, _pluginsTab } };
        ToolTip.SetTip(_closestTab, "Samples that sound closest to the selected lane");
        ToolTip.SetTip(_samplesTab, "The sample library and the song's folder");
        ToolTip.SetTip(_pluginsTab, "Built-in devices and VST3 plug-ins");
        var placesBox = new Border { BorderBrush = Look.LineBrush, BorderThickness = new Thickness(0, 0, 1, 0), Child = places };
        SetDock(placesBox, Dock.Left);
        Children.Add(placesBox);

        Dense(_samples);
        Dense(_plugins);
        Dense(_pluginTree);
        var samples = new DockPanel();
        var sampleTop = new Border { Padding = new Thickness(4), Child = _search };
        SetDock(sampleTop, Dock.Top);
        samples.Children.Add(sampleTop);
        samples.Children.Add(_samples);
        var plugins = new DockPanel { IsVisible = false };
        var pluginTop = new DockPanel { Margin = new Thickness(4) };
        SetDock(_scan, Dock.Right);
        _scan.Margin = new Thickness(4, 0, 0, 0);
        pluginTop.Children.Add(_scan);
        pluginTop.Children.Add(_pluginSearch);
        SetDock(pluginTop, Dock.Top);
        plugins.Children.Add(pluginTop);
        plugins.Children.Add(new Grid { Children = { _pluginTree, _plugins } });
        var body = new Grid();
        body.Children.Add(samples);
        body.Children.Add(plugins);
        Children.Add(body);

        void Light()
        {
            foreach (var t in new[] { _closestTab, _samplesTab, _pluginsTab })
            {
                t.Background = t.IsChecked == true ? PlaceOn : Brushes.Transparent;
                t.Foreground = t.IsChecked == true ? Look.OnAccentBrush : Look.InkBrush;
            }
        }
        _showTab = showPlugins =>
        {
            _pluginsTab.IsChecked = showPlugins;
            _samplesTab.IsChecked = !showPlugins && _closest.IsChecked != true;
            _closestTab.IsChecked = !showPlugins && _closest.IsChecked == true;
            samples.IsVisible = !showPlugins;
            plugins.IsVisible = showPlugins;
            _detail.Text = "";
            Light();
            if (showPlugins) LoadPlugins();
        };
        _closestTab.Click += (_, _) => { _closest.IsChecked = true; _showTab(false); };
        _samplesTab.Click += (_, _) => { _closest.IsChecked = false; _showTab(false); };
        _pluginsTab.Click += (_, _) => _showTab(true);
        _showTab(false);

        // A recycled row is built with no item while the list changes under it (tabs, search, UI size
        // in quick succession crashed here): such a row is empty until it gets an item.
        _samples.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<SampleEntry>((e, _) => e is null ? new Panel() : Row(e.Name, e.Folder));
        _samples.SelectionChanged += (_, _) => { if (!_filling && _samples.SelectedItem is SampleEntry e) { _detail.Text = e.Folder; Audition(e); } };
        _samples.DoubleTapped += (_, _) => UseSelected();
        _samples.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && studio.Trial is not null) { EndTrial(); e.Handled = true; }
        };
        EnterUses(_samples, () => { UseSelected(); return true; });
        var use = new MenuItem { Header = "Use on the selected lane (Enter)" };
        use.Click += (_, _) => UseSelected();
        var layer = new MenuItem { Header = "Add as a layer (e.g. a sub under a click)" };
        layer.Click += (_, _) => UseSelected(addLayer: true);
        _samples.ContextMenu = new ContextMenu { ItemsSource = new[] { use, layer } };
        _search.TextChanged += (_, _) =>
        {
            _searchDelay?.Stop();
            _searchDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            _searchDelay.Tick += (_, _) => { _searchDelay!.Stop(); Search(); };
            _searchDelay.Start();
        };
        _plugins.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<PluginItem>((p, _) => p is null ? new Panel() : Row(p.Name, p.Detail, p.Instrument));
        _plugins.SelectionChanged += (_, _) => { if (_plugins.SelectedItem is PluginItem p) _detail.Text = p.Detail; };
        _pluginTree.SelectionChanged += (_, _) => { if (_pluginTree.SelectedItem is TreeViewItem { Tag: PluginItem p }) _detail.Text = p.Detail; };
        _plugins.DoubleTapped += (_, _) => AddSelectedPlugin();
        _pluginTree.DoubleTapped += (_, _) => { if (_pluginTree.SelectedItem is TreeViewItem { Tag: PluginItem }) AddSelectedPlugin(); };
        EnterUses(_pluginTree, () => { if (_pluginTree.SelectedItem is not TreeViewItem { Tag: PluginItem }) return false; AddSelectedPlugin(); return true; });
        _pluginSearch.TextChanged += (_, _) => ShowPlugins();
        _closest.IsCheckedChanged += (_, _) => Search();
        EnterUses(_plugins, () => { AddSelectedPlugin(); return true; });
        _scan.Click += (_, _) => { studio.Plugins.StartScan(full: false); WatchScan(); };
        ToolTip.SetTip(_scan, "Rescan VST3 plug-ins");
        Search();
        UpdateHint();
    }

    private readonly Action<bool> _showTab;

    /// <summary>
    /// Enter on a row of the list uses it (<paramref name="use"/> says whether it did). Caught on the way down: the rows
    /// take Enter for themselves, so it never came back up to the list. A key in the list's own menu is not the list's.
    /// </summary>
    internal static void EnterUses(Control list, Func<bool> use) => list.AddHandler(KeyDownEvent, (_, e) =>
    {
        if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None) return;
        bool onRow = ReferenceEquals(e.Source, list) || e.Source is Visual at && (at.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not null || at.FindAncestorOfType<TreeViewItem>(includeSelf: true) is not null);
        if (onRow && use()) e.Handled = true;
    }, Avalonia.Interactivity.RoutingStrategies.Tunnel);

    /// <summary>A one-line row: the name, its folder or maker in the tooltip and the footer.</summary>
    private static TextBlock Row(string name, string detail, bool instrument = false)
    {
        var t = new TextBlock { Text = name, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        if (instrument) t.Classes.Add("instrument");      // the MIDI tracks' violet, black when its row is selected
        ToolTip.SetTip(t, detail);
        return t;
    }

    /// <summary>The Samples or Plug-ins tab (as its button does; the unattended stress check).</summary>
    public void ShowTab(bool plugins) => _showTab(plugins);

    /// <summary>The cursor into the search box of the place that shows, what is in it selected.</summary>
    public void FocusSearch()
    {
        var box = _pluginsTab.IsChecked == true ? _pluginSearch : _search;
        // A browser shown just now has to be laid out before it can take the focus.
        Dispatcher.UIThread.Post(() => { box.Focus(); box.SelectAll(); }, DispatcherPriority.Loaded);
    }

    /// <summary>The search text (the unattended stress check).</summary>
    public void SetSearch(string text) => _search.Text = text;

    /// <summary>A track as its head names it (a MIDI track's and a group's id say nothing).</summary>
    private string TrackName(string lane) =>
        Midi.MidiStore.TrackOf(lane) is { } midi ? _studio.Midi.Track(midi)?.Name ?? lane
        : lane == HSAssist.Server.Playback.MainTrack.Id ? "Main"
        : _studio.Project is not { } p ? lane
        : lane.StartsWith("group:", StringComparison.Ordinal) ? HSAssist.Server.TrackGroups.Load(p).FirstOrDefault(g => g.Key == lane)?.Name ?? lane
        : p.Lanes.FirstOrDefault(l => string.Equals(l.Id, lane, StringComparison.OrdinalIgnoreCase))?.Name ?? lane;

    public void UpdateHint()
    {
        _hint.Text = _lane() is { } lane ? $"Double-click: use on {TrackName(lane)}" : "";
        if (string.IsNullOrWhiteSpace(_search.Text) && _closest.IsChecked == true) Search();      // another lane: its closest sounds
    }

    private int _searchRun;

    private void Search()
    {
        string query = _search.Text ?? "";
        var extra = _studio.State.ExtraSampleFolders().ToList();
        string? lane = _lane();
        var p = _studio.Project;
        bool closest = query.Trim().Length == 0 && _closest.IsChecked == true && lane is not null && p is not null && SoundProximity.Applies(p, lane);
        int run = ++_searchRun;
        if (closest) _hint.Text = $"Matching {lane}…";
        _ = Task.Run(() =>
        {
            List<SampleEntry> found;
            if (closest)
            {
                // Sound proximity: closest to the lane's typical hit in its kit stem first.
                var clock = System.Diagnostics.Stopwatch.StartNew();
                found = SoundProximity.Rank(_studio.State, p!, lane!, 300)
                    .Select(r => new SampleEntry(r.Sample.Path, Path.GetFileNameWithoutExtension(r.Sample.Path),
                                                 $"distance {r.Distance:0.000} · {r.Sample.Seconds:0.00} s · {Path.GetFileName(Path.GetDirectoryName(r.Sample.Path))}", [])).ToList();
                App.Trace($"closest to {lane}: {found.Count} in {clock.ElapsedMilliseconds} ms");
                Dispatcher.UIThread.Post(() => { if (run == _searchRun) UpdateHintOnly(); });
            }
            else found = _studio.State.Library.Search(query, extra, 300).ToList();
            Dispatcher.UIThread.Post(() => { if (run == _searchRun) Fill(found); });
        });
    }

    /// <summary>
    /// New rows in the sample list: the highlighted sample stays highlighted (without being played again), and if the
    /// keyboard was in the list it stays there, so Enter and Esc still answer for a sample being tried. Not if it was
    /// elsewhere, as in the search box.
    /// </summary>
    internal void Fill(List<SampleEntry> found)
    {
        bool focused = _samples.IsKeyboardFocusWithin;
        string? path = (_samples.SelectedItem as SampleEntry)?.Path;
        _filling = true;
        try
        {
            _samples.ItemsSource = found;
            _samples.SelectedIndex = path is null ? -1 : found.FindIndex(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
        }
        finally { _filling = false; }
        if (!focused) return;
        Dispatcher.UIThread.Post(() =>
        {
            // Clicked or tabbed somewhere else meanwhile: it stays there.
            if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is Control now && now is not TopLevel && !_samples.IsKeyboardFocusWithin) return;
            int at = _samples.SelectedIndex;
            if (at >= 0) _samples.ScrollIntoView(at);
            ((at >= 0 ? _samples.ContainerFromIndex(at) : null) ?? _samples).Focus();
        }, DispatcherPriority.Loaded);
    }

    private bool _filling;

    private void UpdateHintOnly() => _hint.Text = _lane() is { } lane ? $"Double-click: use on {TrackName(lane)}" : "";

    /// <summary>
    /// A highlighted sample: while the song plays, heard in place of the selected lane's own (in the
    /// loop, Enter keeps it, Esc goes back); stopped, it plays once.
    /// </summary>
    private void Audition(SampleEntry e)
    {
        if (_studio.Status?.Playing == true && _lane() is { } lane && _studio.Project is { } p && p.Instruments.Contains(lane, StringComparer.OrdinalIgnoreCase))
        {
            _studio.Trial = new HSAssist.Server.Playback.TrialRef(lane, e.Path);
            _studio.ApplyMix();
            _studio.Say($"Trying {e.Name} on {lane} (Enter: keep, Esc: back).", info: true);
            return;
        }
        _studio.Preview(e.Path);
    }

    private void EndTrial()
    {
        _studio.Trial = null;
        _studio.ApplyMix();
        _studio.Say("Back to the lane's own sample.", info: true);
    }

    /// <summary>The highlighted sample becomes the selected lane's sample (also Q), or one more layer of it.</summary>
    public void UseSelected(bool addLayer = false)
    {
        // A sample being tried that is not in the list any more (it was filled again) is still the one meant.
        var e = _samples.SelectedItem as SampleEntry ?? (_studio.Trial is { } t ? new SampleEntry(t.Path, Path.GetFileNameWithoutExtension(t.Path), Path.GetDirectoryName(t.Path) ?? "", []) : null);
        if (e is null || _lane() is not { } lane || _studio.Project is not { } p) return;
        if (!p.Instruments.Contains(lane, StringComparer.OrdinalIgnoreCase)) { _studio.Say("Samples go on drum lanes.", info: true); return; }
        var current = p.LaneSamples(lane).Files;
        p.SetLaneSamples(lane, addLayer ? [.. current.Where(f => !string.Equals(f, e.Path, StringComparison.OrdinalIgnoreCase)), e.Path] : [e.Path]);
        if (_studio.Trial is not null) { _studio.Trial = null; _studio.ApplyMix(); }
        _studio.Changed();
        _changed();
        _studio.Say(addLayer ? $"{e.Name} added as a layer of {lane} ({current.Count + 1} samples)." : $"{e.Name} now plays {lane}.", info: true);
    }

    private void LoadPlugins()
    {
        var items = new List<PluginItem>
        {
            new(NativeDevices.UtilityPath, "", "Utility", "Built-in · gain, width, mono, phase", false),
            new(NativeDevices.LimiterPath, "", "Limiter", "Built-in · ceiling, release, look-ahead", false),
        };
        items.AddRange(_studio.Plugins.Catalog().Select(c => new PluginItem(c.Path, c.Class.ClassId, c.Class.Name,
            $"{c.Class.Vendor} · {(c.Class.IsInstrument ? "instrument" : c.Class.SubCategories)}", c.Class.IsInstrument)));
        _pluginItems = items;
        _pluginTree.ItemsSource = Tree(items);
        ShowPlugins();
    }

    /// <summary>A search shows matching plug-ins in a list; no search shows the folder tree.</summary>
    private void ShowPlugins()
    {
        string q = (_pluginSearch.Text ?? "").Trim();
        _pluginTree.IsVisible = q.Length == 0;
        _plugins.IsVisible = q.Length > 0;
        if (q.Length == 0) return;
        var words = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        _plugins.ItemsSource = _pluginItems.Where(p => words.All(w => p.Name.Contains(w, StringComparison.OrdinalIgnoreCase) || p.Detail.Contains(w, StringComparison.OrdinalIgnoreCase)
                                                                    || p.Path.Contains(w, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    /// <summary>
    /// The plug-ins as their folders on disk (as Live's browser shows them): Built-in first, then each
    /// VST3 folder's subfolders down to the plug-ins; a .vst3 holding several plug-ins is a folder of its own.
    /// </summary>
    private static List<TreeViewItem> Tree(List<PluginItem> items)
    {
        var roots = new List<TreeViewItem>();
        var builtIn = new TreeViewItem { Header = Folder("Built-in"), IsExpanded = true };
        foreach (var b in items.Where(i => NativeDevices.IsNative(i.Path))) builtIn.Items.Add(Leaf(b));
        roots.Add(builtIn);
        var vst = items.Where(i => !NativeDevices.IsNative(i.Path)).ToList();
        // Each plug-in under its path's folders, below the folder that all of them share (Common Files\VST3).
        var dirs = vst.Select(i => Path.GetDirectoryName(i.Path) ?? "").ToList();
        string common = dirs.Count == 0 ? "" : dirs.Aggregate((a, b) => Common(a, b));
        var folders = new Dictionary<string, TreeViewItem>(StringComparer.OrdinalIgnoreCase);
        TreeViewItem? FolderOf(string relative)
        {
            if (relative.Length == 0) return null;
            if (folders.TryGetValue(relative, out var known)) return known;
            var node = new TreeViewItem { Header = Folder(Path.GetFileName(relative)) };
            folders[relative] = node;
            string parent = Path.GetDirectoryName(relative) ?? "";
            if (FolderOf(parent) is { } up) up.Items.Add(node); else roots.Add(node);
            return node;
        }
        foreach (var group in vst.GroupBy(i => i.Path, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            string relative = Path.GetRelativePath(common.Length == 0 ? Path.GetPathRoot(group.Key) ?? "" : common, Path.GetDirectoryName(group.Key) ?? "");
            if (relative == ".") relative = "";
            var parent = FolderOf(relative);
            void Add(TreeViewItem node) { if (parent is not null) parent.Items.Add(node); else roots.Add(node); }
            if (group.Count() == 1) Add(Leaf(group.First()));
            else
            {
                var module = new TreeViewItem { Header = Folder(Path.GetFileNameWithoutExtension(group.Key)) };
                foreach (var item in group.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)) module.Items.Add(Leaf(item));
                Add(module);
            }
        }
        return roots;
    }

    private static string Common(string a, string b)
    {
        var x = a.Split('\\'); var y = b.Split('\\');
        int n = 0;
        while (n < x.Length && n < y.Length && string.Equals(x[n], y[n], StringComparison.OrdinalIgnoreCase)) n++;
        return string.Join('\\', x.Take(n));
    }

    private static Control Folder(string name) => new TextBlock { Text = name, FontSize = 12, FontWeight = FontWeight.SemiBold };

    private static TreeViewItem Leaf(PluginItem p) => new() { Tag = p, Header = Row(p.Name, p.Detail, p.Instrument) };

    private void WatchScan()
    {
        _scanWatch?.Stop();
        _scanWatch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _scanWatch.Tick += (_, _) =>
        {
            var (running, progress, error) = _studio.Plugins.ScanState;
            _scan.Content = running ? $"Scanning {progress?.Done ?? 0}/{progress?.Total ?? 0}" : "Scan";
            if (running) return;
            _scanWatch!.Stop();
            LoadPlugins();
            _studio.Say(error is null ? $"Scan done: {_studio.Plugins.Catalog().Count} plug-ins." : $"Scan failed: {error}", info: error is null);
        };
        _scanWatch.Start();
    }

    private void AddSelectedPlugin()
    {
        var item = _plugins.IsVisible ? _plugins.SelectedItem as PluginItem : (_pluginTree.SelectedItem as TreeViewItem)?.Tag as PluginItem;
        if (item is null || _studio.Project is not { } p) return;
        if (_lane() is not { } lane)
        {
            _studio.Say("Select a track, a group or Main first.", info: true);
            return;
        }
        if (item.Instrument && (lane == HSAssist.Server.Playback.MainTrack.Id || lane.StartsWith("group:", StringComparison.Ordinal))) { _studio.Say("Main and groups take effects only.", info: true); return; }
        if (lane.StartsWith("group:", StringComparison.Ordinal) && HSAssist.Server.TrackGroups.Load(p).All(g => g.Key != lane))
        {
            _studio.Say("That group is gone: select a track, a group or Main.", info: true);       // e.g. after an undo
            return;
        }
        var plugins = _studio.Plugins;
        _studio.Say($"Adding {item.Name} to {lane}…", info: true);
        _ = Task.Run(async () =>
        {
            try
            {
                if (item.Instrument) await Chains.SetInstrument(p, plugins, lane, item.Path, item.ClassId);
                else await Chains.AddDevice(p, plugins, lane, item.Path, item.ClassId, null);
                Dispatcher.UIThread.Post(() => { _studio.Changed(); _changed(); _studio.Say(item.Instrument ? $"{item.Name} now plays {lane}." : $"{item.Name} added to {lane}.", info: true); });
            }
            catch (Exception e) when (e is InvalidOperationException or HSAssist.Plugins.PluginHostException or HSAssist.Plugins.PluginHostCrashedException or IOException)
            {
                _studio.Say(e.Message);
            }
        });
    }
}
