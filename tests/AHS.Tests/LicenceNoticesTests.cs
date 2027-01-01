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

    /// <summary>The libraries inside libsndfile_x64.dll, by what stands in the file itself.</summary>
    [Fact]
    public void What_the_sound_library_contains_is_in_the_notices_file_with_its_licence()
    {
        string notices = File.ReadAllText(Path.Combine(Repo, "THIRD-PARTY-NOTICES.md")), about = File.ReadAllText(Path.Combine(Repo, "src", "AHS.Desktop", "AboutPage.cs"));
        string dll = System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(Path.Combine(Repo, "third_party", "libsndfile", "libsndfile_x64.dll")));
        foreach (var (inside, name, licence) in new[]
        {
            ("libsndfile-1.2.2", "libsndfile 1.2.2", "GNU LESSER GENERAL PUBLIC LICENSE"),
            ("reference libFLAC 1.4.3", "FLAC 1.4.3", "Copyright (C) 2011-2023  Xiph.Org Foundation"),
            ("libopus 1.5.2", "Opus 1.5.2", "Copyright 2001-2023 Xiph.Org, Skype Limited, Octasic,"),
            ("Xiph.Org libVorbis 1.3.7", "libvorbis 1.3.7", "Copyright (c) 2002-2020 Xiph.org Foundation"),
            ("mpg123", "mpg123 1.32.9", "Copyright (c) 1995-2020 by Michael Hipp and others,"),
            ("LAME3.100", "LAME 3.100", "GNU LIBRARY GENERAL PUBLIC LICENSE"),
        })
        {
            Assert.Contains(inside, dll);
            Assert.Contains(name, notices);
            Assert.Contains(licence, notices);
            Assert.Contains(name.Split(' ')[0], about);
        }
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
