using System.Text.RegularExpressions;

namespace HSAssist.Tests;

/// <summary>Every colour in the app comes from its theme (Theme.cs, and Shades.cs that mixes them): no other source file has one of its own.</summary>
public sealed partial class ColourSourceTests
{
    /// <summary>A colour by its name, as a hex value in quotes, or made from numbers.</summary>
    [GeneratedRegex("""\b(?:SK)?(?:Colors|Brushes)\.(?!Transparent\b)\w+|"#[0-9a-fA-F]{3,8}"|\b(?:From(?:A)?[Rr]gb|new SKColor|new Color)\(\s*(?:0x)?[0-9a-fA-F]+\s*(?:,\s*(?:0x)?[0-9a-fA-F]+\s*)*\)|(?:Background|Foreground|Fill|Stroke|BorderBrush|Color)="(?!Transparent"|\{)\w[^"]*["]""")]
    private static partial Regex Fixed();

    private static IEnumerable<string> Colours(string source) => Fixed().Matches(Comment().Replace(source, "")).Select(m => m.Value);
    [GeneratedRegex(@"^\s*///?.*$", RegexOptions.Multiline)] private static partial Regex Comment();

    [Fact]
    public void Nothing_is_drawn_in_a_colour_that_does_not_follow_the_theme()
    {
        var sources = TextSizeSourceTests.Sources().ToList();
        Assert.True(Colours(sources.Single(s => s.File == "Theme.cs").Text).Count() > 300);
        var own = sources.Where(s => s.File is not ("Theme.cs" or "Shades.cs")).SelectMany(s => Colours(s.Text).Select(c => $"{s.File}: {c}")).ToList();
        // The Draw pointer: white on black, so that it is seen on any lane of any theme.
        foreach (string pointer in new[] { "Icons.cs: Brushes.Black", "Icons.cs: Brushes.Black", "Icons.cs: Brushes.White" }) own.Remove(pointer);
        Assert.True(own.Count == 0, "a colour that is not one of Look's or Paints':\n" + string.Join("\n", own));
    }

    [Theory]
    [InlineData("Foreground = Brushes.White", "Brushes.White")]
    [InlineData("paint.Color = SKColors.Black.WithAlpha(60);", "SKColors.Black")]
    [InlineData("Avalonia.Media.Colors.Red", "Colors.Red")]
    [InlineData("Color.Parse(\"#ff0000\")", "\"#ff0000\"")]
    [InlineData("SKColor.Parse(\"#80ffffff\")", "\"#80ffffff\"")]
    [InlineData("new SKColor(255, 255, 255, 40)", "new SKColor(255, 255, 255, 40)")]
    [InlineData("Color.FromRgb(0x10, 0x20, 0x30)", "FromRgb(0x10, 0x20, 0x30)")]
    [InlineData("<Border Background=\"#101010\" />", "\"#101010\"")]
    [InlineData("<TextBlock Foreground=\"Gray\" />", "Foreground=\"Gray\"")]
    public void A_fixed_colour_is_found(string source, string colour) => Assert.Equal([colour], Colours(source));

    [Theory]
    [InlineData("Background = Brushes.Transparent")]
    [InlineData("Color.FromArgb(40, Look.InkMuted.R, Look.InkMuted.G, Look.InkMuted.B)")]
    [InlineData("Look.Brush(Look.Accent)")]
    [InlineData("<Border Background=\"{DynamicResource X}\" />")]
    [InlineData("/// <summary>As in #101010 or Brushes.White.</summary>")]
    public void A_themes_colour_and_no_colour_are_fine(string source) => Assert.Empty(Colours(source));
}
