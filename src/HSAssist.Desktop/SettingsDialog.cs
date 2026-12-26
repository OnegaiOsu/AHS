using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using HSAssist.Server;
using HSAssist.Plugins;
using HSAssist.Server.Playback;

namespace HSAssist.Desktop;

/// <summary>Audio output for live playback: driver, device and latency. Saved to settings.json; the output opens again with it at once.</summary>
public sealed class SettingsDialog : Window
{
    private static readonly (string Id, string Label)[] Drivers =
        [("wasapi", "WASAPI (shared)"), ("wasapi-exclusive", "WASAPI (exclusive)"), ("asio", "ASIO")];

    /// <summary>The pages in order, and showing one by name (the unattended check pictures each).</summary>
    internal List<string> PageNames { get; }
    internal Action<string> ShowPage { get; }

    public SettingsDialog(Studio studio)
    {
        Title = "Settings";
        Width = MinWidth = 760;       // fixed: its pages are laid out for this size
        Height = MinHeight = 480;
        CanResize = false;
        Background = Look.SurfaceBrush;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var settings = AppSettings.Load();
        OutputDevices devices;
        try { devices = NativeEngine.Devices(); }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException or PlatformNotSupportedException) { devices = new([], [], ""); }

        var driver = new ComboBox { ItemsSource = Drivers.Select(d => d.Label).ToList(), HorizontalAlignment = HorizontalAlignment.Stretch };
        driver.SelectedIndex = Math.Max(0, Array.FindIndex(Drivers, d => d.Id == settings.AudioDriver));
        var device = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        // Buffer size in frames, as DAWs set it (settings saved before had a latency in ms: 30 ms is 1440 at 48 kHz).
        int bufferNow = settings.AudioBufferFrames > 0 ? settings.AudioBufferFrames : 1 << (int)Math.Round(Math.Log2(Math.Max(64, settings.AudioLatencyMs * 48)));
        var buffer = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        var rate = new ComboBox { Width = 160 };
        var panel = new Button { Content = "ASIO control panel…" };
        var asioInfo = new TextBlock { FontSize = TextSize.Text, Foreground = Look.MutedBrush, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var asioRow = new StackPanel { Spacing = 6 };
        List<int> buffers = [], rates = [];
        bool panelUsed = false;
        int? RatePicked() => rate.SelectedIndex >= 0 && rate.SelectedIndex < rates.Count ? rates[rate.SelectedIndex] : null;
        int? BufferPicked() => buffer.SelectedIndex >= 0 && buffer.SelectedIndex < buffers.Count ? buffers[buffer.SelectedIndex] : null;
        bool Asio() => Drivers[driver.SelectedIndex].Id == "asio";
        string DeviceName()
        {
            var names = Asio() ? devices.Asio.ToList() : devices.Wasapi.Prepend("").ToList();
            return device.SelectedIndex >= 0 && device.SelectedIndex < names.Count ? names[device.SelectedIndex] : "";
        }
        // ASIO: 0 in both lists is "as the driver's own panel has it", what is used until something else is picked here.
        bool wasAsio = settings.AudioDriver == "asio";
        int wantRate = wasAsio ? settings.AudioSampleRate : 0, wantBuffer = wasAsio ? settings.AudioBufferFrames : 0;
        AsioInfo? driverNow = null;
        static string Ms(int frames, int hz) => $"{frames} samples ({frames * 1000.0 / hz:0.#} ms)";
        string SizeName(int frames, int hz) => frames > 0 ? Ms(frames, hz) : $"Driver's own: {Ms(driverNow?.BufferPreferred ?? 0, hz)}";
        int RateShown() => rate.SelectedIndex >= 0 && rate.SelectedIndex < rates.Count && rates[rate.SelectedIndex] is > 0 and var picked ? picked : driverNow?.CurrentRate is > 0 and var own ? own : 48000;
        void Fill(List<int> sizes, List<int> hzs, int pickRate, int pickBuffer)
        {
            // Emptied first: the rate's change below must not list the sizes of the driver before.
            buffers = [];
            rates = hzs;
            rate.ItemsSource = hzs.Select(r => r > 0 ? $"{r / 1000.0:0.#} kHz" : $"Driver's own: {(driverNow?.CurrentRate ?? 0) / 1000.0:0.#} kHz").ToList();
            rate.SelectedIndex = Math.Max(0, hzs.IndexOf(pickRate));
            buffers = sizes;
            buffer.ItemsSource = sizes.Select(f => SizeName(f, RateShown())).ToList();
            int pick = sizes.Contains(pickBuffer) ? pickBuffer : sizes.OrderBy(f => Math.Abs(f - pickBuffer)).FirstOrDefault();
            buffer.SelectedIndex = Math.Max(0, sizes.IndexOf(pick));
        }
        // After the driver's panel was used, what changed there is what is picked here.
        void ReadDriver(bool afterPanel = false)
        {
            asioRow.IsVisible = Asio();
            if (!Asio())
            {
                // WASAPI: its buffer is a request to Windows (shared mode rounds it to its own period).
                Fill([64, 128, 256, 512, 1024, 2048, 4096], [48000], 48000, bufferNow);
                rate.IsEnabled = false;
                return;
            }
            rate.IsEnabled = true;
            string name = DeviceName();
            if (name.Length == 0) { asioInfo.Text = "No ASIO driver installed."; return; }
            asioInfo.Text = "Reading the driver…";
            _ = Task.Run(() =>
            {
                try
                {
                    var info = studio.Engine.AsioInfo(name);
                    var sizes = new List<int>();
                    if (info.BufferGranularity == -1) for (int f = Math.Max(1, info.BufferMin); f <= info.BufferMax; f *= 2) sizes.Add(f);
                    else if (info.BufferGranularity > 0) for (int f = Math.Max(1, info.BufferMin); f <= info.BufferMax && sizes.Count < 64; f += info.BufferGranularity) sizes.Add(f);
                    else sizes.Add(info.BufferPreferred);
                    if (!sizes.Contains(info.BufferPreferred)) sizes.Add(info.BufferPreferred);
                    sizes.Sort();
                    sizes.Insert(0, 0);
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        if (!Asio() || DeviceName() != name) return;          // another one was picked while this was read
                        int pickRate = afterPanel && RatePicked() is { } r ? r : wantRate, pickBuffer = afterPanel && BufferPicked() is { } b ? b : wantBuffer;
                        if (afterPanel && driverNow is { } before && before.Driver == info.Driver)
                        {
                            if (pickRate > 0 && info.CurrentRate != before.CurrentRate) pickRate = info.CurrentRate;
                            if (pickBuffer > 0 && info.BufferPreferred != before.BufferPreferred) pickBuffer = info.BufferPreferred;
                        }
                        driverNow = info;
                        Fill(sizes, [0, .. info.SampleRates], pickRate, pickBuffer);
                        asioInfo.Text = $"Buffers {info.BufferMin} to {info.BufferMax}, driver's choice {info.BufferPreferred}, now {info.CurrentRate / 1000.0:0.#} kHz";
                    });
                }
                catch (Exception e) when (e is InvalidOperationException or PluginHostException or PluginHostCrashedException or TimeoutException)
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => asioInfo.Text = $"Could not read {name}: {e.Message}");
                }
            });
        }
        void Devices()
        {
            var names = Asio() ? devices.Asio.ToList() : devices.Wasapi.Prepend("").ToList();
            device.ItemsSource = names.Select(n => n == "" ? $"Default ({devices.DefaultWasapi})" : n).ToList();
            int at = names.IndexOf(settings.AudioDevice);
            device.SelectedIndex = at >= 0 ? at : 0;
            ReadDriver();
        }
        driver.SelectionChanged += (_, _) => Devices();
        device.SelectionChanged += (_, _) => { if (Asio()) ReadDriver(); };
        rate.SelectionChanged += (_, _) =>
        {
            if (rate.SelectedIndex < 0 || rate.SelectedIndex >= rates.Count || buffers.Count == 0) return;
            int keep = buffer.SelectedIndex;
            buffer.ItemsSource = buffers.Select(f => SizeName(f, RateShown())).ToList();
            buffer.SelectedIndex = keep;
        };
        panel.Click += (_, _) =>
        {
            string name = DeviceName();
            asioInfo.Text = "Driver panel open.";
            panelUsed = true;
            studio.Background(() => studio.Engine.ShowAsioPanel(name), "ASIO control panel");
        };
        // Back from the driver's panel: read what it was left at (reading it after a fixed moment came too early, and closed the panel).
        Activated += (_, _) =>
        {
            if (!panelUsed || !Asio()) return;
            panelUsed = false;
            ReadDriver(afterPanel: true);
        };
        ToolTip.SetTip(panel, "Driver settings");
        asioRow.Children.Add(Row("Sample rate", new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { rate, panel } }));
        asioRow.Children.Add(Row("", asioInfo));
        Devices();

        var save = new Button { Content = "Save", Classes = { "primary" } };
        var cancel = new Button { Content = "Cancel" };
        cancel.Click += (_, _) => Close();
        DialogKeys.Attach(this, enter: save);
        var songs = new TextBox { Text = settings.OsuSongsFolder ?? "", PlaceholderText = HSAssist.Osu.OsuInstall.SongsFolder() ?? "Not found" };
        var samples = new TextBox { Text = string.Join(Environment.NewLine, settings.SampleFolders), AcceptsReturn = true, Height = 96, PlaceholderText = "One per line" };
        var vst3 = new TextBox { Text = string.Join(Environment.NewLine, settings.Vst3Folders), AcceptsReturn = true, Height = 96, PlaceholderText = "One per line" };
        var offset = new NumericUpDown { Minimum = -200, Maximum = 500, Increment = 5, Value = (decimal)settings.RecordOffsetMs, FormatString = "0", Width = 160, HorizontalAlignment = HorizontalAlignment.Left };
        var theme = new ComboBox { ItemsSource = Palette.All.Select(t => t.Name).ToList(), Width = 160, SelectedIndex = Math.Max(0, Array.FindIndex(Palette.All, t => t.Id == settings.Theme)) };
        var tail = new NumericUpDown { Minimum = 0.25m, Maximum = 30, Increment = 0.25m, Value = (decimal)settings.TailCapSeconds, FormatString = "0.##", Width = 160, HorizontalAlignment = HorizontalAlignment.Left };
        var checkUpdates = new CheckBox { Content = "Check when AHS starts", IsChecked = settings.CheckUpdates };
        var songsField = new FolderField(songs, "The osu! Songs folder");
        var samplesField = new FolderField(samples, "A sample folder");
        var vst3Field = new FolderField(vst3, "A VST3 folder");
        save.Click += (_, _) =>
        {
            bool asio = Drivers[driver.SelectedIndex].Id == "asio";
            var names = asio ? devices.Asio.ToList() : devices.Wasapi.Prepend("").ToList();
            string chosen = device.SelectedIndex >= 0 && device.SelectedIndex < names.Count ? names[device.SelectedIndex] : "";
            static List<string> Lines(string? text) => (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            // A folder that is not there is said under its field, on the page that has it.
            string? wrong = null;
            foreach (var (field, page) in new[] { (songsField, "Folders"), (samplesField, "Folders"), (vst3Field, "Plug-ins") })
                if (!field.Check()) wrong ??= page;
            if (wrong is not null) { ShowPage!(wrong); return; }
            // Over the settings as they are now: a download that was started meanwhile is in them.
            (AppSettings.Load() with
            {
                AudioDriver = Drivers[driver.SelectedIndex].Id, AudioDevice = chosen, AudioBufferFrames = BufferPicked() ?? (asio ? wantBuffer : bufferNow),
                AudioSampleRate = asio ? RatePicked() ?? wantRate : settings.AudioSampleRate, Playback = "native",
                OsuSongsFolder = string.IsNullOrWhiteSpace(songs.Text) ? null : songs.Text.Trim(),
                SampleFolders = Lines(samples.Text), Vst3Folders = Lines(vst3.Text), TailCapSeconds = (double)(tail.Value ?? 5), RecordOffsetMs = (double)(offset.Value ?? 0),
                Theme = Palette.All[Math.Max(0, theme.SelectedIndex)].Id, CheckUpdates = checkUpdates.IsChecked == true,
            }).Save();
            studio.UseSampleFolders(Lines(samples.Text));
            bool restart = Palette.All[Math.Max(0, theme.SelectedIndex)] != Look.Theme;
            // The new output now, not at the next Play (what plays goes on).
            studio.Background(studio.Engine.ReopenOutput, "Audio output");
            studio.Say(restart ? "Saved. Restart AHS to apply." : "Saved.", info: true);
            Close();
        };

        // As Live's Preferences: the pages on the left, the chosen page's rows on the right, Save and Cancel below.
        Control Page(params Control[] rows)
        {
            var page = new StackPanel { Spacing = 10, Margin = new Thickness(20, 16, 20, 16) };
            foreach (var r in rows) page.Children.Add(r);
            return new ScrollViewer { Content = page };
        }
        var pages = new (string Name, Control Body)[]
        {
            ("Audio", Page(Heading("Live playback output"), Row("Driver", driver), Row("Device", device), Row("Buffer size", buffer), asioRow)),
            ("Plug-ins", Page(Heading("Plug-ins"), Row("VST3 folders", vst3Field, "The standard VST3 folder is always searched."), Row("Tail limit (s)", tail, "How long a render may ring after the sample."))),
            ("Folders", Page(Heading("Folders"), Row("osu! Songs", songsField), Row("Sample folders", samplesField))),
            ("Recording", Page(Heading("Recording"), Row("Tap offset (ms)", offset, "Taps land this much earlier."))),
            ("Look", Page(Heading("Look"), Row("Theme", theme, "Applies on restart."))),
            ("Components", ComponentsPage.Build(studio)),
            ("Updates", UpdatesPage.Build(studio, checkUpdates)),
            ("About", AboutPage.Build(studio)),
        };
        var body = new ContentControl();
        var nav = new ListBox
        {
            ItemsSource = pages.Select(x => x.Name).ToList(), Width = 150, Background = Look.BgBrush, BorderThickness = new Thickness(0),
            Padding = new Thickness(0, 8),
        };
        nav.SelectionChanged += (_, _) => body.Content = pages[Math.Max(0, nav.SelectedIndex)].Body;
        nav.SelectedIndex = 0;
        PageNames = pages.Select(x => x.Name).ToList();
        ShowPage = name => nav.SelectedIndex = PageNames.IndexOf(name);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        var where = new TextBlock { Text = AppSettings.FilePath, FontSize = TextSize.Text, Foreground = Look.MutedBrush, VerticalAlignment = VerticalAlignment.Center, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis };
        ToolTip.SetTip(where, AppSettings.FilePath);
        var footer = new DockPanel { Margin = new Thickness(16, 10) };
        DockPanel.SetDock(buttons, Dock.Right);
        footer.Children.Add(buttons);
        footer.Children.Add(where);
        var footerBar = new Border { Background = Look.SurfaceBrush, BorderBrush = Look.LineBrush, BorderThickness = new Thickness(0, 1, 0, 0), Child = footer };
        var navBar = new Border { BorderBrush = Look.LineBrush, BorderThickness = new Thickness(0, 0, 1, 0), Child = nav };
        var root = new DockPanel();
        DockPanel.SetDock(footerBar, Dock.Bottom);
        DockPanel.SetDock(navBar, Dock.Left);
        root.Children.Add(footerBar);
        root.Children.Add(navBar);
        root.Children.Add(body);
        Content = root;
    }

    /// <summary>A folder's text field (or one for several, a line each) with a Browse button, and what is wrong with it below.</summary>
    internal sealed class FolderField : StackPanel
    {
        private readonly TextBox _text;
        private readonly TextBlock _wrong = new() { FontSize = TextSize.Text, Foreground = Look.ErrorBrush, TextWrapping = Avalonia.Media.TextWrapping.Wrap, IsVisible = false };

        public FolderField(TextBox text, string title)
        {
            _text = text;
            Spacing = 3;
            var browse = new Button { Content = "Browse…", VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8, 0, 0, 0) };
            browse.Click += async (_, _) =>
            {
                if (TopLevel.GetTopLevel(this) is not { } top) return;
                var picked = await top.StorageProvider.OpenFolderPickerAsync(new Avalonia.Platform.Storage.FolderPickerOpenOptions { Title = title });
                if (picked.Count > 0 && Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(picked[0]) is { } folder) Put(folder);
            };
            var line = new DockPanel();
            DockPanel.SetDock(browse, Dock.Right);
            line.Children.Add(browse);
            line.Children.Add(text);
            Children.Add(line);
            Children.Add(_wrong);
            // Typing in it: what was said is about the text before.
            text.TextChanged += (_, _) => _wrong.IsVisible = false;
        }

        /// <summary>A folder picked: it replaces the one there, or is one more line.</summary>
        internal void Put(string folder)
        {
            if (!_text.AcceptsReturn) { _text.Text = folder; return; }
            var lines = Lines();
            if (!lines.Contains(folder, StringComparer.OrdinalIgnoreCase)) _text.Text = string.Join(Environment.NewLine, [.. lines, folder]);
        }

        internal List<string> Lines() => [.. (_text.Text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

        /// <summary>Whether every folder in it is there; says which are not.</summary>
        internal bool Check()
        {
            var missing = Lines().Where(f => !Directory.Exists(f)).ToList();
            _wrong.Text = missing.Count == 0 ? "" : $"No such folder: {string.Join(", ", missing)}";
            _wrong.IsVisible = missing.Count > 0;
            return missing.Count == 0;
        }
    }

    /// <summary>A page's title.</summary>
    internal static TextBlock Heading(string text) => new() { Text = text, FontSize = TextSize.Title, FontWeight = Avalonia.Media.FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 4) };

    /// <summary>One setting: its name in a fixed column, the control beside it, and an optional short note under the control.</summary>
    internal static Control Row(string label, Control control, string? note = null)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("140,*") };
        // Beside the first line of a control that can have more under it.
        bool top = note is not null || control is FolderField;
        var name = new TextBlock { Text = label, Foreground = Look.MutedBrush, FontSize = TextSize.Text, VerticalAlignment = top ? VerticalAlignment.Top : VerticalAlignment.Center, Margin = new Thickness(0, top ? 8 : 0, 8, 0) };
        grid.Children.Add(name);
        Control right = control;
        if (note is not null) right = new StackPanel { Spacing = 3, Children = { control, new TextBlock { Text = note, FontSize = TextSize.Text, Foreground = Look.MutedBrush, TextWrapping = Avalonia.Media.TextWrapping.Wrap } } };
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        return grid;
    }
}
