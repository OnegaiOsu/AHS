using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace AHS.Tests;

/// <summary>Every component the About page lists (src/AHS.Desktop/AboutPage.cs) is in THIRD-PARTY-NOTICES.md, and so is every package the app is built with.</summary>
public sealed class LicenceNoticesTests
{
    private static string Repo => AHS.Core.Platform.AppPaths.FindRepository(AppContext.BaseDirectory)!;

    [Fact]
    public void Every_licence_the_about_page_lists_is_in_the_notices_file_and_the_licence_is_MIT()
    {
        string notices = File.ReadAllText(Path.Combine(Repo, "THIRD-PARTY-NOTICES.md"));
        foreach (string word in new[] { "Avalonia", "ANGLE", "ONNX Runtime", "NAudio", "NLayer", "NVorbis", "DryWetMidi", "Mapping_Tools", "Newtonsoft", "System.Numerics.Tensors", "libsndfile", "HTDemucs", "Beat This", "BS-RoFormer", "DrumSep", "CUDA" })
            Assert.Contains(word, notices, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("GNU LESSER GENERAL PUBLIC LICENSE", notices);
        Assert.StartsWith("MIT License", File.ReadAllText(Path.Combine(Repo, "LICENSE")));
    }

    [Fact]
    public void Every_package_the_app_is_built_with_is_in_the_notices_file_in_its_version()
    {
        // What only the tests use is not shipped.
        var packages = new[] { "src", "third_party" }.SelectMany(folder => Directory.EnumerateFiles(Path.Combine(Repo, folder), "*.csproj", SearchOption.AllDirectories))
            .SelectMany(file => XDocument.Load(file).Descendants("PackageReference"))
            .Select(p => (Name: p.Attribute("Include")!.Value, Version: p.Attribute("Version")!.Value.Trim('[', ']'))).Distinct().ToList();
        Assert.Contains(packages, p => p.Name == "Avalonia");
        Assert.Contains(packages, p => p.Name == "NAudio.Core");        // the plug-in host's
        string[] lines = File.ReadAllLines(Path.Combine(Repo, "THIRD-PARTY-NOTICES.md"));
        // As a word of its own: "Avalonia.Desktop" is not "Avalonia".
        static bool Says(string line, string word) => Regex.IsMatch(line, $@"(?<![\w.]){Regex.Escape(word)}(?!\.?\w)");
        Assert.Empty(packages.Where(p => !lines.Any(l => Says(l, p.Name) && Says(l, p.Version))));
    }
}
