using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using HSAssist.Server;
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
        var latency = new NumericUpDown { Minimum = 3, Maximum = 200, Increment = 1, Value = settings.AudioLatencyMs, FormatString = "0", HorizontalAlignment = HorizontalAlignment.Left, Width = 140 };
        void Devices()
        {
            bool asio = Drivers[driver.SelectedIndex].Id == "asio";
            var names = asio ? devices.Asio.ToList() : devices.Wasapi.Prepend("").ToList();
            device.ItemsSource = names.Select(n => n == "" ? $"Default ({devices.DefaultWasapi})" : n).ToList();
            int at = names.IndexOf(settings.AudioDevice);
            device.SelectedIndex = at >= 0 ? at : 0;
        }
        driver.SelectionChanged += (_, _) => Devices();
        Devices();

        var save = new Button { Content = "Save", Classes = { "primary" } };
        var cancel = new Button { Content = "Cancel" };
        cancel.Click += (_, _) => Close();
        var songs = new TextBox { Text = settings.OsuSongsFolder ?? "", PlaceholderText = @"D:\Games\osu!\Songs" };
        var samples = new TextBox { Text = string.Join(Environment.NewLine, settings.SampleFolders), AcceptsReturn = true, Height = 70, PlaceholderText = "One folder per line (empty: the default library)" };
        var vst3 = new TextBox { Text = string.Join(Environment.NewLine, settings.Vst3Folders), AcceptsReturn = true, Height = 54, PlaceholderText = "Extra VST3 folders, one per line (the standard folder is always searched)" };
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
                AudioDriver = Drivers[driver.SelectedIndex].Id, AudioDevice = chosen, AudioLatencyMs = (int)(latency.Value ?? 30), Playback = "native",
                OsuSongsFolder = string.IsNullOrWhiteSpace(songs.Text) ? null : songs.Text.Trim(),
                SampleFolders = Lines(samples.Text), Vst3Folders = Lines(vst3.Text), TailCapSeconds = (double)(tail.Value ?? 5),
            }).Save();
            studio.Say(libraryChanged ? "Settings saved; the sample folders are read when HSAssist starts again." : "Settings saved; the next Play uses the output.", info: true);
            Close();
        };

        var form = new StackPanel { Spacing = 8, Margin = new Thickness(18) };
        form.Children.Add(Look.Label("Live playback output", 15, Avalonia.Media.FontWeight.SemiBold));
        form.Children.Add(Look.Dim("Driver"));
        form.Children.Add(driver);
        form.Children.Add(Look.Dim("Device"));
        form.Children.Add(device);
        form.Children.Add(Look.Dim("Latency (ms; ASIO uses the driver's own buffer)"));
        form.Children.Add(latency);
        form.Children.Add(Look.Label("Folders", 15, Avalonia.Media.FontWeight.SemiBold));
        form.Children.Add(Look.Dim("osu! Songs folder (the export's mapsets)"));
        form.Children.Add(songs);
        form.Children.Add(Look.Dim("Sample folders"));
        form.Children.Add(samples);
        form.Children.Add(Look.Dim("VST3 folders"));
        form.Children.Add(vst3);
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
