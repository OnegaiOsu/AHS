using System.Text.RegularExpressions;

namespace HSAssist.Tests;

/// <summary>Every text in the app has one of the four sizes in Theme.cs (TextSize): no source file sets another.</summary>
public sealed partial class TextSizeSourceTests
{
    internal static IEnumerable<(string File, string Text)> Sources()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (!File.Exists(Path.Combine(dir.FullName, "HSAssist.sln"))) continue;
            string folder = Path.Combine(dir.FullName, "src", "HSAssist.Desktop");
            return Directory.EnumerateFiles(folder, "*.*", SearchOption.AllDirectories)
                .Where(f => Path.GetExtension(f) is ".cs" or ".axaml" && Path.GetRelativePath(folder, f).Split(Path.DirectorySeparatorChar)[0] is not ("obj" or "bin"))
                .Select(f => (Path.GetFileName(f), File.ReadAllText(f)));
        }
        throw new DirectoryNotFoundException("HSAssist.sln not found above the test folder.");
    }

    /// <summary>What a font size is set to: a property, a style's setter, a resource, or in XAML.</summary>
    [GeneratedRegex("""FontSize(?:Property)?(?:"\])?\s*(?:=(?!=)|,)\s*"?(?<size>[^,;})"\s]+)""")] private static partial Regex Set();
    /// <summary>What a drawn text's size is: after its typeface, or after its brush in the drawing pieces.</summary>
    [GeneratedRegex("""(?:Typeface\([^()]*\)|Drawn\.Text\(.*(?:Brush|Box|BoxLine)),\s*(?<size>\d[\d.]*)\s*[,)]""")] private static partial Regex Painted();

    private static IEnumerable<string> Sizes(string source) => Set().Matches(source).Concat(Painted().Matches(source)).Select(m => m.Groups["size"].Value);
    private static bool IsNamed(string size) => size is "TextSize.Title" or "TextSize.Body" or "TextSize.Text" or "TextSize.Small";

    [Fact]
    public void Every_text_size_is_one_of_the_four_in_the_theme()
    {
        var sources = Sources().ToList();
        Assert.True(sources.Sum(s => Sizes(s.Text).Count(IsNamed)) > 60);
        var others = sources.SelectMany(s => Sizes(s.Text).Where(size => !IsNamed(size)).Select(size => $"{s.File}: {size}")).ToList();
        // The two helpers that are given one of them.
        others.RemoveAll(o => o is "ExportDialog.cs: size");
        Assert.True(others.Count == 0, "a text size that is not one of TextSize:\n" + string.Join("\n", others));
        // What Skia draws has its fonts in one place.
        Assert.Equal(["Tracks.cs"], sources.Where(s => s.Text.Contains("SKTypeface", StringComparison.Ordinal)).Select(s => s.File));
    }

    /// <summary>The ways a size was set by hand before there were four.</summary>
    [Theory]
    [InlineData("new TextBlock { Text = x, FontSize = 12.5, FontWeight = y }", "12.5")]
    [InlineData("new Setter(Button.FontSizeProperty, 13.0)", "13.0")]
    [InlineData("r[\"ToolTipContentThemeFontSize\"] = 14;", "14")]
    [InlineData("<TextBlock FontSize=\"18\" />", "18")]
    [InlineData("new FormattedText(text, culture, direction, new Typeface(Look.Mono), 10, brush)", "10")]
    [InlineData("Drawn.Text(context, Text, box, on ? Look.InkBrush : Look.FaintBrush, 11);", "11")]
    public void A_size_set_by_hand_is_found(string source, string size) => Assert.Equal([size], Sizes(source));
}
