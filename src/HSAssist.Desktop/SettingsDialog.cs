using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using HSAssist.Server;
using HSAssist.Plugins;
using HSAssist.Server.Playback;

namespace HSAssist.Desktop;

/// <summary>Audio output for live playback: driver, device and latency. Saved to settings.json; the next Play uses it.</summary>
public sealed class SettingsDialog : Window
{
    private static readonly (string Id, string Label)[] Drivers =
        [("wasapi", "WASAPI (shared)"), ("wasapi-exclusive", "WASAPI (exclusive)"), ("asio", "ASIO")];

    public SettingsDialog(Studio studio)
    {
        Title = "Settings";
        Width = 600;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        Background = Look.SurfaceBrush;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var settings = AppSettings.Load();
        OutputDevices devices;
        try { devices = NativeEngine.Devices(); }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException) { devices = new([], [], ""); }

        var driver = new ComboBox { ItemsSource = Drivers.Select(d => d.Label).ToList(), HorizontalAlignment = HorizontalAlignment.Stretch };
        driver.SelectedIndex = Math.Max(0, Array.FindIndex(Drivers, d => d.Id == settings.AudioDriver));
        var device = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        // Buffer size in frames, as DAWs set it (settings saved before had a latency in ms: 30 ms is 1440 at 48 kHz).
        int bufferNow = settings.AudioBufferFrames > 0 ? settings.AudioBufferFrames : 1 << (int)Math.Round(Math.Log2(Math.Max(64, settings.AudioLatencyMs * 48)));
        var buffer = new ComboBox { Width = 200 };
        var rate = new ComboBox { Width = 200 };
        var panel = new Button { Content = "ASIO control panel…" };
        var asioInfo = Look.Dim("", 11);
        var asioRow = new StackPanel { Spacing = 6 };
        List<int> buffers = [], rates = [];
        bool Asio() => Drivers[driver.SelectedIndex].Id == "asio";
        string DeviceName()
        {
            var names = Asio() ? devices.Asio.ToList() : devices.Wasapi.Prepend("").ToList();
            return device.SelectedIndex >= 0 && device.SelectedIndex < names.Count ? names[device.SelectedIndex] : "";
        }
        static string Ms(int frames, int hz) => $"{frames} samples ({frames * 1000.0 / hz:0.#} ms)";
        void Fill(List<int> sizes, int preferred, List<int> hzs, int current)
        {
            buffers = sizes;
            int hz = rate.SelectedIndex >= 0 && rate.SelectedIndex < rates.Count ? rates[rate.SelectedIndex] : current > 0 ? current : 48000;
            rates = hzs;
            rate.ItemsSource = hzs.Select(r => $"{r / 1000.0:0.#} kHz").ToList();
            int want = settings.AudioSampleRate > 0 ? settings.AudioSampleRate : current > 0 ? current : 48000;
            rate.SelectedIndex = Math.Max(0, hzs.IndexOf(hzs.Contains(want) ? want : hzs.Contains(48000) ? 48000 : hzs.FirstOrDefault()));
            hz = rates.Count > 0 ? rates[Math.Max(0, rate.SelectedIndex)] : 48000;
            buffer.ItemsSource = sizes.Select(f => Ms(f, hz) + (f == preferred ? " · driver's choice" : "")).ToList();
            int pick = sizes.Contains(bufferNow) ? bufferNow : sizes.Contains(preferred) ? preferred : sizes.OrderBy(f => Math.Abs(f - bufferNow)).FirstOrDefault();
            buffer.SelectedIndex = Math.Max(0, sizes.IndexOf(pick));
        }
        void ReadDriver()
        {
            asioRow.IsVisible = Asio();
            if (!Asio())
            {
                // WASAPI: its buffer is a request to Windows (shared mode rounds it to its own period).
                Fill([64, 128, 256, 512, 1024, 2048, 4096], 0, [48000], 48000);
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
                    if (info.BufferGranularity == -1) for (int f = info.BufferMin; f <= info.BufferMax; f *= 2) sizes.Add(f);
                    else if (info.BufferGranularity > 0) for (int f = info.BufferMin; f <= info.BufferMax && sizes.Count < 64; f += info.BufferGranularity) sizes.Add(f);
                    else sizes.Add(info.BufferPreferred);
                    if (!sizes.Contains(info.BufferPreferred)) sizes.Add(info.BufferPreferred);
                    sizes.Sort();
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        Fill(sizes, info.BufferPreferred, [.. info.SampleRates], info.CurrentRate);
                        asioInfo.Text = $"{name}: buffers {info.BufferMin} to {info.BufferMax} samples, its choice {info.BufferPreferred}; now at {info.CurrentRate / 1000.0:0.#} kHz.";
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
            buffer.ItemsSource = buffers.Select(f => Ms(f, rates[rate.SelectedIndex])).ToList();
            buffer.SelectedIndex = keep;
        };
        panel.Click += (_, _) =>
        {
            string name = DeviceName();
            asioInfo.Text = "The driver's panel is open: change its buffer or clock there, then come back.";
            studio.Background(() => studio.Engine.ShowAsioPanel(name), "ASIO control panel");
            Avalonia.Threading.DispatcherTimer.RunOnce(ReadDriver, TimeSpan.FromSeconds(2));
        };
        ToolTip.SetTip(panel, "The driver's own settings window (buffer size, clock source, routing)");
        asioRow.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { new TextBlock { Text = "Sample rate", Width = 90, VerticalAlignment = VerticalAlignment.Center }, rate, panel } });
        asioRow.Children.Add(asioInfo);
        Devices();

        var save = new Button { Content = "Save", Classes = { "primary" } };
        var cancel = new Button { Content = "Cancel" };
        cancel.Click += (_, _) => Close();
        var songs = new TextBox { Text = settings.OsuSongsFolder ?? "", PlaceholderText = @"D:\Games\osu!\Songs" };
        var samples = new TextBox { Text = string.Join(Environment.NewLine, settings.SampleFolders), AcceptsReturn = true, Height = 70, PlaceholderText = "One folder per line (empty: the default library)" };
        var vst3 = new TextBox { Text = string.Join(Environment.NewLine, settings.Vst3Folders), AcceptsReturn = true, Height = 54, PlaceholderText = "Extra VST3 folders, one per line (the standard folder is always searched)" };
        var offset = new NumericUpDown { Minimum = -200, Maximum = 500, Increment = 5, Value = (decimal)settings.RecordOffsetMs, FormatString = "0", Width = 140, HorizontalAlignment = HorizontalAlignment.Left };
        var theme = new ComboBox { ItemsSource = Palette.All.Select(t => t.Name).ToList(), Width = 200, SelectedIndex = Math.Max(0, Array.FindIndex(Palette.All, t => t.Id == settings.Theme)) };
        var tail = new NumericUpDown { Minimum = 0.25m, Maximum = 30, Increment = 0.25m, Value = (decimal)settings.TailCapSeconds, FormatString = "0.##", Width = 140, HorizontalAlignment = HorizontalAlignment.Left };
        save.Click += (_, _) =>
        {
            bool asio = Drivers[driver.SelectedIndex].Id == "asio";
            var names = asio ? devices.Asio.ToList() : devices.Wasapi.Prepend("").ToList();
            string chosen = device.SelectedIndex >= 0 && device.SelectedIndex < names.Count ? names[device.SelectedIndex] : "";
            static List<string> Lines(string? text) => (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            var folders = Lines(samples.Text).Concat(Lines(vst3.Text)).Append(songs.Text?.Trim() ?? "").Where(f => f.Length > 0 && !Directory.Exists(f)).ToList();
            if (folders.Count > 0) { studio.Say($"No such folder: {string.Join(", ", folders)}"); return; }
            bool libraryChanged = !Lines(samples.Text).SequenceEqual(settings.SampleFolders);
            (settings with
            {
                AudioDriver = Drivers[driver.SelectedIndex].Id, AudioDevice = chosen, AudioBufferFrames = buffer.SelectedIndex >= 0 && buffer.SelectedIndex < buffers.Count ? buffers[buffer.SelectedIndex] : bufferNow,
                AudioSampleRate = Asio() && rate.SelectedIndex >= 0 && rate.SelectedIndex < rates.Count ? rates[rate.SelectedIndex] : settings.AudioSampleRate, Playback = "native",
                OsuSongsFolder = string.IsNullOrWhiteSpace(songs.Text) ? null : songs.Text.Trim(),
                SampleFolders = Lines(samples.Text), Vst3Folders = Lines(vst3.Text), TailCapSeconds = (double)(tail.Value ?? 5), RecordOffsetMs = (double)(offset.Value ?? 0),
                Theme = Palette.All[Math.Max(0, theme.SelectedIndex)].Id,
            }).Save();
            bool restart = libraryChanged || Palette.All[Math.Max(0, theme.SelectedIndex)] != Look.Theme;
            studio.Say(restart ? "Saved. Restart HSAssist to apply." : "Saved.", info: true);
            Close();
        };

        var form = new StackPanel { Spacing = 8, Margin = new Thickness(18) };
        form.Children.Add(Look.Label("Look", 15, Avalonia.Media.FontWeight.SemiBold));
        form.Children.Add(Look.Dim("Theme (applies on restart)"));
        form.Children.Add(theme);
        form.Children.Add(Look.Label("Live playback output", 15, Avalonia.Media.FontWeight.SemiBold));
        form.Children.Add(Look.Dim("Driver"));
        form.Children.Add(driver);
        form.Children.Add(Look.Dim("Device"));
        form.Children.Add(device);
        form.Children.Add(Look.Dim("Buffer size (smaller: less delay, more CPU)"));
        form.Children.Add(buffer);
        form.Children.Add(asioRow);
        form.Children.Add(Look.Label("Folders", 15, Avalonia.Media.FontWeight.SemiBold));
        form.Children.Add(Look.Dim("osu! Songs folder (the export's mapsets)"));
        form.Children.Add(songs);
        form.Children.Add(Look.Dim("Sample folders"));
        form.Children.Add(samples);
        form.Children.Add(Look.Dim("VST3 folders"));
        form.Children.Add(vst3);
        form.Children.Add(Look.Label("Recording", 15, Avalonia.Media.FontWeight.SemiBold));
        form.Children.Add(Look.Dim("Tap offset (ms): taps land this much earlier, for the keyboard's and your own delay"));
        form.Children.Add(offset);
        form.Children.Add(Look.Dim("Longest a plug-in render may ring after the sample (s)"));
        form.Children.Add(tail);
        form.Children.Add(Look.Dim($"Saved in {AppSettings.FilePath}", 11));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        form.Children.Add(buttons);
        Content = form;
    }
}
