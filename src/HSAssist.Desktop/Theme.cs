using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace HSAssist.Desktop;

/// <summary>
/// The HSAssist design system's dark tokens (the same values as the web UI's index.css), as colours
/// and brushes, and the app-wide styles built from them.
/// </summary>
public static class Look
{
    public static readonly Color Bg = Color.Parse("#060606");
    public static readonly Color Surface = Color.Parse("#121416");
    public static readonly Color SurfaceRaised = Color.Parse("#1d1f23");
    public static readonly Color SurfaceHover = Color.Parse("#272a2e");
    public static readonly Color Sunken = Color.Parse("#090a0c");
    public static readonly Color Line = Color.Parse("#24272a");
    public static readonly Color LineStrong = Color.Parse("#6b7177");
    public static readonly Color Ink = Color.Parse("#f3f6ef");
    public static readonly Color InkMuted = Color.Parse("#b3b8be");
    public static readonly Color InkFaint = Color.Parse("#93979d");
    public static readonly Color Accent = Color.Parse("#82adfd");
    public static readonly Color AccentHover = Color.Parse("#a1c5ff");
    public static readonly Color AccentSoft = Color.Parse("#1d2d4c");
    public static readonly Color OnAccent = Color.Parse("#0a111f");
    public static readonly Color Flag = Color.Parse("#ffb245");
    public static readonly Color Error = Color.Parse("#f9786a");
    public static readonly Color Positive = Color.Parse("#65d3a7");

    public static IBrush Brush(Color c) => new Avalonia.Media.Immutable.ImmutableSolidColorBrush(c);
    public static readonly IBrush BgBrush = Brush(Bg), SurfaceBrush = Brush(Surface), RaisedBrush = Brush(SurfaceRaised),
        HoverBrush = Brush(SurfaceHover), SunkenBrush = Brush(Sunken), LineBrush = Brush(Line), LineStrongBrush = Brush(LineStrong),
        InkBrush = Brush(Ink), MutedBrush = Brush(InkMuted), FaintBrush = Brush(InkFaint), AccentBrush = Brush(Accent),
        AccentSoftBrush = Brush(AccentSoft), OnAccentBrush = Brush(OnAccent), FlagBrush = Brush(Flag), ErrorBrush = Brush(Error),
        PositiveBrush = Brush(Positive);

    public static readonly FontFamily Ui = new("Segoe UI"), Mono = new("Cascadia Mono, Consolas");

    /// <summary>Fluent's dark theme with the design system's colours over it.</summary>
    public static void Apply(Application app)
    {
        app.RequestedThemeVariant = ThemeVariant.Dark;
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
