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
    string KeyRoot, string KeyIn, string KeyInBlack, string KeyOut,
    string Field, string FieldLine, string Button, string ButtonHover, string Selected, string Playhead)
{
    /// <summary>The design system's Dark surfaces and blue, with text in a light tint of the blue.</summary>
    public static readonly Palette Dark = new("dark", "Dark", ThemeVariant.Dark,
        Bg: "#060606", Surface: "#121416", SurfaceRaised: "#1d1f23", SurfaceHover: "#272a2e", Sunken: "#090a0c", PadOff: "#161719", PadOffAlt: "#1c1e21",
        Line: "#24272a", LineStrong: "#6b7177", Ink: "#b9d2fe", InkMuted: "#9cb2d8", InkFaint: "#8596b5",
        Accent: "#82adfd", AccentHover: "#a1c5ff", AccentSoft: "#1d2d4c", OnAccent: "#0d0d0d",
        Flag: "#ffb245", FlagSoft: "#442e0f", Error: "#f9786a", ErrorSoft: "#47211e", Positive: "#65d3a7", PositiveSoft: "#18382b",
        Record: "#ef5146", Original: "#97a7b7", OnLane: "#0d0d0d",
        Groups: ["#699d9d", "#a68e6d", "#7b9c81", "#a288a7", "#8e8eb3", "#b28681"],
        KeyRoot: "#22304a", KeyIn: "#1d1f23", KeyInBlack: "#16181b", KeyOut: "#050506",
        Field: "#1b1d20", FieldLine: "#000000", Button: "#25282d", ButtonHover: "#30343a", Selected: "#7393cf", Playhead: "#f3f6ef");

    /// <summary>A lighter neutral grey with gold text and highlights, as Live's default look: the default. Doubt (flag) turns orange so it never reads as a highlight.</summary>
    public static readonly Palette Graphite = new("graphite", "Graphite", ThemeVariant.Dark,
        Bg: "#262626", Surface: "#313131", SurfaceRaised: "#3d3d3d", SurfaceHover: "#494949", Sunken: "#2a2a2a", PadOff: "#2e2e2e", PadOffAlt: "#343434",
        Line: "#1e1e1e", LineStrong: "#8a8a8a", Ink: "#f2cf94", InkMuted: "#c9ad7e", InkFaint: "#b09b78",
        Accent: "#f2b450", AccentHover: "#ffc76a", AccentSoft: "#574729", OnAccent: "#0d0d0d",
        Flag: "#ff7a45", FlagSoft: "#5a2f1e", Error: "#ff7b7b", ErrorSoft: "#5c2a2a", Positive: "#72dcb1", PositiveSoft: "#2c4a3d",
        Record: "#ff6b5f", Original: "#a7b3bf", OnLane: "#0d0d0d",
        Groups: ["#699d9d", "#a68e6d", "#7b9c81", "#a288a7", "#8e8eb3", "#b28681"],
        KeyRoot: "#5a4b2c", KeyIn: "#3a3a3a", KeyInBlack: "#333333", KeyOut: "#222222",
        Field: "#222222", FieldLine: "#0d0d0d", Button: "#1b1b1b", ButtonHover: "#292929", Selected: "#b9924f", Playhead: "#f0f0f0");

    public static readonly Palette[] All = [Dark, Graphite];

    /// <summary>The theme in the app settings (read once at start: a change applies on the next start).</summary>
    public static readonly Palette Current = Pick();

    private static Palette Pick()
    {
        var id = Environment.GetEnvironmentVariable("HSASSIST_THEME") is { Length: > 0 } own ? own : HSAssist.Server.AppSettings.Load().Theme;
        return All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) ?? Graphite;
    }
}

/// <summary>The app's text sizes. Every text has one of these, also what is drawn (a test looks for others).</summary>
public static class TextSize
{
    /// <summary>Titles of windows, pages and dialogs, and the bar and beat display: semibold.</summary>
    public const double Title = 15;
    /// <summary>Buttons, lists, fields, tick boxes and names; semibold for card titles and track names.</summary>
    public const double Body = 13;
    /// <summary>Labels, hints, messages and tooltips.</summary>
    public const double Text = 12;
    /// <summary>Only where room is short: track heads, rulers, notes and number boxes.</summary>
    public const double Small = 11;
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
    /// <summary>Black: text and icons on any fill of the accent (lit toggles, primary buttons, selected rows).</summary>
    public static readonly Color OnAccent = C(Theme.OnAccent);
    /// <summary>Form boxes (text, number and list boxes, ticks): a dark grey fill in a near-black border.</summary>
    public static readonly Color Field = C(Theme.Field), FieldLine = C(Theme.FieldLine);
    /// <summary>Buttons: as form boxes, a step darker, with round ends.</summary>
    public static readonly Color ButtonFill = C(Theme.Button), ButtonHover = C(Theme.ButtonHover);
    /// <summary>The selected row of a list or tree (its text is <see cref="OnAccent"/>).</summary>
    public static readonly Color Selected = C(Theme.Selected);
    /// <summary>Only what costs the user something: hits that are dropped, files that lose punch, a plug-in that is not heard.</summary>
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
    /// <summary>The playhead: near white, so it never reads as text, a selection or a curve.</summary>
    public static readonly Color Playhead = C(Theme.Playhead);
    /// <summary>Section and pattern group tints, A to F, reused in order.</summary>
    public static readonly Color[] Groups = Theme.Groups.Select(C).ToArray();
    public static Color Group(int index) => Groups[((index % Groups.Length) + Groups.Length) % Groups.Length];
    /// <summary>Meter segments: up to -12 dB, up to -3 dB, above.</summary>
    public static readonly Color MeterLow = Positive, MeterMid = Flag, MeterHot = Error;
    /// <summary>Piano roll rows with a key shown: the root, in the key (white and black keys), out of the key.</summary>
    public static readonly Color KeyRoot = C(Theme.KeyRoot), KeyIn = C(Theme.KeyIn), KeyInBlack = C(Theme.KeyInBlack), KeyOut = C(Theme.KeyOut);
    /// <summary>The piano roll's keyboard: white and black keys, as on a real keyboard in every theme.</summary>
    public static readonly Color KeyboardWhite = C("#d4d7db"), KeyboardBlack = C("#1b1c1e");

    /// <summary>
    /// The osu! editor's beat snap colours, by what part of a beat a line falls on (lazer's OsuColour, as
    /// BindableBeatDivisor picks them): the grid's lines carry them faintly, so a snap reads as it does in osu!.
    /// The darkest two (1/12, 1/16) are a step lighter here: at a grid line's strength they were not visible.
    /// </summary>
    public static readonly Color SnapBeat = C("#ffffff"), SnapHalf = C("#ed1121"), SnapThird = C("#8866ee"), SnapQuarter = C("#66ccff"), SnapSixth = C("#eeaa00"),
        SnapEighth = C("#ffcc22"), SnapTwelfth = C("#e07a1a"), SnapSixteenth = C("#7a58e0");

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
    /// lightness (OKLCH), light enough on every row for black text (<see cref="OnLane"/>). The last row is the muted one.
    /// </summary>
    public static readonly string[][] TrackColours =
    [
        ["#f19d9f", "#eca47f", "#ddae6c", "#c6b96b", "#a9c37b", "#8bc993", "#70ccae", "#5ecbcb", "#6ac5e8", "#8cbaf7", "#aab1f7", "#c6a7eb", "#e39ecc", "#b3b8be"],
        ["#fe9498", "#fe9a65", "#f2a618", "#d0b80e", "#a0c849", "#66d37a", "#04d6a8", "#0cd1d1", "#10cafd", "#86bafe", "#a9affe", "#cc9fff", "#fa8cd7", "#e8eaed"],
        ["#ffcccd", "#ffcfb7", "#f5d5ab", "#e4dcab", "#d1e3b4", "#bfe7c3", "#b0e9d4", "#a8e9e8", "#ade5fb", "#c4ddfe", "#d3d8fe", "#e5d1fe", "#f9cbe8", "#d4d7db"],
        ["#d3646b", "#cf6e37", "#bb7e05", "#9f8d05", "#799a2d", "#46a359", "#05a480", "#09a0a0", "#089ac3", "#4c8edf", "#7d80df", "#a074d0", "#c367a7", "#7c8188"],
        ["#af7475", "#ac785e", "#a18051", "#918751", "#7c8e5c", "#67936d", "#54957f", "#499494", "#5090a8", "#6788b3", "#7d81b3", "#917bab", "#a57494", "#858a91"],
    ];

    /// <summary>The last row before black text went on every colour: too dark for it, so shown as the row above (display only).</summary>
    private static readonly string[] DeepBefore =
        ["#873e42", "#844420", "#774f02", "#655904", "#4b6119", "#2a6736", "#046850", "#026565", "#04617c", "#2e598f", "#4e508e", "#654884", "#7c4069", "#4b4f55"];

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
        .Concat(DeepBefore.Select((hex, c) => (hex, TrackColours[4][c])))
        .GroupBy(x => x.hex, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Item2, StringComparer.OrdinalIgnoreCase);

    /// <summary>A saved track colour as shown: an old swatch becomes the new swatch in its spot, any other colour stays.</summary>
    public static string Shown(string hex) => OldToNew.TryGetValue(hex, out var now) ? now : hex;

    /// <summary>Text on a fill of this colour: black, but for a fill too dark to read it on.</summary>
    public static Color TextOn(Color fill)
    {
        var (r, g, b) = HSAssist.Server.TrackColours.TextOn((fill.R, fill.G, fill.B), (OnLane.R, OnLane.G, OnLane.B));
        return Color.FromRgb(r, g, b);
    }

    /// <summary>Over the row of a selected track: a touch of white, so its lane is lighter than its neighbours in every theme.</summary>
    public static readonly IBrush SelectedRow = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.FromArgb(24, 255, 255, 255));

    public static IBrush Brush(Color c) => new Avalonia.Media.Immutable.ImmutableSolidColorBrush(c);
    public static readonly IBrush BgBrush = Brush(Bg), SurfaceBrush = Brush(Surface), RaisedBrush = Brush(SurfaceRaised),
        HoverBrush = Brush(SurfaceHover), SunkenBrush = Brush(Sunken), LineBrush = Brush(Line), LineStrongBrush = Brush(LineStrong),
        InkBrush = Brush(Ink), MutedBrush = Brush(InkMuted), FaintBrush = Brush(InkFaint), AccentBrush = Brush(Accent),
        AccentSoftBrush = Brush(AccentSoft), OnAccentBrush = Brush(OnAccent), FlagBrush = Brush(Flag), ErrorBrush = Brush(Error),
        PositiveBrush = Brush(Positive), RecordBrush = Brush(Record), OriginalBrush = Brush(Original), OnLaneBrush = Brush(OnLane),
        FieldBrush = Brush(Field), FieldLineBrush = Brush(FieldLine), ButtonBrush = Brush(ButtonFill), ButtonHoverBrush = Brush(ButtonHover),
        SelectedBrush = Brush(Selected), PlayheadBrush = Brush(Playhead),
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
        // Fluent's own text colours: every control and popup writes in the theme's ink, unless something under it is lit.
        if (app.Styles.OfType<Avalonia.Themes.Fluent.FluentTheme>().FirstOrDefault() is { } fluent)
            fluent.Palettes[Theme.Variant] = new Avalonia.Themes.Fluent.ColorPaletteResources
            {
                Accent = Accent, BaseHigh = Ink, BaseMediumHigh = Ink, BaseMedium = InkMuted, BaseMediumLow = InkFaint,
            };
        foreach (var (key, brush) in new (string, IBrush)[]
                 {
                     ("ToolTipBackground", FieldBrush), ("ToolTipBorderBrush", FieldLineBrush), ("ToolTipForeground", InkBrush),
                     ("MenuFlyoutPresenterBackground", FieldBrush), ("MenuFlyoutPresenterBorderBrush", FieldLineBrush),
                     ("ComboBoxDropDownBackground", FieldBrush), ("ComboBoxDropDownBorderBrush", FieldLineBrush),
                     ("ComboBoxDropDownGlyphForeground", InkBrush), ("ComboBoxDropDownGlyphForegroundDisabled", FaintBrush),
                     ("TextControlSelectionHighlightColor", AccentSoftBrush),
                 })
            r[key] = brush;
        // Each kind of control, state by state (Fluent's names).
        void Set(string control, string part, string[] states, IBrush brush) { foreach (string s in states) r[$"{control}{part}{s}"] = brush; }
        string[] rest = ["", "PointerOver", "Pressed", "Focused", "Unfocused", "Disabled"], live = ["", "PointerOver", "Pressed", "Focused", "FocusedPressed"], off = ["Disabled"];
        string[] lit = ["", "PointerOver", "Pressed"];
        foreach (string box in new[] { "TextControl", "ComboBox", "RepeatButton" })
        {
            Set(box, "Background", rest, FieldBrush);
            Set(box, "BorderBrush", rest, FieldLineBrush);
            Set(box, "Foreground", live, InkBrush);
            Set(box, "Foreground", off, FaintBrush);
        }
        Set("RepeatButton", "Background", ["PointerOver"], ButtonHoverBrush);
        Set("ComboBox", "Background", ["PointerOver"], ButtonHoverBrush);
        Set("TextControl", "BorderBrush", ["Focused"], AccentBrush);
        Set("TextControl", "PlaceholderForeground", rest, MutedBrush);
        Set("ComboBox", "PlaceHolderForeground", rest, MutedBrush);
        foreach (string button in new[] { "Button", "ToggleButton" })
        {
            Set(button, "Background", rest, ButtonBrush);
            Set(button, "Background", ["PointerOver"], ButtonHoverBrush);
            Set(button, "BorderBrush", rest, FieldLineBrush);
            Set(button, "Foreground", live, InkBrush);
            Set(button, "Foreground", off, FaintBrush);
        }
        // Lit or selected: the accent with black on it, everywhere.
        Set("ToggleButton", "BackgroundChecked", lit, AccentBrush);
        Set("ToggleButton", "BackgroundChecked", ["PointerOver"], Brush(AccentHover));
        Set("ToggleButton", "BorderBrushChecked", lit, FieldLineBrush);
        Set("ToggleButton", "ForegroundChecked", lit, OnAccentBrush);
        Set("ToggleButton", "BackgroundChecked", off, AccentSoftBrush);
        Set("ToggleButton", "BorderBrushChecked", off, FieldLineBrush);
        Set("ToggleButton", "ForegroundChecked", off, MutedBrush);
        foreach (string row in new[] { "ComboBoxItem", "TreeViewItem" })
        {
            Set(row, "Foreground", lit, InkBrush);
            Set(row, "Background", ["PointerOver"], ButtonHoverBrush);
            Set(row, "BackgroundSelected", lit, SelectedBrush);
            Set(row, "ForegroundSelected", lit, OnAccentBrush);
        }
        foreach (string state in lit)
        {
            r[$"CheckBoxCheckBackgroundFillUnchecked{state}"] = FieldBrush;
            r[$"CheckBoxCheckBackgroundStrokeUnchecked{state}"] = FieldLineBrush;
            r[$"CheckBoxCheckBackgroundFillChecked{state}"] = AccentBrush;
            r[$"CheckBoxCheckBackgroundStrokeChecked{state}"] = FieldLineBrush;
            r[$"CheckBoxCheckGlyphForegroundChecked{state}"] = OnAccentBrush;
            r[$"RadioButtonOuterEllipseFill{state}"] = FieldBrush;
            r[$"RadioButtonOuterEllipseStroke{state}"] = FieldLineBrush;
            r[$"RadioButtonOuterEllipseCheckedFill{state}"] = AccentBrush;
            r[$"RadioButtonOuterEllipseCheckedStroke{state}"] = FieldLineBrush;
            r[$"RadioButtonCheckGlyphFill{state}"] = OnAccentBrush;
        }
        r["CheckBoxCheckBackgroundFillCheckedDisabled"] = AccentSoftBrush;
        r["CheckBoxCheckBackgroundStrokeCheckedDisabled"] = r["CheckBoxCheckBackgroundStrokeUncheckedDisabled"] = FieldLineBrush;
        r["CheckBoxCheckBackgroundFillUncheckedDisabled"] = FieldBrush;
        r["CheckBoxCheckGlyphForegroundCheckedDisabled"] = MutedBrush;
        r["TextControlPlaceholderOpacity"] = 0.8;
        // Everything that says no size of its own, and the tooltips.
        r["ControlContentThemeFontSize"] = TextSize.Body;
        r["ToolTipContentThemeFontSize"] = TextSize.Text;
        // Text takes its colour from what it sits in (ink; black on anything lit): no colour of its own here.
        app.Styles.Add(new Style(x => x.OfType<TextBlock>().Class("dim")) { Setters = { new Setter(TextBlock.ForegroundProperty, MutedBrush) } });
        app.Styles.Add(new Style(x => x.OfType<TextBlock>().Class("instrument")) { Setters = { new Setter(TextBlock.ForegroundProperty, MidiBrush) } });
        // In a selected row only the texts with a colour of their own are told to be black: plain text inherits it
        // from the row, and a row's tooltip (which hangs under the row too) keeps its gold on its dark box.
        foreach (string own in new[] { "dim", "instrument" })
        {
            app.Styles.Add(new Style(x => x.OfType<ListBoxItem>().Class(":selected").Descendant().OfType<TextBlock>().Class(own)) { Setters = { new Setter(TextBlock.ForegroundProperty, OnAccentBrush) } });
            app.Styles.Add(new Style(x => x.OfType<TreeViewItem>().Class(":selected").Class(":empty").Descendant().OfType<TextBlock>().Class(own)) { Setters = { new Setter(TextBlock.ForegroundProperty, OnAccentBrush) } });
        }
        app.Styles.Add(new Style(x => x.OfType<TreeViewItem>().Class(":selected").Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>()) { Setters = { new Setter(Avalonia.Controls.Presenters.ContentPresenter.ForegroundProperty, OnAccentBrush) } });
        foreach (string? state in new[] { null, ":pointerover", ":focus", ":pressed" })
            app.Styles.Add(new Style(x => (state is null ? x.OfType<ListBoxItem>().Class(":selected") : x.OfType<ListBoxItem>().Class(":selected").Class(state)).Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>())
            {
                Setters = { new Setter(Avalonia.Controls.Presenters.ContentPresenter.BackgroundProperty, SelectedBrush), new Setter(Avalonia.Controls.Presenters.ContentPresenter.ForegroundProperty, OnAccentBrush) },
            });
        // Menus, lists, flyouts and tooltips open in windows of their own: they take the UI size of what they belong to.
        app.Styles.Add(new Style(x => x.OfType<Avalonia.Controls.Primitives.Popup>()) { Setters = { new Setter(Avalonia.Controls.Primitives.Popup.InheritsTransformProperty, true) } });
        // Form boxes are square, buttons have round ends.
        app.Styles.Add(new Style(x => x.OfType<TextBox>()) { Setters = { new Setter(TextBox.CornerRadiusProperty, new CornerRadius(1)) } });
        app.Styles.Add(new Style(x => x.OfType<TextBox>().Class(":focus").Template().OfType<Border>().Name("PART_BorderElement")) { Setters = { new Setter(Border.BorderThicknessProperty, new Thickness(1)) } });
        app.Styles.Add(new Style(x => x.OfType<ComboBox>()) { Setters = { new Setter(ComboBox.CornerRadiusProperty, new CornerRadius(1)) } });
        app.Styles.Add(new Style(x => x.OfType<NumericUpDown>()) { Setters = { new Setter(NumericUpDown.CornerRadiusProperty, new CornerRadius(1)) } });
        app.Styles.Add(new Style(x => x.OfType<Button>())
        {
            Setters = { new Setter(Button.PaddingProperty, new Thickness(12, 4)), new Setter(Button.CornerRadiusProperty, new CornerRadius(14)), new Setter(Button.FontSizeProperty, TextSize.Body) },
        });
        app.Styles.Add(new Style(x => x.OfType<Avalonia.Controls.Primitives.ToggleButton>())
        {
            Setters = { new Setter(Button.PaddingProperty, new Thickness(12, 4)), new Setter(Button.CornerRadiusProperty, new CornerRadius(14)), new Setter(Button.FontSizeProperty, TextSize.Body) },
        });
        // "compact": a track head's controls (the theme's 32 px minimum squeezes a 22 px row).
        app.Styles.Add(new Style(x => x.Class("compact").Template().OfType<TextBox>())
        {
            Setters = { new Setter(Layoutable.MinHeightProperty, 0.0), new Setter(TextBox.PaddingProperty, new Thickness(4, 0)), new Setter(TextBox.FontSizeProperty, TextSize.Body), new Setter(TextBox.VerticalContentAlignmentProperty, Avalonia.Layout.VerticalAlignment.Center) },
        });
        app.Styles.Add(new Style(x => x.OfType<TextBox>().Class("compact"))
        {
            Setters = { new Setter(Layoutable.MinHeightProperty, 0.0), new Setter(TextBox.PaddingProperty, new Thickness(4, 0)), new Setter(TextBox.FontSizeProperty, TextSize.Body), new Setter(TextBox.VerticalContentAlignmentProperty, Avalonia.Layout.VerticalAlignment.Center) },
        });
        app.Styles.Add(new Style(x => x.OfType<ComboBox>().Class("compact"))
        {
            Setters = { new Setter(Layoutable.MinHeightProperty, 0.0), new Setter(ComboBox.PaddingProperty, new Thickness(6, 0)), new Setter(ComboBox.FontSizeProperty, TextSize.Body) },
        });
        // "compact" menus: the automation menus' rows, as low as their choosers' lists.
        app.Styles.Add(new Style(x => x.OfType<ContextMenu>().Class("compact").Descendant().OfType<MenuItem>())
        {
            Setters = { new Setter(Layoutable.MinHeightProperty, 0.0), new Setter(MenuItem.PaddingProperty, new Thickness(10, 2)), new Setter(MenuItem.FontSizeProperty, TextSize.Body) },
        });
        // The small searches of the choosers and the parameters: no heavy ring while typing.
        app.Styles.Add(new Style(x => x.OfType<TextBox>().Class("quiet").Class(":focus").Template().OfType<Border>().Name("PART_BorderElement"))
        {
            Setters = { new Setter(Border.BorderThicknessProperty, new Thickness(1)), new Setter(Border.BorderBrushProperty, MutedBrush), new Setter(Border.BackgroundProperty, FieldBrush) },
        });
        // Flat icon buttons in a device's title bar.
        app.Styles.Add(new Style(x => x.OfType<Button>().Class("flat"))
        {
            Setters = { new Setter(Button.BackgroundProperty, Brushes.Transparent), new Setter(Button.BorderThicknessProperty, new Thickness(0)), new Setter(Button.PaddingProperty, new Thickness(0)),
                        new Setter(Layoutable.WidthProperty, 19.0), new Setter(Layoutable.HeightProperty, 20.0), new Setter(Layoutable.MinHeightProperty, 0.0) },
        });
        app.Styles.Add(new Style(x => x.OfType<Button>().Class("flat").Class(":disabled").Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>())
        {
            Setters = { new Setter(Avalonia.Controls.Presenters.ContentPresenter.BackgroundProperty, Brushes.Transparent) },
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
        foreach (var (state, fill) in new[] { (":pointerover", Brush(AccentHover)), (":pressed", AccentBrush) })
            app.Styles.Add(new Style(x => x.OfType<Button>().Class("primary").Class(state).Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>())
            {
                Setters = { new Setter(Avalonia.Controls.Presenters.ContentPresenter.BackgroundProperty, fill), new Setter(Avalonia.Controls.Presenters.ContentPresenter.ForegroundProperty, OnAccentBrush) },
            });
    }

    /// <summary>What a number in the app means, for a flyout: a title (red when something is wrong), a few lines, and a button.</summary>
    public static Control Explained(string title, bool wrong, string[] lines, Control? button = null)
    {
        var stack = new StackPanel { Spacing = 6, MaxWidth = 340, Margin = new Thickness(4) };
        stack.Children.Add(new TextBlock { Text = title, FontSize = TextSize.Body, FontWeight = FontWeight.SemiBold, Foreground = wrong ? ErrorBrush : InkBrush });
        foreach (string line in lines) stack.Children.Add(new TextBlock { Text = line, FontSize = TextSize.Text, Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap });
        if (button is not null) { button.Margin = new Thickness(0, 4, 0, 0); stack.Children.Add(button); }
        return stack;
    }

    /// <summary>A label in the muted ink, for secondary text.</summary>
    public static TextBlock Dim(string text) => new() { Text = text, Classes = { "dim" }, FontSize = TextSize.Text, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };

    public static TextBlock Label(string text, FontWeight weight = FontWeight.Normal) =>
        new() { Text = text, FontSize = TextSize.Body, FontWeight = weight, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };

    /// <summary>The title of a window, a page or a dialog.</summary>
    public static TextBlock Title(string text) =>
        new() { Text = text, FontSize = TextSize.Title, FontWeight = FontWeight.SemiBold, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
}
