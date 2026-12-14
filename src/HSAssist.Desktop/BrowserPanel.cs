using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using HSAssist.Osu.Effects;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>
/// Live's browser, on the left: Samples (the library and the song's own folder, searched; click to
/// hear, double-click or Enter to use on the selected lane, Q too) and Plug-ins (the built-in devices
/// and every scanned VST3; double-click adds an effect to the selected lane's chain, or makes an
/// instrument play a MIDI track). Scan finds new plug-ins.
/// </summary>
public sealed class BrowserPanel : DockPanel
{
    private readonly Studio _studio;
    private readonly Func<string?> _lane;
    private readonly Action _changed;
    private readonly TextBox _search = new() { PlaceholderText = "Search samples (kick, snare 808…)" };
    private readonly ListBox _samples = new() { Background = Brushes.Transparent };
    private readonly ListBox _plugins = new() { Background = Brushes.Transparent };
    private readonly TextBlock _hint = Look.Dim("", 11);
    private readonly Button _scan = new() { Content = "Scan", FontSize = 12 };
    private readonly ToggleButton _samplesTab = new() { Content = "Samples", IsChecked = true }, _pluginsTab = new() { Content = "Plug-ins" };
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
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(8, 8, 8, 4) };
        tabs.Children.Add(_samplesTab);
        tabs.Children.Add(_pluginsTab);
        SetDock(tabs, Dock.Top);
        Children.Add(tabs);
        SetDock(_hint, Dock.Bottom);
        _hint.Margin = new Thickness(8, 4);
        _hint.TextWrapping = TextWrapping.Wrap;
        Children.Add(_hint);

        var samples = new DockPanel { Margin = new Thickness(8, 0) };
        SetDock(_search, Dock.Top);
        samples.Children.Add(_search);
        samples.Children.Add(_samples);
        var plugins = new DockPanel { Margin = new Thickness(8, 0), IsVisible = false };
        SetDock(_scan, Dock.Top);
        _scan.HorizontalAlignment = HorizontalAlignment.Right;
        plugins.Children.Add(_scan);
        plugins.Children.Add(_plugins);
        var body = new Grid();
        body.Children.Add(samples);
        body.Children.Add(plugins);
        Children.Add(body);

        _showTab = showPlugins =>
        {
            _pluginsTab.IsChecked = showPlugins;
            _samplesTab.IsChecked = !showPlugins;
            samples.IsVisible = !showPlugins;
            plugins.IsVisible = showPlugins;
            if (showPlugins) LoadPlugins();
        };
        _samplesTab.Click += (_, _) => _showTab(false);
        _pluginsTab.Click += (_, _) => _showTab(true);

        // A recycled row is built with no item while the list changes under it (tabs, search, UI size
        // in quick succession crashed here): such a row is empty until it gets an item.
        _samples.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<SampleEntry>((e, _) => e is null ? new Panel() : new StackPanel
        {
            Margin = new Thickness(0, 1),
            Children = { new TextBlock { Text = e.Name, FontSize = 12 }, new TextBlock { Text = e.Folder, FontSize = 10, Foreground = Look.FaintBrush, TextTrimming = TextTrimming.CharacterEllipsis } },
        });
        _samples.SelectionChanged += (_, _) => { if (_samples.SelectedItem is SampleEntry e) Audition(e); };
        _samples.DoubleTapped += (_, _) => UseSelected();
        _samples.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { UseSelected(); e.Handled = true; }
            else if (e.Key == Key.Escape && studio.Trial is not null) { EndTrial(); e.Handled = true; }
        };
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
        _plugins.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<PluginItem>((p, _) => p is null ? new Panel() : new StackPanel
        {
            Margin = new Thickness(0, 1),
            Children = { new TextBlock { Text = p.Name, FontSize = 12, Foreground = p.Instrument ? Look.AccentBrush : Look.InkBrush }, new TextBlock { Text = p.Detail, FontSize = 10, Foreground = Look.FaintBrush } },
        });
        _plugins.DoubleTapped += (_, _) => AddSelectedPlugin();
        _plugins.KeyDown += (_, e) => { if (e.Key == Key.Enter) { AddSelectedPlugin(); e.Handled = true; } };
        _scan.Click += (_, _) => { studio.Plugins.StartScan(full: false); WatchScan(); };
        ToolTip.SetTip(_scan, "Find new and changed VST3 plug-ins (Settings lists the folders)");
        Search();
        UpdateHint();
    }

    private readonly Action<bool> _showTab;

    /// <summary>The Samples or Plug-ins tab (as its button does; the unattended stress check).</summary>
    public void ShowTab(bool plugins) => _showTab(plugins);

    /// <summary>The search text (the unattended stress check).</summary>
    public void SetSearch(string text) => _search.Text = text;

    public void UpdateHint() => _hint.Text = _lane() is { } lane ? $"Double-click (or Q) to use on {lane}." : "Click a lane, then double-click here to use a sample or a plug-in on it.";

    private void Search()
    {
        string query = _search.Text ?? "";
        var extra = _studio.State.ExtraSampleFolders().ToList();
        _ = Task.Run(() =>
        {
            var found = _studio.State.Library.Search(query, extra, 300).ToList();
            Dispatcher.UIThread.Post(() => _samples.ItemsSource = found);
        });
    }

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
            _studio.Say($"In the song on {lane}: {e.Name}. Enter keeps it, Esc goes back.", info: true);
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
        if (_samples.SelectedItem is not SampleEntry e || _lane() is not { } lane || _studio.Project is not { } p) return;
        if (!p.Instruments.Contains(lane, StringComparer.OrdinalIgnoreCase)) { _studio.Say("Pick a drum lane for a sample (a MIDI track plays an instrument).", info: true); return; }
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
        _plugins.ItemsSource = items;
    }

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
        if (_plugins.SelectedItem is not PluginItem item || _lane() is not { } lane || _studio.Project is not { } p) return;
        if (item.Instrument && lane == HSAssist.Server.Playback.MainTrack.Id) { _studio.Say("Main takes effects, not an instrument: pick a lane or a MIDI track for it.", info: true); return; }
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
