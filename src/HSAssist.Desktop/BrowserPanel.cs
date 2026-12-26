using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HSAssist.Core.Sounds;
using HSAssist.Osu.Effects;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>
/// Live's browser, on the left: a column of places (Closest, Samples, Mapset, Plug-ins) beside one list of
/// one-line rows, with the highlighted row's folder or maker in the footer. Samples (the library's folders, or all of it searched)
/// and Mapset (the samples in the song's mapset): click to hear, double-click or Enter to use on the selected lane, Q too. Plug-ins (the built-in devices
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
    /// <summary>Closest: with no search, samples sorted by how close they sound to the selected lane.</summary>
    private enum Where { Closest, Samples, Mapset, Plugins }
    private Where _place = Where.Closest;
    /// <summary>The sample place Plug-ins was picked from.</summary>
    private Where _samplePlace = Where.Closest;
    /// <summary>The library's folders that are open.</summary>
    private readonly HashSet<string> _open = new(StringComparer.OrdinalIgnoreCase);
    private readonly SampleLengths _lengths = new();
    internal SampleLengths Lengths => _lengths;
    /// <summary>What the list shows (a folder opens and closes in it, so nothing else moves).</summary>
    private AvaloniaList<BrowserRow> _rows = [];
    internal IReadOnlyList<BrowserRow> Rows => _rows;
    /// <summary>How many sounds Closest lists.</summary>
    private const int ClosestCount = 300;
    private List<PluginItem> _pluginItems = [];
    private readonly TextBlock _hint = Look.Dim("", 11);
    /// <summary>The highlighted row's folder (a sample) or maker and kind (a plug-in).</summary>
    private readonly TextBlock _detail = new() { FontSize = 11, Foreground = Look.FaintBrush, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Button _scan = new() { Content = "Scan", FontSize = 11, Height = 24, MinHeight = 0, Padding = new Thickness(8, 0) };
    private readonly ToggleButton _closestTab = Place("Closest"), _samplesTab = Place("Samples"), _mapsetTab = Place("Mapset"), _pluginsTab = Place("Plug-ins");

    /// <summary>One place in the left column: a full-width, one-line toggle.</summary>
    private static ToggleButton Place(string name) => new()
    {
        Content = name, FontSize = 12, Height = 22, MinHeight = 0, Padding = new Thickness(8, 0), CornerRadius = new CornerRadius(0),
        HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, VerticalContentAlignment = VerticalAlignment.Center,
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
        // What stands quietly beside a name, readable on the picked row too.
        list.Styles.Add(new Avalonia.Styling.Style(x => x.OfType<ListBoxItem>().Descendant().OfType<TextBlock>().Class("faint")) { Setters = { new Avalonia.Styling.Setter(TextBlock.ForegroundProperty, Look.FaintBrush) } });
        list.Styles.Add(new Avalonia.Styling.Style(x => x.OfType<ListBoxItem>().Class(":selected").Descendant().OfType<TextBlock>().Class("faint")) { Setters = { new Avalonia.Styling.Setter(TextBlock.ForegroundProperty, Look.OnAccentBrush) } });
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
        var places = new StackPanel { Width = 76, Margin = new Thickness(0, 4), Children = { _closestTab, _samplesTab, _mapsetTab, _pluginsTab } };
        ToolTip.SetTip(_closestTab, "Samples that sound closest to the selected lane");
        ToolTip.SetTip(_samplesTab, "The sample library, folder by folder");
        ToolTip.SetTip(_mapsetTab, "The samples in the song's mapset folder");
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
            foreach (var t in new[] { _closestTab, _samplesTab, _mapsetTab, _pluginsTab })
            {
                t.Background = t.IsChecked == true ? PlaceOn : Brushes.Transparent;
                t.Foreground = t.IsChecked == true ? Look.OnAccentBrush : Look.InkBrush;
            }
        }
        _showTab = showPlugins =>
        {
            _place = showPlugins ? Where.Plugins : _samplePlace;
            _pluginsTab.IsChecked = showPlugins;
            _closestTab.IsChecked = _place == Where.Closest;
            _samplesTab.IsChecked = _place == Where.Samples;
            _mapsetTab.IsChecked = _place == Where.Mapset;
            _search.PlaceholderText = _place == Where.Mapset ? "Search the mapset" : "Search samples";
            samples.IsVisible = !showPlugins;
            plugins.IsVisible = showPlugins;
            _detail.Text = "";
            Light();
            if (showPlugins) LoadPlugins();
            UpdateHintOnly();
        };
        void Go(Where to)
        {
            bool other = _samplePlace != to;
            _samplePlace = to;
            _showTab(false);
            if (other || to == Where.Mapset) Search();
        }
        _closestTab.Click += (_, _) => Go(Where.Closest);
        _samplesTab.Click += (_, _) => Go(Where.Samples);
        _mapsetTab.Click += (_, _) => Go(Where.Mapset);
        _pluginsTab.Click += (_, _) => _showTab(true);
        _showTab(false);

        // A recycled row is built with no item while the list changes under it (tabs, search, UI size
        // in quick succession crashed here): such a row is empty until it gets an item.
        _samples.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<BrowserRow>((r, _) => r switch
        {
            { Sample: { } s } => SampleRow(s, r.Depth),
            { Folder: { } f } => FolderRow(f, r.Depth),
            { Note: { } note } => new TextBlock { Text = note, FontSize = 11, Foreground = Look.FaintBrush, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4) },
            _ => new Panel(),
        });
        _samples.SelectionChanged += (_, _) =>
        {
            if (_filling || _samples.SelectedItem is not BrowserRow row) return;
            _detail.Text = row.Sample?.Folder ?? row.Folder?.Path ?? "";
            if (row.Sample is { } e) Audition(e);
        };
        // A click on a folder opens or closes it; so does Enter. Right opens, Left closes or goes up to the folder.
        _samples.Tapped += (_, e) => { if (RowAt(e.Source) is { Folder: not null } row) Toggle(row); };
        _samples.DoubleTapped += (_, e) => { if (RowAt(e.Source) is { Sample: not null }) UseSelected(); };
        _samples.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && studio.Trial is not null) { EndTrial(); e.Handled = true; }
        };
        _samples.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.KeyModifiers == KeyModifiers.None && e.Key is Key.Left or Key.Right && _samples.SelectedItem is BrowserRow row && Step(row, e.Key == Key.Right)) e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        EnterUses(_samples, () =>
        {
            if (_samples.SelectedItem is BrowserRow { Folder: not null } row) Toggle(row); else UseSelected();
            return true;
        });
        var use = new MenuItem { Header = "Use on the selected lane (Enter)" };
        use.Click += (_, _) => UseSelected();
        var layer = new MenuItem { Header = "Add as a layer (e.g. a sub under a click)" };
        layer.Click += (_, _) => UseSelected(addLayer: true);
        _samples.ContextMenu = new ContextMenu { ItemsSource = new[] { use, layer } };
        _samples.ContextMenu.Opening += (_, _) => use.IsEnabled = layer.IsEnabled = TakesSamples(_lane());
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
        EnterUses(_plugins, () => { AddSelectedPlugin(); return true; });
        _scan.Click += (_, _) => { studio.Plugins.StartScan(full: false); WatchScan(); };
        AttachedToVisualTree += (_, _) => { studio.LibraryChanged += Search; studio.PluginsFound += LoadPlugins; };
        DetachedFromVisualTree += (_, _) => { studio.LibraryChanged -= Search; studio.PluginsFound -= LoadPlugins; };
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

    /// <summary>A sample's row: its name, cut in the middle when it is too long (names in a pack differ at their ends), and its length.</summary>
    private DockPanel SampleRow(SampleEntry e, int depth)
    {
        var length = new TextBlock { FontSize = 11, Classes = { "faint" }, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(length, Dock.Right);
        var name = new TextBlock { Text = e.Name, FontSize = 12, TextTrimming = TextTrimming.PrefixCharacterEllipsis };
        var row = new DockPanel { Margin = new Thickness(depth * 12 + (_folders ? 14 : 0), 0, 0, 0), Children = { length, name } };
        ToolTip.SetTip(row, $"{e.Name}\n{e.Folder}");
        // Read only once the row is really on screen, and not when it has left it again before its turn came.
        bool there = false;
        row.AttachedToVisualTree += (_, _) => { Volatile.Write(ref there, true); if (_lengths.Ask(e.Path, () => Volatile.Read(ref there), text => length.Text = text) is { } known) length.Text = known; };
        row.DetachedFromVisualTree += (_, _) => Volatile.Write(ref there, false);
        return row;
    }

    /// <summary>A folder's row: an arrow, its name, and how many samples are in it.</summary>
    private DockPanel FolderRow(SampleFolder f, int depth)
    {
        var count = new TextBlock { Text = $"{f.Count:N0}", FontSize = 11, Classes = { "faint" }, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(count, Dock.Right);
        var arrow = new TextBlock { Text = "▸", FontSize = 11, Width = 14, VerticalAlignment = VerticalAlignment.Center, Classes = { "faint" }, RenderTransform = _open.Contains(f.Path) ? new RotateTransform(90) : null };
        _arrows.AddOrUpdate(f, arrow);
        var row = new DockPanel { Margin = new Thickness(depth * 12, 0, 0, 0), Background = Brushes.Transparent, Children = { count, arrow, new TextBlock { Text = f.Name, FontSize = 12, TextTrimming = TextTrimming.PrefixCharacterEllipsis } } };
        ToolTip.SetTip(row, f.Path);
        return row;
    }

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<SampleFolder, TextBlock> _arrows = [];

    private static BrowserRow? RowAt(object? source) => (source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as BrowserRow;

    /// <summary>Opens or closes a folder where it stands in the list.</summary>
    internal void Toggle(BrowserRow row)
    {
        int at = _rows.IndexOf(row);
        if (at < 0 || row.Folder is not { } folder) return;
        if (_open.Remove(folder.Path))
        {
            int end = at + 1;
            while (end < _rows.Count && _rows[end].Depth > row.Depth) end++;
            _rows.RemoveRange(at + 1, end - at - 1);
        }
        else
        {
            _open.Add(folder.Path);
            _rows.InsertRange(at + 1, SampleFolders.Rows(SampleFolders.Inside(folder, row.Depth + 1), _open));
        }
        if (_arrows.TryGetValue(folder, out var arrow)) arrow.RenderTransform = _open.Contains(folder.Path) ? new RotateTransform(90) : null;
    }

    /// <summary>Right: opens the folder. Left: closes it, or goes to the folder the row is in. False: the row has no use for it.</summary>
    private bool Step(BrowserRow row, bool right)
    {
        if (row.Folder is { } folder && _open.Contains(folder.Path) != right) { Toggle(row); return true; }
        int at = _rows.IndexOf(row);
        if (right || row.Depth == 0 || at < 0) return false;
        while (at > 0 && _rows[at].Depth >= row.Depth) at--;
        _samples.SelectedIndex = at;
        _samples.ScrollIntoView(at);
        _samples.ContainerFromIndex(at)?.Focus();
        return true;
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
    public void UpdateHint()
    {
        UpdateHintOnly();
        if (string.IsNullOrWhiteSpace(_search.Text) && _samplePlace == Where.Closest) Search();      // another lane: its closest sounds
    }

    private int _searchRun;
    /// <summary>The project and lane the list shows the closest samples of, or is to (null: it shows something else).</summary>
    private string? _closestTo;
    /// <summary>The sample that was highlighted when the list was emptied.</summary>
    private string? _highlight;

    private void Search()
    {
        string query = (_search.Text ?? "").Trim();
        var place = _samplePlace;
        var open = _open.ToHashSet(StringComparer.OrdinalIgnoreCase);
        string? lane = _lane();
        var p = _studio.Project;
        bool closest = query.Length == 0 && place == Where.Closest && lane is not null && p is not null && SoundProximity.Applies(p, lane);
        int run = ++_searchRun;
        if (closest) _hint.Text = $"Matching {_studio.NameOf(lane!)}…";
        // Until they are in, what stands there is another lane's or a search's: not to be clicked as this lane's.
        string? sought = closest ? $"{p!.OutDir}|{lane}" : null;
        if (sought != _closestTo)
        {
            _closestTo = sought;
            if (closest)
            {
                string? before = (_samples.SelectedItem as BrowserRow)?.Path ?? _highlight;
                Fill([new(0, Note: _hint.Text!)]);
                _highlight = before;
            }
        }
        _ = Task.Run(() =>
        {
            List<BrowserRow> found;
            var mapsets = _studio.State.MapsetFolders();
            var extra = _studio.State.ExtraSampleFolders().ToList();
            static List<BrowserRow> Flat(IEnumerable<SampleEntry> samples) => [.. samples.Select(s => new BrowserRow(0, Sample: s))];
            if (closest)
            {
                // Sound proximity: closest to the lane's typical hit in its kit stem first.
                var clock = System.Diagnostics.Stopwatch.StartNew();
                found = Flat(SoundProximity.Rank(_studio.State, p!, lane!, ClosestCount)
                    .Select(r => new SampleEntry(r.Sample.Path, SampleFiles.NameOf(r.Sample.Path),
                                                 $"distance {r.Distance:0.000} · {r.Sample.Seconds:0.00} s · {Path.GetFileName(Path.GetDirectoryName(r.Sample.Path))}", [])));
                if (found.Count == ClosestCount) found.Add(new(0, Note: $"These are the {ClosestCount} closest. The others are in Samples."));
                App.Trace($"closest to {lane}: {found.Count} in {clock.ElapsedMilliseconds} ms");
                Dispatcher.UIThread.Post(() => { if (run == _searchRun) UpdateHintOnly(); });
            }
            else if (place == Where.Mapset)
            {
                foreach (string folder in mapsets) _lengths.Forget(folder);       // an export may have written them again
                found = mapsets.Count > 1 && query.Length == 0
                    ? SampleFolders.Rows(SampleFolders.Top([.. mapsets.Select(f => (f, (string?)null))], mapsets.SelectMany(SampleLibrary.In)), open)
                    : Flat(SampleLibrary.Matching(mapsets.SelectMany(SampleLibrary.In), query));
                if (found.Count == 0) found = [new(0, Note: mapsets.Count == 0 ? "This project has no mapset yet. Pick one in Export." : query.Length > 0 ? "No sample in the mapset matches." : "The mapset has no samples.")];
            }
            else if (place == Where.Samples && query.Length == 0)
            {
                var library = _studio.State.Library;
                string project = p is null ? "" : Path.GetFullPath(p.OutDir) + Path.DirectorySeparatorChar;
                found = SampleFolders.Rows(SampleFolders.Top(
                    [.. library.Roots.Select(r => (r, (string?)null)), .. extra.Select(f => (f, project.Length > 0 && f.StartsWith(project, StringComparison.OrdinalIgnoreCase) ? "In this project" : (string?)null))],
                    library.Files.Concat(extra.SelectMany(SampleLibrary.In))), open);
                if (found.Count == 0) found = [new(0, Note: "No sample folder yet. Pick one in Settings.")];
            }
            else
            {
                found = Flat(_studio.State.Library.Search(query, extra));
                if (found.Count == 0) found = [new(0, Note: query.Length > 0 ? "No sample matches." : "No sample folder yet. Pick one in Settings.")];
            }
            Dispatcher.UIThread.Post(() => { if (run == _searchRun) Fill(found); });
        });
    }

    /// <summary>
    /// New rows in the sample list: the highlighted sample stays highlighted (without being played again), and if the
    /// keyboard was in the list it stays there, so Enter and Esc still answer for a sample being tried. Not if it was
    /// elsewhere, as in the search box.
    /// </summary>
    internal void Fill(List<BrowserRow> found)
    {
        bool focused = _samples.IsKeyboardFocusWithin;
        string? path = (_samples.SelectedItem as BrowserRow)?.Path ?? _highlight;
        _highlight = null;
        _filling = true;
        _folders = found.Any(r => r.Folder is not null);
        try
        {
            _samples.ItemsSource = _rows = [.. found];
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
    /// <summary>The list has folders: samples sit under the names, past the arrows.</summary>
    private bool _folders;

    /// <summary>What a double-click does with the selected track: a plug-in goes on any, a sample only on a Sample lane.</summary>
    internal void UpdateHintOnly()
    {
        string? lane = _lane();
        _hint.Text = lane is null ? "" : _place == Where.Plugins || TakesSamples(lane) ? $"Double-click: use on {_studio.NameOf(lane)}" : "Click: hear it. Samples go on Sample lanes.";
    }

    private bool TakesSamples(string? lane) => lane is not null && _studio.Project?.Instruments.Contains(lane, StringComparer.OrdinalIgnoreCase) == true;

    /// <summary>
    /// A highlighted sample: while the song plays, heard in place of the selected lane's own (in the
    /// loop, Enter keeps it, Esc goes back); stopped, it plays once.
    /// </summary>
    private void Audition(SampleEntry e)
    {
        if (_studio.Status?.Playing == true && _lane() is { } lane && _studio.Project is { } p && p.Instruments.Contains(lane, StringComparer.OrdinalIgnoreCase))
        {
            if (!SamplePicking.IsSound(_studio, e.Path)) return;
            _studio.Trial = new HSAssist.Server.Playback.TrialRef(lane, e.Path);
            _studio.ApplyMix();
            _studio.Say($"Trying {e.Name} on {_studio.NameOf(lane)} (Enter: keep, Esc: back).", info: true);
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
        var e = (_samples.SelectedItem as BrowserRow)?.Sample ?? (_studio.Trial is { } t ? new SampleEntry(t.Path, SampleFiles.NameOf(t.Path), Path.GetDirectoryName(t.Path) ?? "", []) : null);
        if (e is null || _studio.Project is not { } p) return;
        if (p.Lanes.Count == 0) { _studio.Say("Add a Sample lane first (Ctrl+T).", info: true); return; }
        if (_lane() is not { } lane) return;
        if (!p.Instruments.Contains(lane, StringComparer.OrdinalIgnoreCase)) { _studio.Say("Samples go on Sample lanes.", info: true); return; }
        if (!SamplePicking.IsSound(_studio, e.Path)) return;
        var current = p.LaneSamples(lane).Files;
        p.SetLaneSamples(lane, addLayer ? [.. current.Where(f => !string.Equals(f, e.Path, StringComparison.OrdinalIgnoreCase)), e.Path] : [e.Path]);
        if (_studio.Trial is not null) { _studio.Trial = null; _studio.ApplyMix(); }
        _studio.Changed();
        _changed();
        _studio.Say(addLayer ? $"{e.Name} added as a layer of {_studio.NameOf(lane)} ({current.Count + 1} samples)." : $"{e.Name} now plays {_studio.NameOf(lane)}.", info: true);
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
        _studio.Say($"Adding {item.Name} to {_studio.NameOf(lane)}…", info: true);
        _ = Task.Run(async () =>
        {
            try
            {
                var before = Chains.Read(p).Of(lane).Devices.Select(d => d.Id).ToHashSet();
                if (item.Instrument) await Chains.SetInstrument(p, plugins, lane, item.Path, item.ClassId);
                else await Chains.AddDevice(p, plugins, lane, item.Path, item.ClassId, null);
                var chain = Chains.Read(p).Of(lane);
                string? added = item.Instrument ? chain.Instrument?.Id : chain.Devices.FirstOrDefault(d => !before.Contains(d.Id))?.Id;
                Dispatcher.UIThread.Post(() => { _studio.Changed(); _changed(); if (added is not null && _studio.Project == p) _studio.ShowAdded(lane, added); _studio.Say(item.Instrument ? $"{item.Name} now plays {_studio.NameOf(lane)}." : $"{item.Name} added to {_studio.NameOf(lane)}.", info: true); });
            }
            catch (Exception e) when (e is InvalidOperationException or HSAssist.Plugins.PluginHostException or HSAssist.Plugins.PluginHostCrashedException or IOException)
            {
                _studio.Say(e.Message);
            }
        });
    }
}
