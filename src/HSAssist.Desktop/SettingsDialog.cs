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
        Width = 520;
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
        save.Click += (_, _) =>
        {
            bool asio = Drivers[driver.SelectedIndex].Id == "asio";
            var names = asio ? devices.Asio.ToList() : devices.Wasapi.Prepend("").ToList();
            string chosen = device.SelectedIndex >= 0 && device.SelectedIndex < names.Count ? names[device.SelectedIndex] : "";
            (settings with { AudioDriver = Drivers[driver.SelectedIndex].Id, AudioDevice = chosen, AudioLatencyMs = (int)(latency.Value ?? 30), Playback = "native" }).Save();
            studio.Say("Audio settings saved; the next Play uses them.", info: true);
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
        form.Children.Add(Look.Dim($"Saved in {AppSettings.FilePath}", 11));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        form.Children.Add(buttons);
        Content = form;
    }
}
