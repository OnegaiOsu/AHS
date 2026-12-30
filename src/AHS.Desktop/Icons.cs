using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Shapes;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;

namespace HSAssist.Desktop;

/// <summary>
/// HSAssist's icon set, drawn for the design system: a 16-unit grid, 1.5 px round strokes in the text
/// colour. Transport shapes (play, stop, record, to start) and the fold arrows are filled. Letters stay
/// letters (S, C, T, lane numbers). An icon-only button keeps a tooltip that names it and its key.
/// </summary>
public static class Icons
{
    private sealed record Glyph(string Data, bool Filled);

    private static readonly Dictionary<string, Glyph> Glyphs = new()
    {
        ["play"] = new("M4.75 2.9v10.2a.6.6 0 0 0 .92.5l7.9-5.1a.6.6 0 0 0 0-1L5.67 2.4a.6.6 0 0 0-.92.5z", true),
        ["stop"] = new("M4.5 3.5h7a1 1 0 0 1 1 1v7a1 1 0 0 1-1 1h-7a1 1 0 0 1-1-1v-7a1 1 0 0 1 1-1z", true),
        ["record"] = new("M8 3.25a4.75 4.75 0 1 1 0 9.5a4.75 4.75 0 1 1 0-9.5z", true),
        ["to-start"] = new("M3 3.25h1.75v9.5H3z M13 3.6v8.8a.5.5 0 0 1-.8.4L6.3 8.4a.5.5 0 0 1 0-.8l5.9-4.4a.5.5 0 0 1 .8.4z", true),
        ["loop"] = new("M2.75 7.25V6.5a2 2 0 0 1 2-2h8 M11 2.5l2 2-2 2 M13.25 8.75v.75a2 2 0 0 1-2 2h-8 M5 13.5l-2-2 2-2", false),
        ["follow"] = new("M4.5 2.5v11 M7.5 8h6 M11 5.5l2.5 2.5-2.5 2.5", false),
        ["metronome"] = new("M6.1 2.5h3.8l2.85 11H3.25z M8 10.5l3.75-7 M5.5 10.5h5", false),
        ["count-in"] = new("M6.5 1.75h3 M8 9V6.25 M8 3.75a5.25 5.25 0 1 1 0 10.5a5.25 5.25 0 1 1 0-10.5z", false),
        ["quantise"] = new("M2.75 13.25h10.5 M4.5 13.25V9 M8 13.25V4 M11.5 13.25V7 M2.75 2.75h10.5", false),
        ["waveform"] = new("M2.5 7v2 M5 4.5v7 M7.5 2.5v11 M10 5v6 M12.5 6.25v3.5", false),
        ["undo"] = new("M5.5 3.75l-3 3 3 3 M2.5 6.75h7a3.25 3.25 0 0 1 0 6.5H7", false),
        ["redo"] = new("M10.5 3.75l3 3-3 3 M13.5 6.75h-7a3.25 3.25 0 0 0 0 6.5H9", false),
        ["settings"] = new("M2.5 4.75h6.25 M12.25 4.75h1.25 M2.5 11.25h1.25 M7.25 11.25h6.25 M10.5 3.25a1.5 1.5 0 1 1 0 3a1.5 1.5 0 1 1 0-3z M5.5 9.75a1.5 1.5 0 1 1 0 3a1.5 1.5 0 1 1 0-3z", false),
        ["export"] = new("M8 10V2.5 M5.25 5.25L8 2.5l2.75 2.75 M3 9.25v3.25a1 1 0 0 0 1 1h8a1 1 0 0 0 1-1V9.25", false),
        ["menu"] = new("M2.5 4.25h11 M2.5 8h11 M2.5 11.75h11", false),
        ["close"] = new("M4.25 4.25l7.5 7.5 M11.75 4.25l-7.5 7.5", false),
        ["power"] = new("M8 2.25v5 M4.75 4.5a4.75 4.75 0 1 0 6.5 0", false),
        ["chev-left"] = new("M10 3.5L5.5 8l4.5 4.5", false),
        ["chev-right"] = new("M6 3.5l4.5 4.5L6 12.5", false),
        ["chev-down"] = new("M3.5 6L8 10.5 12.5 6", false),
        ["fold-open"] = new("M3.5 5.5h9l-4.5 5.5z", true),
        ["fold-shut"] = new("M5.5 3.5l5.5 4.5-5.5 4.5z", true),
        ["minus"] = new("M3.5 8h9", false),
        ["plus"] = new("M8 3.5v9 M3.5 8h9", false),
        ["fit"] = new("M2.5 8h11 M5 5.5L2.5 8 5 10.5 M11 5.5l2.5 2.5-2.5 2.5", false),
        ["snap"] = new("M3.25 2.75h3V8a1.75 1.75 0 0 0 3.5 0V2.75h3V8a4.75 4.75 0 0 1-9.5 0z M3.25 5.5h3 M9.75 5.5h3", false),
        ["fold"] = new("M2.5 3.5h11 M2.5 12.5h11 M8 4.75v2.5 M6.5 6l1.5 1.5L9.5 6 M8 11.25v-2.5 M6.5 10L8 8.5 9.5 10", false),
        ["hear"] = new("M2.5 6.25v3.5h2.25l3.5 3V3.25l-3.5 3z M10.75 5.75a3 3 0 0 1 0 4.5 M12.75 3.75a5.75 5.75 0 0 1 0 8.5", false),
        ["draw"] = new("M3 13l.75-2.75 7.5-7.5a1.4 1.4 0 0 1 2 2l-7.5 7.5z M9.75 4.25l2 2", false),
        ["automation"] = new("M2.5 11.5l3.5-4.5 3 2.5 4.5-6 M6 7a1 1 0 1 1 0 .01 M9 9.5a1 1 0 1 1 0 .01", false),
        ["search"] = new("M7 2.75a4.25 4.25 0 1 1 0 8.5a4.25 4.25 0 1 1 0-8.5z M10.1 10.1l3.4 3.4", false),
        ["folder"] = new("M2.5 4.5a1 1 0 0 1 1-1h2.75l1.5 1.5h4.75a1 1 0 0 1 1 1v6.5a1 1 0 0 1-1 1h-9a1 1 0 0 1-1-1z", false),
        ["sample"] = new("M2.25 8h1.25 M5.25 5.5v5 M7.75 3v10 M10.25 5.75v4.5 M12.75 7v2", false),
        ["plugin"] = new("M5.75 2.5v3 M10.25 2.5v3 M3.75 5.5h8.5v1.75a4.25 4.25 0 0 1-8.5 0z M8 11.5v2", false),
        ["midi"] = new("M2.5 3.5h11v9h-11z M6.25 3.5v5 M9.75 3.5v5 M6.25 8.5v4 M9.75 8.5v4 M5.25 8.5h2 M8.75 8.5h2", false),
        ["chord"] = new("M4 4.5h6.5 M4 8h8.5 M4 11.5h5 M2.5 4.5h.01 M2.5 8h.01 M2.5 11.5h.01", false),
        ["warning"] = new("M8 2.5l6 10.75H2z M8 6.75v2.75 M8 11.25v.01", false),
        ["check"] = new("M3 8.5l3 3 7-7", false),
        ["window"] = new("M2.5 3.5h11v9h-11z M2.5 6.25h11", false),
        ["save"] = new("M8 2.5V10 M5.25 7.25L8 10l2.75-2.75 M3 9.25v3.25a1 1 0 0 0 1 1h8a1 1 0 0 0 1-1V9.25", false),
        ["timing"] = new("M2.75 3v10 M6.25 3v10 M9.75 3v10 M13.25 3v10 M1.75 8h12.5", false),
    };

    private static readonly Dictionary<string, Geometry> Parsed = new();

    public static IEnumerable<string> Names => Glyphs.Keys;

    /// <summary>
    /// The icon as a control, <paramref name="size"/> px square. Without a brush it follows the text colour of
    /// the button or presenter it sits in (so a lit toggle's icon lights with its label).
    /// </summary>
    public static Control Get(string name, double size = 16, IBrush? brush = null)
    {
        var glyph = Glyphs[name];
        if (!Parsed.TryGetValue(name, out var geometry)) Parsed[name] = geometry = Geometry.Parse(glyph.Data);
        var path = new Avalonia.Controls.Shapes.Path
        {
            Data = geometry,
            Width = 16, Height = 16,
            StrokeThickness = glyph.Filled ? 0 : 1.5,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
        };
        var colour = glyph.Filled ? Shape.FillProperty : Shape.StrokeProperty;
        if (brush is not null) path.SetValue(colour, brush);
        else path.Bind(colour, new Binding("Foreground") { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor) { AncestorType = typeof(ContentPresenter) }, FallbackValue = Look.InkBrush });
        Control result = Math.Abs(size - 16) < 0.01 ? path : new Viewbox { Width = size, Height = size, Child = path };
        result.HorizontalAlignment = HorizontalAlignment.Center;
        result.VerticalAlignment = VerticalAlignment.Center;
        return result;
    }

    /// <summary>The icon drawn at the origin, 16 px square, in a control that draws itself.</summary>
    internal static void Draw(DrawingContext context, string name, IBrush brush)
    {
        var glyph = Glyphs[name];
        if (!Parsed.TryGetValue(name, out var geometry)) Parsed[name] = geometry = Geometry.Parse(glyph.Data);
        context.DrawGeometry(glyph.Filled ? brush : null, glyph.Filled ? null : new Pen(brush, 1.5, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), geometry);
    }

    /// <summary>The pointer in Draw mode: the draw icon, light on a dark outline so it reads on any lane, pointing with its tip.</summary>
    internal static Avalonia.Input.Cursor Pencil => _pencil ??= MakePencil();
    private static Avalonia.Input.Cursor? _pencil;

    private static Avalonia.Input.Cursor MakePencil()
    {
        const int size = 32;
        const double scale = 1.5;
        var glyph = Glyphs["draw"];
        if (!Parsed.TryGetValue("draw", out var geometry)) Parsed["draw"] = geometry = Geometry.Parse(glyph.Data);
        using var picture = new Avalonia.Media.Imaging.RenderTargetBitmap(new Avalonia.PixelSize(size, size));
        using (var context = picture.CreateDrawingContext())
        using (context.PushTransform(Avalonia.Matrix.CreateScale(scale, scale)))
        {
            context.DrawGeometry(Brushes.Black, new Pen(Brushes.Black, 3.5, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), geometry);
            context.DrawGeometry(null, new Pen(Brushes.White, 1.5, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), geometry);
        }
        return new Avalonia.Input.Cursor(picture, new Avalonia.PixelPoint((int)(3 * scale), (int)(13 * scale)));
    }

    /// <summary>An icon and a label side by side, as a button's content.</summary>
    public static Control WithLabel(string name, string label, double size = 14) => new StackPanel
    {
        Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center,
        Children = { Get(name, size), new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center } },
    };

    /// <summary>Puts an icon on an icon-only button and names it in its tooltip (with the key, when it has one).</summary>
    public static T On<T>(T button, string name, string tip, double size = 14) where T : ContentControl
    {
        button.Content = Get(name, size);
        ToolTip.SetTip(button, tip);
        Avalonia.Automation.AutomationProperties.SetName(button, tip);
        return button;
    }
}
