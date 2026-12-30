using Avalonia.Media;

namespace HSAssist.Desktop;

/// <summary>
/// Colours made from others, so that they can be seen on a theme's grounds. A colour gets darker or lighter in OKLab, where its hue
/// stays what the eye calls the same.
/// </summary>
public static class Shades
{
    public static double Contrast(Color a, Color b) => HSAssist.Server.TrackColours.Contrast((a.R, a.G, a.B), (b.R, b.G, b.B));

    /// <summary>The colour with another lightness (0 to 1), its chroma <paramref name="chroma"/> times as strong, or as strong as a screen can show there.</summary>
    public static Color At(Color c, double lightness, double chroma = 1)
    {
        var (_, a, b) = Lab(c);
        lightness = Math.Clamp(lightness, 0, 1);
        for (double k = chroma; ; k -= 0.02)
            if (Rgb(lightness, a * Math.Max(0, k), b * Math.Max(0, k)) is var (r, g, bl) && (k <= 0 || new[] { r, g, bl }.All(v => v is >= -0.0005 and <= 1.0005)))
                return Color.FromRgb(Byte(r), Byte(g), Byte(bl));
    }

    /// <summary>A text's colour, darker or lighter by as much as it takes to read it (4.5 to 1) on each of these grounds.</summary>
    /// <param name="darker">On a light theme.</param>
    public static Color Readable(Color c, bool darker, params ReadOnlySpan<Color> on)
    {
        for (double lightness = Lightness(c); ; lightness += darker ? -0.01 : 0.01)
        {
            bool reads = true;
            foreach (var ground in on) reads &= Contrast(c, ground) >= 4.5;
            if (reads || lightness is <= 0 or >= 1) return c;
            c = At(c, lightness);
        }
    }

    /// <summary>How light a colour looks: 0 black, 1 white.</summary>
    public static double Lightness(Color c) => Lab(c).L;

    /// <summary>How far apart two colours look: from about 0.02 on they are told apart side by side.</summary>
    public static double Distance(Color x, Color y)
    {
        var (a, b) = (Lab(x), Lab(y));
        return Math.Sqrt((a.L - b.L) * (a.L - b.L) + (a.A - b.A) * (a.A - b.A) + (a.B - b.B) * (a.B - b.B));
    }

    private static (double L, double A, double B) Lab(Color c)
    {
        double r = Linear(c.R), g = Linear(c.G), b = Linear(c.B);
        double l = Math.Cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b), m = Math.Cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b),
               s = Math.Cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b);
        return (0.2104542553 * l + 0.793617785 * m - 0.0040720468 * s, 1.9779984951 * l - 2.428592205 * m + 0.4505937099 * s, 0.0259040371 * l + 0.7827717662 * m - 0.808675766 * s);
    }

    private static (double R, double G, double B) Rgb(double lightness, double a, double b)
    {
        static double Cube(double x) => x * x * x;
        double l = Cube(lightness + 0.3963377774 * a + 0.2158037573 * b), m = Cube(lightness - 0.1055613458 * a - 0.0638541728 * b), s = Cube(lightness - 0.0894841775 * a - 1.291485548 * b);
        return (4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s, -1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s, -0.0041960863 * l - 0.7034186147 * m + 1.707614701 * s);
    }

    private static double Linear(byte v) { double x = v / 255.0; return x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4); }
    private static byte Byte(double v) { v = Math.Clamp(v, 0, 1); return (byte)Math.Round(255 * (v <= 0.0031308 ? v * 12.92 : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055)); }
}
