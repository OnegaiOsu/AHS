using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace HSAssist.Desktop;

/// <summary>
/// One theme's colour values. Every theme has the same token names (the HSAssist design system's),
/// so the app switches theme by swapping values: <see cref="Graphite"/> (the default) is a lighter neutral
/// grey with gold highlights, <see cref="Dark"/> the design system as published (blue accent).
/// </summary>
public sealed record Palette(
    string Id, string Name, ThemeVariant Variant,
    string Bg, string Surface, string SurfaceRaised, string SurfaceHover, string Sunken, string PadOff, string PadOffAlt,
    string Line, string LineStrong, string Ink, string InkMuted, string InkFaint,
    string Accent, string AccentHover, string AccentSoft, string OnAccent,
    string Flag, string FlagSoft, string Error, string ErrorSoft, string Positive, string PositiveSoft,
    string Record, string Original, string OnLane, string[] Groups,
    string KeyRoot, string KeyIn, string KeyInBlack, string KeyOut)
{
    /// <summary>The design system's Dark tokens, unchanged.</summary>
    public static readonly Palette Dark = new("dark", "Dark", ThemeVariant.Dark,
        Bg: "#060606", Surface: "#121416", SurfaceRaised: "#1d1f23", SurfaceHover: "#272a2e", Sunken: "#090a0c", PadOff: "#161719", PadOffAlt: "#1c1e21",
        Line: "#24272a", LineStrong: "#6b7177", Ink: "#f3f6ef", InkMuted: "#b3b8be", InkFaint: "#93979d",
        Accent: "#82adfd", AccentHover: "#a1c5ff", AccentSoft: "#1d2d4c", OnAccent: "#0a111f",
        Flag: "#ffb245", FlagSoft: "#442e0f", Error: "#f9786a", ErrorSoft: "#47211e", Positive: "#65d3a7", PositiveSoft: "#18382b",
        Record: "#ef5146", Original: "#97a7b7", OnLane: "#0f1216",
        Groups: ["#164547", "#4d391e", "#29452f", "#49344e", "#3a3956", "#54332d"],
        KeyRoot: "#22304a", KeyIn: "#1d1f23", KeyInBlack: "#16181b", KeyOut: "#050506");

    /// <summary>A lighter neutral grey with gold highlights, as Live's default look: the default. Doubt (flag) turns orange so it never reads as a highlight.</summary>
    public static readonly Palette Graphite = new("graphite", "Graphite", ThemeVariant.Dark,
        Bg: "#262626", Surface: "#313131", SurfaceRaised: "#3d3d3d", SurfaceHover: "#494949", Sunken: "#2a2a2a", PadOff: "#2e2e2e", PadOffAlt: "#343434",
        Line: "#1e1e1e", LineStrong: "#8a8a8a", Ink: "#f0f0f0", InkMuted: "#c2c2c2", InkFaint: "#ababab",
        Accent: "#f2b450", AccentHover: "#ffc76a", AccentSoft: "#574729", OnAccent: "#1c1407",
        Flag: "#ff7a45", FlagSoft: "#5a2f1e", Error: "#ff7b7b", ErrorSoft: "#5c2a2a", Positive: "#72dcb1", PositiveSoft: "#2c4a3d",
        Record: "#ff6b5f", Original: "#a7b3bf", OnLane: "#0f1216",
        Groups: ["#2f5658", "#5e4a2e", "#3d5a43", "#5b4760", "#4b4a68", "#66453f"],
        KeyRoot: "#5a4b2c", KeyIn: "#3a3a3a", KeyInBlack: "#333333", KeyOut: "#222222");

    public static readonly Palette[] All = [Dark, Graphite];

    /// <summary>The theme in the app settings (read once at start: a change applies on the next start).</summary>
    public static readonly Palette Current = Pick();

    private static Palette Pick()
    {
        var id = Environment.GetEnvironmentVariable("HSASSIST_THEME") is { Length: > 0 } own ? own : HSAssist.Server.AppSettings.Load().Theme;
        return All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) ?? Graphite;
    }
}

/// <summary>
/// The HSAssist design system's tokens for the current theme, as colours and brushes, and the
/// app-wide styles built from them. New UI takes its colours from here, never from a hex value.
/// </summary>
public static class Look
{
    public static readonly Palette Theme = Palette.Current;
    private static Color C(string hex) => Color.Parse(hex);

    public static readonly Color Bg = C(Theme.Bg);
    public static readonly Color Surface = C(Theme.Surface);
    public static readonly Color SurfaceRaised = C(Theme.SurfaceRaised);
    public static readonly Color SurfaceHover = C(Theme.SurfaceHover);
    /// <summary>Wells that hold audio and steps: track lanes, the grid, waveforms.</summary>
    public static readonly Color Sunken = C(Theme.Sunken);
    /// <summary>Beat shading in a lane well (beats 1 and 3, then 2 and 4).</summary>
    public static readonly Color PadOff = C(Theme.PadOff), PadOffAlt = C(Theme.PadOffAlt);
    public static readonly Color Line = C(Theme.Line);
    public static readonly Color LineStrong = C(Theme.LineStrong);
    public static readonly Color Ink = C(Theme.Ink);
    public static readonly Color InkMuted = C(Theme.InkMuted);
    public static readonly Color InkFaint = C(Theme.InkFaint);
    public static readonly Color Accent = C(Theme.Accent);
    public static readonly Color AccentHover = C(Theme.AccentHover);
    public static readonly Color AccentSoft = C(Theme.AccentSoft);
    public static readonly Color OnAccent = C(Theme.OnAccent);
    /// <summary>Doubt and warnings only.</summary>
    public static readonly Color Flag = C(Theme.Flag), FlagSoft = C(Theme.FlagSoft);
    /// <summary>Something failed (always with an icon and words).</summary>
    public static readonly Color Error = C(Theme.Error), ErrorSoft = C(Theme.ErrorSoft);
    public static readonly Color Positive = C(Theme.Positive), PositiveSoft = C(Theme.PositiveSoft);
    /// <summary>Arm, Rec and what is being recorded (not a failure, so not <see cref="Error"/>).</summary>
    public static readonly Color Record = C(Theme.Record);
    /// <summary>The original audio: song and stem waveforms.</summary>
    public static readonly Color Original = C(Theme.Original);
    /// <summary>Text and marks on a lane, record or flag fill.</summary>
    public static readonly Color OnLane = C(Theme.OnLane);
    /// <summary>The playhead: ink, so it never reads as a selection.</summary>
    public static readonly Color Playhead = Ink;
    /// <summary>Section and pattern group tints, A to F, reused in order.</summary>
    public static readonly Color[] Groups = Theme.Groups.Select(C).ToArray();
    public static Color Group(int index) => Groups[((index % Groups.Length) + Groups.Length) % Groups.Length];
    /// <summary>Meter segments: up to -12 dB, up to -3 dB, above.</summary>
    public static readonly Color MeterLow = Positive, MeterMid = Flag, MeterHot = Error;
    /// <summary>Piano roll rows with a key shown: the root, in the key (white and black keys), out of the key.</summary>
    public static readonly Color KeyRoot = C(Theme.KeyRoot), KeyIn = C(Theme.KeyIn), KeyInBlack = C(Theme.KeyInBlack), KeyOut = C(Theme.KeyOut);
    /// <summary>The piano roll's keyboard: white and black keys, as on a real keyboard in every theme.</summary>
    public static readonly Color KeyboardWhite = C("#d4d7db"), KeyboardBlack = C("#1b1c1e");

    /// <summary>A MIDI track's colour (violet: neither theme's accent, so a track never reads as selected).</summary>
    public static readonly Color MidiDefault = C("#c6a7eb");
    public static readonly IBrush MidiBrush = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(MidiDefault);

    /// <summary>The design system's lane colours, the default of a new lane by its type.</summary>
    public static readonly IReadOnlyDictionary<string, Color> LaneDefaults = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase)
    {
        ["kick"] = C("#e1897e"), ["snare"] = C("#dd90ae"), ["clap"] = C("#c892ca"), ["hat"] = C("#84c485"), ["openhat"] = C("#bbcf7c"),
        ["tom"] = C("#b096d9"), ["crash"] = C("#7eccdc"), ["ride"] = C("#60bdb5"), ["perc"] = C("#a9b48f"),
    };

    /// <summary>
    /// The track colour picker: 5 rows of 14 in Live's hue order (rose to magenta, then grey), each row one
    /// lightness (OKLCH) so clip names stay readable: <see cref="OnLane"/> text on the first four rows, ink on the last.
    /// </summary>
    public static readonly string[][] TrackColours =
    [
        ["#f19d9f", "#eca47f", "#ddae6c", "#c6b96b", "#a9c37b", "#8bc993", "#70ccae", "#5ecbcb", "#6ac5e8", "#8cbaf7", "#aab1f7", "#c6a7eb", "#e39ecc", "#b3b8be"],
        ["#fe9498", "#fe9a65", "#f2a618", "#d0b80e", "#a0c849", "#66d37a", "#04d6a8", "#0cd1d1", "#10cafd", "#86bafe", "#a9affe", "#cc9fff", "#fa8cd7", "#e8eaed"],
        ["#ffcccd", "#ffcfb7", "#f5d5ab", "#e4dcab", "#d1e3b4", "#bfe7c3", "#b0e9d4", "#a8e9e8", "#ade5fb", "#c4ddfe", "#d3d8fe", "#e5d1fe", "#f9cbe8", "#d4d7db"],
        ["#d3646b", "#cf6e37", "#bb7e05", "#9f8d05", "#799a2d", "#46a359", "#05a480", "#09a0a0", "#089ac3", "#4c8edf", "#7d80df", "#a074d0", "#c367a7", "#7c8188"],
        ["#873e42", "#844420", "#774f02", "#655904", "#4b6119", "#2a6736", "#046850", "#026565", "#04617c", "#2e598f", "#4e508e", "#654884", "#7c4069", "#4b4f55"],
    ];

    /// <summary>
    /// The swatches of the picker before HSAssist's own (Live's 5 x 14, same layout): a lane coloured with one
    /// shows the new swatch in the same spot. Display only: the project keeps the colour it saved.
    /// </summary>
    private static readonly string[][] OldSwatches =
    [
        ["#FF94A6", "#FFA529", "#CC9927", "#F7F47C", "#BFFB00", "#1AFF2F", "#25FFA8", "#5CFFE8", "#8BC5FF", "#5480E4", "#92A7FF", "#D86CE4", "#E553A0", "#FFFFFF"],
        ["#FF3636", "#F66C03", "#99724B", "#FFF034", "#87FF67", "#3DC300", "#00BFAF", "#19E9FF", "#10A4EE", "#007DC0", "#886CE4", "#B677C6", "#FF39D4", "#D0D0D0"],
        ["#E2675A", "#FFA374", "#D3AD71", "#EDFFAE", "#D2E498", "#BAD074", "#9BC48D", "#D4FDE1", "#CDF1F8", "#B9C1E3", "#CDBBE4", "#AE98E5", "#E5DCE1", "#A9A9A9"],
        ["#C6928B", "#B78256", "#99836A", "#BFBA69", "#A6BE00", "#7DB04D", "#88C2BA", "#9BB3C4", "#85A5C2", "#8393CC", "#A595B5", "#BF9FBE", "#BC7196", "#7B7B7B"],
        ["#AF3333", "#A95131", "#724F41", "#DBC300", "#85961F", "#539F31", "#0A9C8E", "#236384", "#1A2F96", "#2F52A2", "#624BAD", "#A34BAD", "#CC2E6E", "#3C3C3C"],
    ];
    private static readonly Dictionary<string, string> OldToNew = OldSwatches
        .SelectMany((row, r) => row.Select((hex, c) => (hex, TrackColours[r][c])))
        .GroupBy(x => x.hex, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Item2, StringComparer.OrdinalIgnoreCase);

    /// <summary>A saved track colour as shown: an old swatch becomes the new swatch in its spot, any other colour stays.</summary>
    public static string Shown(string hex) => OldToNew.TryGetValue(hex, out var now) ? now : hex;

    /// <summary>Text on a fill of this colour: dark on light fills, ink on dark ones.</summary>
    public static Color TextOn(Color fill) => 0.2126 * Lin(fill.R) + 0.7152 * Lin(fill.G) + 0.0722 * Lin(fill.B) > 0.18 ? OnLane : C("#f3f6ef");
    private static double Lin(byte v) { var x = v / 255.0; return x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4); }

    public static IBrush Brush(Color c) => new Avalonia.Media.Immutable.ImmutableSolidColorBrush(c);
    public static readonly IBrush BgBrush = Brush(Bg), SurfaceBrush = Brush(Surface), RaisedBrush = Brush(SurfaceRaised),
        HoverBrush = Brush(SurfaceHover), SunkenBrush = Brush(Sunken), LineBrush = Brush(Line), LineStrongBrush = Brush(LineStrong),
        InkBrush = Brush(Ink), MutedBrush = Brush(InkMuted), FaintBrush = Brush(InkFaint), AccentBrush = Brush(Accent),
        AccentSoftBrush = Brush(AccentSoft), OnAccentBrush = Brush(OnAccent), FlagBrush = Brush(Flag), ErrorBrush = Brush(Error),
        PositiveBrush = Brush(Positive), RecordBrush = Brush(Record), OriginalBrush = Brush(Original), OnLaneBrush = Brush(OnLane),
        MeterLowBrush = Brush(MeterLow), MeterMidBrush = Brush(MeterMid), MeterHotBrush = Brush(MeterHot);

    public static readonly FontFamily Ui = new("Segoe UI"), Mono = new("Cascadia Mono, Consolas");

    /// <summary>Fluent's theme with the design system's colours over it.</summary>
    public static void Apply(Application app)
    {
        app.RequestedThemeVariant = Theme.Variant;
        var r = app.Resources;
        r["SystemAccentColor"] = Accent;
        r["SystemAccentColorLight1"] = AccentHover;
        r["SystemAccentColorDark1"] = Accent;
        foreach (var (key, brush) in new (string, IBrush)[]
                 {
                     ("ButtonBackground", RaisedBrush), ("ButtonBackgroundPointerOver", HoverBrush), ("ButtonBackgroundPressed", SunkenBrush),
                     ("ButtonForeground", InkBrush), ("ButtonForegroundPointerOver", InkBrush), ("ButtonForegroundPressed", InkBrush),
                     ("ButtonBorderBrush", LineBrush), ("ButtonBorderBrushPointerOver", LineStrongBrush),
                     ("ToggleButtonBackground", RaisedBrush), ("ToggleButtonBackgroundPointerOver", HoverBrush),
                     ("ToggleButtonBackgroundChecked", AccentSoftBrush), ("ToggleButtonBackgroundCheckedPointerOver", AccentSoftBrush),
                     ("ToggleButtonForegroundChecked", AccentBrush), ("ToggleButtonForegroundCheckedPointerOver", AccentBrush),
                     ("ListBoxItemBackgroundPointerOver", HoverBrush), ("ListBoxItemBackgroundSelected", AccentSoftBrush),
                     ("ListBoxItemBackgroundSelectedPointerOver", AccentSoftBrush),
                 })
            r[key] = brush;
        app.Styles.Add(new Style(x => x.OfType<TextBlock>()) { Setters = { new Setter(TextBlock.ForegroundProperty, InkBrush) } });
        app.Styles.Add(new Style(x => x.OfType<Button>())
        {
            Setters = { new Setter(Button.PaddingProperty, new Thickness(10, 4)), new Setter(Button.CornerRadiusProperty, new CornerRadius(4)), new Setter(Button.FontSizeProperty, 13.0) },
        });
        // "compact": a track head's controls (the theme's 32 px minimum squeezes a 22 px row).
        app.Styles.Add(new Style(x => x.Class("compact").Template().OfType<TextBox>())
        {
            Setters = { new Setter(Layoutable.MinHeightProperty, 0.0), new Setter(TextBox.PaddingProperty, new Thickness(4, 0)), new Setter(TextBox.FontSizeProperty, 11.0), new Setter(TextBox.VerticalContentAlignmentProperty, Avalonia.Layout.VerticalAlignment.Center) },
        });
        app.Styles.Add(new Style(x => x.OfType<TextBox>().Class("compact"))
        {
            Setters = { new Setter(Layoutable.MinHeightProperty, 0.0), new Setter(TextBox.PaddingProperty, new Thickness(4, 0)), new Setter(TextBox.FontSizeProperty, 11.0), new Setter(TextBox.VerticalContentAlignmentProperty, Avalonia.Layout.VerticalAlignment.Center) },
        });
        app.Styles.Add(new Style(x => x.OfType<ComboBox>().Class("compact"))
        {
            Setters = { new Setter(Layoutable.MinHeightProperty, 0.0), new Setter(ComboBox.PaddingProperty, new Thickness(6, 0)), new Setter(ComboBox.FontSizeProperty, 11.0) },
        });
        // Loop lights solid (the design system's transport fills); Rec lights red, and fills red while recording.
        app.Styles.Add(new Style(x => x.OfType<Avalonia.Controls.Primitives.ToggleButton>().Class("solid").Class(":checked").Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>())
        {
            Setters = { new Setter(Avalonia.Controls.Presenters.ContentPresenter.BackgroundProperty, AccentBrush), new Setter(Avalonia.Controls.Presenters.ContentPresenter.ForegroundProperty, OnAccentBrush), new Setter(Avalonia.Controls.Presenters.ContentPresenter.BorderBrushProperty, AccentBrush) },
        });
        app.Styles.Add(new Style(x => x.OfType<Avalonia.Controls.Primitives.ToggleButton>().Class("rec").Class(":checked").Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>())
        {
            Setters = { new Setter(Avalonia.Controls.Presenters.ContentPresenter.BackgroundProperty, Brush(Color.FromArgb(70, Record.R, Record.G, Record.B))), new Setter(Avalonia.Controls.Presenters.ContentPresenter.BorderBrushProperty, RecordBrush) },
        });
        app.Styles.Add(new Style(x => x.OfType<Avalonia.Controls.Primitives.ToggleButton>().Class("recording").Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>())
        {
            Setters = { new Setter(Avalonia.Controls.Presenters.ContentPresenter.BackgroundProperty, RecordBrush), new Setter(Avalonia.Controls.Presenters.ContentPresenter.BorderBrushProperty, RecordBrush) },
        });
        app.Styles.Add(new Style(x => x.OfType<Button>().Class("primary"))
        {
            Setters = { new Setter(Button.BackgroundProperty, AccentBrush), new Setter(Button.ForegroundProperty, OnAccentBrush) },
        });
    }

    /// <summary>A label in the muted ink, for secondary text.</summary>
    public static TextBlock Dim(string text, double size = 12) => new() { Text = text, Foreground = MutedBrush, FontSize = size, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };

    public static TextBlock Label(string text, double size = 13, FontWeight weight = FontWeight.Normal) =>
        new() { Text = text, FontSize = size, FontWeight = weight, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
}
