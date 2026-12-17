using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using HSAssist.Core.Audio;
using HSAssist.Desktop.Timeline;
using HSAssist.Osu;
using HSAssist.Osu.Effects;
using HSAssist.Plugins;
using HSAssist.Server;
using SkiaSharp;

namespace HSAssist.Desktop;

/// <summary>
/// Live's detail view, under the arrangement: the selected lane's Clip (its sample box and gain, the
/// section's hits) or Device chain (its plug-ins and built-in devices). Tab switches between them, as
/// do the Clip and Device selectors, which sit at the top left of this view, under the divide with the
/// arrangement. Timing opens here from the app menu.
/// </summary>
public sealed class DetailPanel : DockPanel
{
    private readonly Studio _studio;
    private readonly Func<TimelinePanel> _timeline;
    private readonly ToggleButton _clipTab = Selector("Clip", "Clip view (Ctrl+Alt+3, Tab switches)"), _deviceTab = Selector("Device", "Device view (Ctrl+Alt+4, Tab switches)");

    private static ToggleButton Selector(string label, string tip)
    {
        var t = new ToggleButton { Content = label, FontSize = 11, Height = 18, MinHeight = 0, Padding = new Thickness(8, 0), CornerRadius = new CornerRadius(2) };
        ToolTip.SetTip(t, tip);
        return t;
    }

    /// <summary>The Clip and Device selectors (the top left of the detail view).</summary>
    public Control Selectors { get; }
    private readonly ContentControl _body = new();
    /// <summary>What the detail view shows now (the unattended check).</summary>
    public object? Body => _body.Content;
    private readonly TextBlock _title = Look.Label("", 12, FontWeight.SemiBold);

    public DetailPanel(Studio studio, Func<TimelinePanel> timeline)
    {
        _studio = studio;
        _timeline = timeline;
        Background = Look.SurfaceBrush;
        // The slim line at the top of the detail view (right under the divide with the arrangement): the
        // Clip and Device selectors, then the title of what shows (the lane, the MIDI track, Timing).
        Selectors = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { _clipTab, _deviceTab } };
        _title.Margin = new Thickness(10, 0, 0, 0);
        _title.VerticalAlignment = VerticalAlignment.Center;
        _title.TextTrimming = TextTrimming.CharacterEllipsis;
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 3), Children = { Selectors, _title } };
        SetDock(bar, Dock.Top);
        Children.Add(bar);
        Children.Add(_body);
        _clipTab.Click += (_, _) => Show(device: false);
        _deviceTab.Click += (_, _) => Show(device: true);
    }

    private bool _device, _timing;
    public bool ShowingDevice => _device;
    public bool ShowingTiming => _timing;
    /// <summary>Tab: between the selected lane's clip and its devices.</summary>
    public void Toggle() => Show(!_device);

    public void Show(bool device)
    {
        _device = device;
        _timing = false;
        Refresh();
    }

    public void ShowTiming()
    {
        _timing = true;
        Refresh();
    }

    /// <summary>T while the timing view shows: a tap for tap-to-sync.</summary>
    public bool Tap()
    {
        if (_body.Content is not TimingView timing) return false;
        timing.Tap();
        return true;
    }

    /// <summary>After the selected lane changed, or the project did.</summary>
    public void Refresh()
    {
        _clipTab.IsChecked = !_device && !_timing;
        _deviceTab.IsChecked = _device && !_timing;
        var lane = _timeline().Editing.SelectedLane;
        var p = _studio.Project;
        if (p is not null && _timing)
        {
            _title.Text = "Timing";
            _body.Content = new TimingView(_studio, () => _timeline().Rebuild());
            return;
        }
        if (p is not null && Midi.MidiStore.TrackOf(lane) is { } trackId && _studio.Midi.Track(trackId) is { } track)
        {
            _title.Text = track.Name;
            _body.Content = _device ? new DeviceView(_studio, lane!, Refresh, _timeline)
                : new Midi.PianoRollView(_studio, _studio.Midi, _timeline().Editing, trackId, _timeline().StartPoint, _timeline());
            return;
        }
        if (p is not null && lane == HSAssist.Server.Playback.MainTrack.Id)
        {
            _title.Text = "Main";
            _body.Content = _device ? new DeviceView(_studio, lane, Refresh, _timeline)
                : new TextBlock { Text = "Main has no clip.", Foreground = Look.MutedBrush, Margin = new Thickness(12) };
            return;
        }
        if (p is not null && lane is not null && lane.StartsWith("group:", StringComparison.Ordinal))
        {
            var group = HSAssist.Server.TrackGroups.Load(p).FirstOrDefault(g => g.Key == lane);
            _title.Text = group?.Name ?? "";
            _body.Content = group is null ? new TextBlock { Text = "No track selected", Foreground = Look.MutedBrush, Margin = new Thickness(12) }
                : _device ? new DeviceView(_studio, lane, Refresh, _timeline)
                : new TextBlock { Text = "A group has no clip: open its devices.", Foreground = Look.MutedBrush, Margin = new Thickness(12) };
            return;
        }
        var entry = p?.Lanes.FirstOrDefault(l => string.Equals(l.Id, lane, StringComparison.OrdinalIgnoreCase));
        if (p is null || entry is null)
        {
            _title.Text = "";
            _body.Content = new TextBlock { Text = "No track selected", Foreground = Look.MutedBrush, Margin = new Thickness(12) };
            return;
        }
        _title.Text = entry.Name ?? entry.Id;
        _body.Content = _device ? new DeviceView(_studio, entry.Id, Refresh, _timeline) : new ClipView(_studio, entry.Id, _timeline());
    }
}

/// <summary>
/// The clip view: the lane's sample as a waveform with its box (drag the start and end handles) and
/// gain, Play to hear it as the lane plays it; Quantise moves the lane's hits in the section at the
/// start point onto the grid; Draw (B) makes a drag on the lane place a hit on every grid cell.
/// </summary>
public sealed class ClipView : DockPanel
{
    public ClipView(Studio studio, string lane, TimelinePanel timeline)
    {
        var p = studio.Project!;
        string? sample = p.LaneSamples(lane).Files.FirstOrDefault();
        var trim = ClipEndpoints.Load(p).GetValueOrDefault(lane) ?? new SampleTrim();
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(8, 0, 8, 6) };
        SetDock(tools, Dock.Top);
        Children.Add(tools);
        var play = new Button { Content = Icons.WithLabel("play", "Play", 12), IsEnabled = sample is not null };
        var swap = new Button { Content = "Sample…" };
        var gain = new Timeline.DragBox(trim.GainDb, -60, 24, 0, 0.25, v => v.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture), Timeline.DragBox.VolumeFill,
                                        "Gain (double-click: 0 dB)") { Width = 44, VerticalAlignment = VerticalAlignment.Center };
        var draw = new ToggleButton { Content = "Draw (B)", IsChecked = timeline.Editing.DrawMode };
        var quantise = new Button { Content = "Quantise section" };
        ToolTip.SetTip(quantise, "Quantise this section");
        ToolTip.SetTip(draw, "Draw mode (B)");
        tools.Children.Add(play);
        tools.Children.Add(swap);
        tools.Children.Add(Look.Dim("Gain dB"));
        tools.Children.Add(gain);
        tools.Children.Add(draw);
        tools.Children.Add(quantise);
        tools.Children.Add(Look.Dim(sample is null ? "No sample" : Path.GetFileName(sample), 11));

        var box = new SampleBox(sample, trim);
        var readout = new TextBlock { FontFamily = Look.Mono, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        var reset = new Button { Content = "Reset", FontSize = 11, Padding = new Thickness(8, 1) };
        ToolTip.SetTip(reset, "The whole sample at 0 dB");
        var foot = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(8, 0, 8, 6), Children = { readout, reset } };
        SetDock(foot, Dock.Bottom);
        Children.Add(foot);
        void ShowReadout()
        {
            var (start, end, peak) = box.Readout();
            readout.Text = $"{start:0.#}–{end:0.#} ms   peak +{peak:0.#} ms";
            readout.Foreground = peak > 5 ? Look.FlagBrush : Look.MutedBrush;
            ToolTip.SetTip(readout, peak > 5 ? "Peak over 5 ms from the start: move the start later" : "Peak within 5 ms");
        }
        ShowReadout();
        Children.Add(new Border { Margin = new Thickness(8, 0, 8, 8), Background = Look.SunkenBrush, Child = box });
        void Save(SampleTrim t)
        {
            try { ClipEndpoints.Save(p, lane, t); studio.Changed(); }
            catch (ArgumentException e) { studio.Say(e.Message); }
        }
        box.Committed += t => { Save(t with { GainDb = Math.Round(gain.Value, 1) }); ShowReadout(); };
        reset.Click += (_, _) => { var zero = new SampleTrim(); box.SetTrim(zero); gain.Show(0); Save(zero); ShowReadout(); };
        gain.Committed += v => Save(box.Trim with { GainDb = Math.Round(v, 1) });
        play.Click += (_, _) => { if (sample is not null) studio.Preview(sample, box.Trim.StartMs, box.Trim.EndMs, Math.Round(gain.Value, 1)); };
        swap.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not { } top) return;
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = $"Sample for {lane}", FileTypeFilter = [new FilePickerFileType("WAV") { Patterns = ["*.wav"] }] });
            if (files.Count > 0 && files[0].TryGetLocalPath() is { } path) { p.SetLaneSamples(lane, [path]); studio.Changed(); timeline.Rebuild(); }
        };
        draw.Click += (_, _) => timeline.Editing.DrawMode = draw.IsChecked == true;
        quantise.Click += (_, _) =>
        {
            double at = timeline.StartPoint();
            if (p.Plan().FirstOrDefault(s => at >= s.Start && at < s.End) is not { } section) return;
            int moved = p.QuantiseHits(lane, section.Start, section.End, timeline.Editing.Division(p.Grid));
            studio.Changed();
            studio.Say($"Quantised {moved} hits.", info: true);
        };
    }
}

/// <summary>A sample's waveform with its box: drag the start or end handle; Committed fires on release.</summary>
public sealed class SampleBox : SkiaControl
{
    private readonly float[]? _peaks;
    private readonly double _seconds;
    private string? _dragging;

    public SampleBox(string? path, SampleTrim trim)
    {
        Trim = trim;
        if (path is null || !File.Exists(path)) return;
        var audio = AudioFile.Read(path);
        _seconds = audio.DurationSeconds;
        const int bins = 1200;
        _peaks = new float[bins];
        var mono = audio.ToMono();
        for (int b = 0; b < bins; b++)
        {
            int from = (int)((long)b * mono.Length / bins), to = (int)((long)(b + 1) * mono.Length / bins);
            float peak = 0;
            for (int i = from; i < to; i++) peak = Math.Max(peak, Math.Abs(mono[i]));
            _peaks[b] = peak;
        }
        Cursor = new Cursor(StandardCursorType.SizeWestEast);
    }

    public SampleTrim Trim { get; private set; }
    public event Action<SampleTrim>? Committed;

    /// <summary>The box from outside (Reset).</summary>
    public void SetTrim(SampleTrim trim) { Trim = trim; InvalidateVisual(); }

    /// <summary>The box in ms, and where its loudest point is after its start (osu! wants it within 5 ms).</summary>
    public (double StartMs, double EndMs, double PeakMs) Readout()
    {
        if (_peaks is null || _seconds <= 0) return (Trim.StartMs, Trim.EndMs, 0);
        double total = _seconds * 1000, best = -1, at = 0;
        int from = (int)(Trim.StartMs / total * _peaks.Length), to = (int)Math.Ceiling(EndMs / total * _peaks.Length);
        for (int b = Math.Max(0, from); b < Math.Min(_peaks.Length, to); b++)
            if (_peaks[b] > best) { best = _peaks[b]; at = (b + 0.5) / _peaks.Length * total - Trim.StartMs; }
        return (Trim.StartMs, EndMs, Math.Max(0, at));
    }

    private double EndMs => Trim.EndMs > 0 ? Trim.EndMs : _seconds * 1000;

    protected override Action<SKCanvas, float, float>? Paint()
    {
        var peaks = _peaks;
        double total = _seconds * 1000, start = Trim.StartMs, end = EndMs;
        return (c, w, h) =>
        {
            c.Clear(Paints.Sunken);
            using var text = new SKPaint { Color = Paints.Muted, IsAntialias = true };
            if (peaks is null) { c.DrawText("No sample", 10, h / 2, Paints.Normal, text); return; }
            using var wave = new SKPaint { Color = Paints.Muted };
            using var kept = new SKPaint { Color = Paints.Accent };
            float mid = h / 2;
            for (int x = 0; x < w; x++)
            {
                int b = (int)((long)x * peaks.Length / Math.Max(1, (int)w));
                double ms = x / w * total;
                float a = peaks[Math.Min(peaks.Length - 1, b)] * mid;
                c.DrawRect(x, mid - a, 1, Math.Max(1, 2 * a), ms >= start && ms <= end ? kept : wave);
            }
            using var handle = new SKPaint { Color = Paints.Ink };
            float xs = (float)(start / total * w), xe = (float)(end / total * w);
            c.DrawRect(xs, 0, 2, h, handle);
            c.DrawRect(xe - 2, 0, 2, h, handle);
            c.DrawText($"{start:0} - {end:0} ms of {total:0} ms", 8, 14, Paints.Small, text);
        };
    }

    private double MsAt(double x) => Math.Clamp(x / Math.Max(1, Bounds.Width) * _seconds * 1000, 0, _seconds * 1000);

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (_peaks is null) return;
        double ms = MsAt(e.GetPosition(this).X);
        _dragging = Math.Abs(ms - Trim.StartMs) <= Math.Abs(ms - EndMs) ? "start" : "end";
        e.Pointer.Capture(this);
        Move(ms);
    }

    protected override void OnPointerMoved(PointerEventArgs e) { if (_dragging is not null) Move(MsAt(e.GetPosition(this).X)); }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_dragging is null) return;
        _dragging = null;
        e.Pointer.Capture(null);
        Committed?.Invoke(Trim);
    }

    private void Move(double ms)
    {
        double total = _seconds * 1000;
        if (_dragging == "start") Trim = Trim with { StartMs = Math.Round(Math.Min(ms, EndMs - 1)) };
        else Trim = Trim with { EndMs = ms >= total - 0.5 ? 0 : Math.Round(Math.Max(ms, Trim.StartMs + 1)) };
        InvalidateVisual();
    }
}

/// <summary>
/// The device view: the lane's chain in the order the export renders it (sample → devices → pan).
/// A panel: on/off, name, move left or right, remove; a plug-in opens its window, lists its
/// parameters (set one, or A to automate it), saves or loads a .vstpreset; a built-in device shows
/// its settings. Hear plays the lane's sample through the chain; Re-roll renders anew on export.
/// </summary>
public sealed class DeviceView : ScrollViewer
{
    private readonly Studio _studio;
    private readonly string _lane;
    private readonly Action _refresh;
    private readonly Func<TimelinePanel> _timeline;

    public DeviceView(Studio studio, string lane, Action refresh, Func<TimelinePanel> timeline)
    {
        _studio = studio;
        _lane = lane;
        _refresh = refresh;
        _timeline = timeline;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        var p = studio.Project!;
        var chain = Chains.Load(p).Of(lane);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(8, 0, 8, 8) };
        if (chain.Instrument is { } instrument) row.Children.Add(InstrumentPanel(instrument));
        else if (lane == HSAssist.Server.Playback.MainTrack.Id) row.Children.Add(Fixed("Every lane", ""));
        else if (lane.StartsWith("group:", StringComparison.Ordinal)) row.Children.Add(Fixed("Group", "its tracks, summed"));
        else row.Children.Add(Fixed(Midi.MidiStore.TrackOf(lane) is null ? "Sample" : "Instrument", Midi.MidiStore.TrackOf(lane) is null ? "box · pitch" : "none"));
        for (int i = 0; i < chain.Devices.Count; i++) row.Children.Add(Panel(chain.Devices[i], i, chain.Devices.Count));
        if (chain.Devices.Count == 0)
            row.Children.Add(new TextBlock { Text = "Drop devices here", Foreground = Look.MutedBrush, Width = 160, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(Fixed("Pan", ""));
        var actions = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        if (chain.Active.Count > 0 && lane != HSAssist.Server.Playback.MainTrack.Id && !lane.StartsWith("group:", StringComparison.Ordinal))
        {
            var hear = new Button { Content = Icons.WithLabel("hear", "Hear") };
            ToolTip.SetTip(hear, "Hear the sample through the devices");
            hear.Click += (_, _) => Run(async () => { var notes = await Chains.Audition(p, studio.Plugins, studio.Engine, lane); if (notes.Count > 0) studio.Say(string.Join(" ", notes)); });
            actions.Children.Add(hear);
            var compare = new Button { Content = "Live vs export" };
            ToolTip.SetTip(compare, "Compare 8 s live and exported");
            compare.Click += (_, _) => Run(async () =>
            {
                double start = Math.Max(0, _timeline().StartPoint() - 1);
                var rows = await Task.Run(() => HSAssist.Server.Playback.LiveCompare.Compare(p, studio.Plugins, start, 8));
                var row = rows.FirstOrDefault(r => string.Equals(r.Lane, lane, StringComparison.OrdinalIgnoreCase));
                studio.Say(row is null ? $"{lane} has no hits there."
                    : $"Live vs export: {row.LevelDifferenceDb:+0.0;-0.0} dB level, difference {row.ResidualDb:0.0} dB{(row.ResidualDb > -20 ? " (audible)" : row.ResidualDb > -40 ? " (slight)" : " (same)")}.", info: true);
            });
            actions.Children.Add(compare);
            var reroll = new Button { Content = chain.Roll > 0 ? $"Re-roll ({chain.Roll})" : "Re-roll" };
            ToolTip.SetTip(reroll, "Render again on the next export");
            reroll.Click += (_, _) => Run(() => { Chains.Reroll(p, lane); return Task.CompletedTask; });
            actions.Children.Add(reroll);
        }
        row.Children.Add(actions);
        Content = row;
    }

    /// <summary>The lane's instrument (a MIDI track's, or a drum lane playing a note): on/off, its window, remove.</summary>
    private Control InstrumentPanel(ChainDevice i)
    {
        var p = _studio.Project!;
        bool open = _studio.Plugins.IsOpen(PluginService.EditorKey(p.OutDir, _lane, i.Id));
        var window = new Button { Content = open ? "Window open" : "Open window", IsEnabled = LaneChain.Installed(i) };
        ToolTip.SetTip(window, "Instrument window");
        window.Click += (_, _) => Run(() => Chains.OpenEditor(p, _studio.Plugins, _studio.Engine, _lane, i.Id));
        var remove = Icons.On(new Button { Padding = new Thickness(6, 2) }, "close", "Remove", 12);
        remove.Click += (_, _) => Run(() => { Chains.RemoveInstrument(p, _lane); return Task.CompletedTask; });
        var power = Icons.On(new ToggleButton { IsChecked = !i.Bypass, Padding = new Thickness(6, 2) }, "power", "On / off", 13);
        power.Click += (_, _) => Run(() => { Chains.InstrumentSettings(p, _lane, new ChainEndpoints.InstrumentSettings(null, null, null, null, !i.Bypass)); return Task.CompletedTask; });
        return new Border
        {
            Width = 240, Background = Look.RaisedBrush, CornerRadius = new CornerRadius(4), Padding = new Thickness(8), BorderBrush = Look.AccentBrush, BorderThickness = new Thickness(1),
            Child = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    new DockPanel { Children = { new Border { Child = remove, [DockPanel.DockProperty] = Dock.Right }, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { power, new TextBlock { Text = i.Name, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center } } } } },
                    window,
                    Look.Dim(LaneChain.Installed(i) ? i.Vendor : "Not installed on this computer", 11),
                },
            },
        };
    }

    private static Control Fixed(string name, string detail) => new Border
    {
        Width = 90, Background = Look.RaisedBrush, CornerRadius = new CornerRadius(4), Padding = new Thickness(8),
        Child = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { Look.Label(name, 12, FontWeight.SemiBold), Look.Dim(detail, 11) } },
    };

    /// <summary>A change to the chain, off the UI thread (the plug-in host may be asked), then the view is built again.</summary>
    private void Run(Func<Task> work) => _ = Task.Run(async () =>
    {
        try { await work(); }
        catch (Exception e) when (e is InvalidOperationException or PluginHostException or PluginHostCrashedException or IOException or ArgumentException)
        {
            _studio.Say(e.Message);
        }
        Dispatcher.UIThread.Post(() => { _studio.Changed(); _refresh(); });
    });

    private Control Panel(ChainDevice d, int index, int count)
    {
        var p = _studio.Project!;
        var power = Icons.On(new ToggleButton { IsChecked = !d.Bypass, Padding = new Thickness(6, 2) }, "power", "On / off", 13);
        ToolTip.SetTip(power, d.Bypass ? "Off: click to turn on" : "On: click to turn off");
        power.Click += (_, _) => Run(() => { Chains.ChangeDevice(p, _lane, d.Id, !d.Bypass, null, null); return Task.CompletedTask; });
        var left = Icons.On(new Button { IsEnabled = index > 0, Padding = new Thickness(6, 2) }, "chev-left", "Move left", 12);
        var right = Icons.On(new Button { IsEnabled = index < count - 1, Padding = new Thickness(6, 2) }, "chev-right", "Move right", 12);
        var remove = Icons.On(new Button { Padding = new Thickness(6, 2) }, "close", "Remove", 12);
        left.Click += (_, _) => Run(() => { Chains.ChangeDevice(p, _lane, d.Id, null, index - 1, null); return Task.CompletedTask; });
        right.Click += (_, _) => Run(() => { Chains.ChangeDevice(p, _lane, d.Id, null, index + 1, null); return Task.CompletedTask; });
        remove.Click += (_, _) => Run(() => { Chains.RemoveDevice(p, _lane, d.Id); return Task.CompletedTask; });
        var title = new DockPanel
        {
            Children =
            {
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, [DockPanel.DockProperty] = Dock.Right, Children = { left, right, remove } },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { power, new TextBlock { Text = d.Name, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 130 } } },
            },
        };
        var body = new StackPanel { Spacing = 4, Margin = new Thickness(0, 6, 0, 0) };
        if (LaneChain.IsNative(d)) body.Children.Add(NativeSettings(d));
        else if (!LaneChain.Installed(d)) body.Children.Add(new TextBlock { Text = "Not installed (skipped in export)", Foreground = Look.FlagBrush, TextWrapping = TextWrapping.Wrap });
        else
        {
            bool open = _studio.Plugins.IsOpen(PluginService.EditorKey(p.OutDir, _lane, d.Id));
            var window = new Button { Content = open ? "Window open" : "Open window" };
            window.Click += (_, _) => Run(() => Chains.OpenEditor(p, _studio.Plugins, _studio.Engine, _lane, d.Id));
            var parameters = new Button { Content = "Parameters…" };
            parameters.Click += (_, _) => _ = ShowParameters(d);
            var save = new Button { Content = "Save preset" };
            save.Click += (_, _) => Run(async () => { string file = await Chains.SavePreset(p, _studio.Plugins, _lane, d.Id, null); _studio.Say($"Preset saved: {Path.GetFileName(file)}", info: true, reveal: file); });
            var load = new Button { Content = "Load preset…" };
            load.Click += async (_, _) =>
            {
                if (TopLevel.GetTopLevel(this) is not { } top) return;
                var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Load a preset", FileTypeFilter = [new FilePickerFileType("VST3 preset") { Patterns = ["*.vstpreset"] }] });
                if (files.Count > 0 && files[0].TryGetLocalPath() is { } file) Run(() => Chains.LoadPreset(p, _studio.Plugins, _lane, d.Id, file));
            };
            body.Children.Add(window);
            body.Children.Add(parameters);
            body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { save, load } });
            body.Children.Add(Look.Dim(d.Vendor, 11));
        }
        return new Border
        {
            Width = 260, Background = d.Bypass ? Look.SunkenBrush : Look.RaisedBrush, CornerRadius = new CornerRadius(4), Padding = new Thickness(8),
            BorderBrush = Look.LineBrush, BorderThickness = new Thickness(1),
            Child = new StackPanel { Children = { title, body } },
        };
    }

    /// <summary>A built-in device's settings as fields (saved when one changes).</summary>
    private AutomationLinks? _links;

    /// <summary>
    /// A built-in device's settings as Live-style boxes (drag, Shift fine, double-click default). Each
    /// automatable one shows Live's dot when it has a curve on this lane (follows it while playing; a
    /// hand on it overrides it until right-click > Re-enable Automation); right-click > Show
    /// automation opens (or makes) its curve under the lane. On Main, one curve drives every lane.
    /// </summary>
    private Control NativeSettings(ChainDevice d)
    {
        var p = _studio.Project!;
        if (_links is null)
        {
            _links = new AutomationLinks(_studio, text => _studio.Say(text, info: true));
            void Follow(double t) => _links.Follow(t);
            AttachedToVisualTree += (_, _) => _timeline().PlayFrame += Follow;
            DetachedFromVisualTree += (_, _) => _timeline().PlayFrame -= Follow;
        }
        var json = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var panel = new StackPanel { Spacing = 4 };
        string state = d.State;
        void Save(string next) { state = next; Run(() => { Chains.ChangeDevice(p, _lane, d.Id, null, null, next); return Task.CompletedTask; }); }
        void Row(string label, Control box) => panel.Children.Add(new DockPanel { Children = { new Border { Child = box, [DockPanel.DockProperty] = Dock.Right }, Look.Dim(label) } });
        static string Text(double v) => Math.Abs(v) >= 100 ? v.ToString("0", System.Globalization.CultureInfo.InvariantCulture) : v.ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture);
        var file = _links.File();
        foreach (var x in NativeDevices.Parameters(d.Path))
        {
            string key = $"{d.Id}:{x.Id}";
            double value = NativeDevices.ValueOf(d.Path, d.State, x.Id);
            double perPixel = x.Switch ? 0.05 : (x.Max - x.Min) / 200;
            var box = new DragBox(value, x.Min, x.Max, x.Switch ? 0 : NativeDevices.ValueOf(d.Path, NativeDevices.DefaultState(d.Path), x.Id), perPixel,
                                  v => x.Switch ? (v >= 0.5 ? "On" : "Off") : Text(v), DragBox.PanFill,
                                  $"{x.Title}{(x.Units.Length > 0 ? $" ({x.Units})" : "")}")
                      { Width = 52, Switch = x.Switch };
            box.Committed += v => Save(NativeDevices.WithParameters(d.Path, state, new Dictionary<uint, double> { [x.Id] = x.Normalized(v) }));
            var show = new MenuItem { Header = "Show automation" };
            show.Click += (_, _) =>
            {
                var f = HSAssist.Core.Automation.AutomationFile.Load(AutomationEndpoints.PathOf(p));
                if (!f.HasDevice(_lane, key))
                {
                    double now = x.Normalized(NativeDevices.ValueOf(d.Path, state, x.Id));
                    f.SetDevice(_lane, key, new HSAssist.Core.Automation.DeviceCurve([new(0, now)], x.Switch ? 1 : HSAssist.Core.Automation.AutomationFile.DefaultDeviceStep, $"{d.Name}: {x.Title}", now));
                    f.Save(AutomationEndpoints.PathOf(p));
                    _studio.Changed();
                }
                _timeline().ShowDeviceAutomation(_lane, key);
                _refresh();
            };
            if (file.HasDevice(_lane, key))
                _links.Bind(box, _lane, HSAssist.Core.Automation.AutomationFile.DeviceKeyOf(_lane, key), $"{d.Name} {x.Title.ToLowerInvariant()}",
                            (f, t) => f.DeviceValuesAt(_lane, t).TryGetValue(key, out double n) ? x.Value(n) : null, show);
            else if (!_lane.StartsWith("group:", StringComparison.Ordinal)) box.ContextMenu = new ContextMenu { ItemsSource = new[] { show } };      // a group has no automation row
            Row($"{x.Title}{(x.Units.Length > 0 ? $" {x.Units}" : "")}", box);
        }
        if (d.Path == NativeDevices.LimiterPath)
        {
            var s = System.Text.Json.JsonSerializer.Deserialize<LimiterSettings>(d.State, json) ?? new LimiterSettings();
            var ahead = new DragBox(s.LookaheadMs, 0.1, 10, 1.5, 0.05, Text, DragBox.PanFill, "Look-ahead (ms)") { Width = 52 };
            ahead.Committed += v => Save(System.Text.Json.JsonSerializer.Serialize((System.Text.Json.JsonSerializer.Deserialize<LimiterSettings>(state, json) ?? s) with { LookaheadMs = Math.Round(v, 2) }, json));
            Row("Look-ahead ms", ahead);
            // Live: how far the limiter turned the sound down since the last status (while playing).
            var reduction = new TextBlock { FontFamily = Look.Mono, FontSize = 11, Text = "0.0", Foreground = Look.MutedBrush };
            void ShowReduction(HSAssist.Server.Playback.EngineStatus st) { if (st.Playing) reduction.Text = st.Meters.GetValueOrDefault($"gr:{_lane}/{d.Id}").ToString("0.0", System.Globalization.CultureInfo.InvariantCulture); }
            AttachedToVisualTree += (_, _) => _studio.StatusChanged += ShowReduction;
            DetachedFromVisualTree += (_, _) => _studio.StatusChanged -= ShowReduction;
            Row("Reduction dB", reduction);
        }
        return panel;
    }

    /// <summary>A plug-in's parameters in a window: search, set one (heard live), or A to automate it on the lane.</summary>
    private async Task ShowParameters(ChainDevice d)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || _studio.Project is not { } p) return;
        DeviceParametersResult result;
        try { result = await Task.Run(() => Chains.Parameters(p, _studio.Plugins, _studio.Engine, _lane, d.Id, null)); }
        catch (Exception e) when (e is InvalidOperationException or PluginHostException or PluginHostCrashedException) { _studio.Say(e.Message); return; }
        var search = new TextBox { PlaceholderText = "Search parameters" };
        var list = new StackPanel { Spacing = 2 };
        var automation = HSAssist.Core.Automation.AutomationFile.Load(AutomationEndpoints.PathOf(p));
        // Parameters with a curve, as in Live: a red dot, the slider follows the curve while playing; moving
        // the slider by hand overrides it (grey dot) until right-click > Re-enable Automation.
        var followed = new List<(Slider Slider, Avalonia.Controls.Shapes.Ellipse Dot, string Key)>();
        var curves = new AutomationLinks(_studio, text => _studio.Say(text, info: true));
        IBrush red = Look.RecordBrush, grey = Look.FaintBrush;
        bool IsOverridden(string key) => HSAssist.Core.Automation.AutomationFile.Load(AutomationEndpoints.PathOf(p)).Overridden.Contains(HSAssist.Core.Automation.AutomationFile.DeviceKeyOf(_lane, key));
        void Follow(double t)
        {
            if (followed.Count == 0) return;
            var values = curves.File().DeviceValuesAt(_lane, t);      // the file is looked at 4 times a second at most
            foreach (var (slider, dot, key) in followed)
                if (dot.Fill == red && values.TryGetValue(key, out double v) && !slider.IsPointerOver) slider.Value = v;
        }
        void Fill()
        {
            list.Children.Clear();
            followed.Clear();
            string q = search.Text ?? "";
            foreach (var parameter in result.Parameters.Where(x => q.Length == 0 || x.Title.Contains(q, StringComparison.OrdinalIgnoreCase)).Take(200))
            {
                var slider = new Slider { Minimum = 0, Maximum = 1, Value = parameter.Value, Width = 220 };
                var shown = new TextBlock { Text = parameter.Display, Width = 90, FontSize = 11, Foreground = Look.MutedBrush, VerticalAlignment = VerticalAlignment.Center };
                string key = $"{d.Id}:{parameter.Id}";
                bool curve = automation.Devices.GetValueOrDefault(_lane)?.ContainsKey(key) == true;
                var dot = new Avalonia.Controls.Shapes.Ellipse { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center, IsVisible = curve, Fill = curve && IsOverridden(key) ? grey : red };
                ToolTip.SetTip(dot, "Automated (grey: overridden)");
                if (curve) followed.Add((slider, dot, key));
                slider.PointerCaptureLost += async (_, _) =>
                {
                    if (dot.IsVisible && dot.Fill == red)
                    {
                        AutomationEndpoints.SetOverride(p, HSAssist.Core.Automation.AutomationFile.DeviceKeyOf(_lane, key), true);
                        dot.Fill = grey;
                        _studio.Say($"{d.Name} {parameter.Title}: automation overridden.", info: true);
                    }
                    try
                    {
                        result = await Task.Run(() => Chains.Parameters(p, _studio.Plugins, null, _lane, d.Id, new() { [parameter.Id] = slider.Value }));
                        shown.Text = result.Parameters.FirstOrDefault(x => x.Id == parameter.Id)?.Display ?? "";
                        _studio.Changed();
                    }
                    catch (Exception e) when (e is InvalidOperationException or PluginHostException or PluginHostCrashedException) { _studio.Say(e.Message); }
                };
                var automate = new ToggleButton { Content = "A", IsChecked = automation.Devices.GetValueOrDefault(_lane)?.ContainsKey(key) == true, IsEnabled = parameter.Automatable && !_lane.StartsWith("group:", StringComparison.Ordinal), Padding = new Thickness(6, 0) };
                ToolTip.SetTip(automate, "Automate");
                automate.Click += (_, _) =>
                {
                    var file = HSAssist.Core.Automation.AutomationFile.Load(AutomationEndpoints.PathOf(p));
                    if (file.Devices.GetValueOrDefault(_lane)?.ContainsKey(key) == true) return;
                    file.SetDevice(_lane, key, new HSAssist.Core.Automation.DeviceCurve([new(0, parameter.Value)], HSAssist.Core.Automation.AutomationFile.DefaultDeviceStep, $"{d.Name}: {parameter.Title}", parameter.Value));
                    file.Save(AutomationEndpoints.PathOf(p));
                    _studio.Changed();
                    _timeline().ShowDeviceAutomation(_lane, key);
                    dot.IsVisible = true;
                    dot.Fill = red;
                    followed.Add((slider, dot, key));
                };
                var row = new DockPanel
                {
                    Background = Brushes.Transparent,
                    Children =
                    {
                        new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, [DockPanel.DockProperty] = Dock.Right, Children = { dot, slider, shown, automate } },
                        new TextBlock { Text = parameter.Title, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis },
                    },
                };
                var reenable = new MenuItem { Header = "Re-enable Automation" };
                reenable.Click += (_, _) =>
                {
                    AutomationEndpoints.SetOverride(p, HSAssist.Core.Automation.AutomationFile.DeviceKeyOf(_lane, key), false);
                    dot.Fill = red;
                    _studio.Changed();
                };
                var menu = new ContextMenu { ItemsSource = new[] { reenable } };
                menu.Opening += (_, _) => reenable.IsEnabled = dot.IsVisible && dot.Fill == grey;
                row.ContextMenu = menu;
                list.Children.Add(row);
            }
        }
        search.TextChanged += (_, _) => Fill();
        Fill();
        var dialog = new Window
        {
            Title = $"{d.Name} · {_lane}", Width = 620, Height = 560, Background = Look.SurfaceBrush, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new DockPanel
            {
                Margin = new Thickness(12),
                Children =
                {
                    new StackPanel { [DockPanel.DockProperty] = Dock.Top, Spacing = 6, Children = { search, Look.Dim($"{result.Parameters.Count} parameters · latency {result.LatencySamples} samples{(result.Live ? " · the live instance" : "")}", 11) } },
                    new ScrollViewer { Content = list, Margin = new Thickness(0, 8, 0, 0) },
                },
            },
        };
        void Frame(double t) => Follow(t);
        _timeline().PlayFrame += Frame;
        try { await dialog.ShowDialog(owner); }
        finally { _timeline().PlayFrame -= Frame; }
    }
}
