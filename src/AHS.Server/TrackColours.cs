namespace HSAssist.Server;

/// <summary>Track colours as numbers: what a new MIDI track gets, and what text reads on a colour.</summary>
public static class TrackColours
{
    /// <summary>
    /// The colours new MIDI tracks take in turn: swatches of the picker far apart in hue, starting with the violet
    /// every MIDI track had. The yellows are left out: they read as the app's highlight.
    /// </summary>
    public static readonly string[] Midi = ["#c6a7eb", "#5ecbcb", "#eca47f", "#8cbaf7", "#a9c37b", "#e39ecc", "#70ccae", "#aab1f7", "#f19d9f", "#6ac5e8", "#8bc993"];

    /// <summary>The colour for the next MIDI track: the one the fewest tracks have, in the order above. A track saved without one is violet.</summary>
    public static string Next(IEnumerable<string?> used)
    {
        var count = used.GroupBy(c => c ?? Midi[0], StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        return Midi.MinBy(c => count.GetValueOrDefault(c))!;
    }

    /// <summary>WCAG's contrast of two colours (1 to 21).</summary>
    public static double Contrast((byte R, byte G, byte B) a, (byte R, byte G, byte B) b)
    {
        double x = Luminance(a), y = Luminance(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    /// <summary>Text on a fill of any colour: the theme's black where it reads well (4.5 to 1), else whichever of black and white reads better, which always does.</summary>
    public static (byte R, byte G, byte B) TextOn((byte R, byte G, byte B) fill, (byte R, byte G, byte B) black)
    {
        if (Contrast(fill, black) >= 4.5) return black;
        (byte, byte, byte) white = (255, 255, 255), darkest = (0, 0, 0);
        return Contrast(fill, white) >= Contrast(fill, darkest) ? white : darkest;
    }

    private static double Luminance((byte R, byte G, byte B) c) => 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
    private static double Linear(byte v) { double x = v / 255.0; return x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4); }
}
