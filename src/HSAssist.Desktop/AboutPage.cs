using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace HSAssist.Desktop;

/// <summary>Settings > About: the version, the licence, and the components and models HSAssist uses with theirs.</summary>
public static class AboutPage
{
    /// <summary>(component, licence): the same list as THIRD-PARTY-NOTICES.md, which holds the full texts.</summary>
    internal static readonly (string Name, string Licence)[] Components =
    [
        ("Avalonia, SkiaSharp, HarfBuzzSharp (the window and drawing)", "MIT"),
        ("ANGLE (rendering on Windows)", "BSD 3-clause"),
        ("ONNX Runtime (running the models)", "MIT"),
        ("NAudio, NLayer, NVorbis (audio)", "MIT"),
        ("NAudio.Vst3 (the plug-in host, patched copy)", "MIT"),
        ("DryWetMIDI (MIDI files)", "MIT"),
        ("Mapping_Tools.Core (osu! files)", "MIT"),
        ("Newtonsoft.Json, System.Numerics.Tensors", "MIT"),
        ("libsndfile, libogg, libvorbis (Ogg Vorbis hitsounds)", "LGPL 2.1 / BSD 3-clause"),
        ("HTDemucs drums model (shipped)", "MIT"),
        ("Beat This! beat tracker (shipped)", "MIT"),
        ("DrumSep MDX23C 6-stem model by aufr33 and jarredou (shipped)", "CC BY-NC-SA 4.0 (non-commercial, share-alike)"),
        ("BS-RoFormer SW model (optional pack)", "no stated licence: personal use, downloaded from its own repository"),
        ("NVIDIA CUDA and cuDNN (optional GPU pack)", "NVIDIA's licence terms"),
    ];

    public static string Version =>
        (Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.1.0").Split('+')[0];

    public static Control Build(Studio studio)
    {
        var page = new StackPanel { Spacing = 8, Margin = new Thickness(20, 16, 20, 16) };
        page.Children.Add(new TextBlock { Text = "AHS | Another Hitsound Software", FontSize = 18, FontWeight = FontWeight.SemiBold });
        page.Children.Add(new TextBlock { Text = $"Version {Version} (alpha)", Foreground = Look.MutedBrush, FontSize = 12 });
        page.Children.Add(new TextBlock
        {
            Text = "AHS is free software under the MIT licence. It is built on the components below, each under its own licence; "
                 + "the full texts are in THIRD-PARTY-NOTICES.md next to the program.",
            FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 6),
        });
        var folder = studio.State.Paths.InstallDir;
        if (studio.State.Paths.IsDevelopment && HSAssist.Core.Platform.AppPaths.FindRepository(folder) is { } repo) folder = repo;
        var open = new Button { Content = "Show the licence files", HorizontalAlignment = HorizontalAlignment.Left };
        open.Click += (_, _) => { try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true }); } catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { studio.Say(e.Message); } };
        page.Children.Add(open);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 10, 0, 0) };
        int row = 0;
        foreach (var (name, licence) in Components)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var n = new TextBlock { Text = name, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 16, 3) };
            var l = new TextBlock { Text = licence, FontSize = 12, Foreground = Look.MutedBrush, TextWrapping = TextWrapping.Wrap, MaxWidth = 260, Margin = new Thickness(0, 3) };
            Grid.SetRow(n, row); Grid.SetRow(l, row); Grid.SetColumn(l, 1);
            grid.Children.Add(n); grid.Children.Add(l);
            row++;
        }
        page.Children.Add(grid);
        return new ScrollViewer { Content = page };
    }
}
