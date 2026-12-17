namespace HSAssist.Tests;

/// <summary>Every component the About page lists (src/HSAssist.Desktop/AboutPage.cs) is in THIRD-PARTY-NOTICES.md.</summary>
public sealed class LicenceNoticesTests
{
    private static string Repo => HSAssist.Core.Platform.AppPaths.FindRepository(AppContext.BaseDirectory)!;

    [Fact]
    public void Every_licence_the_about_page_lists_is_in_the_notices_file_and_the_licence_is_MIT()
    {
        string notices = File.ReadAllText(Path.Combine(Repo, "THIRD-PARTY-NOTICES.md"));
        foreach (string word in new[] { "Avalonia", "ANGLE", "ONNX Runtime", "NAudio", "NLayer", "NVorbis", "DryWetMidi", "Mapping_Tools", "Newtonsoft", "System.Numerics.Tensors", "libsndfile", "HTDemucs", "Beat This", "BS-RoFormer", "DrumSep", "CUDA" })
            Assert.Contains(word, notices, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("GNU LESSER GENERAL PUBLIC LICENSE", notices);
        Assert.StartsWith("MIT License", File.ReadAllText(Path.Combine(Repo, "LICENSE")));
    }
}
