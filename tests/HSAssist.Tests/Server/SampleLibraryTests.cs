using HSAssist.Server;

namespace HSAssist.Tests.Server;

/// <summary>The sample list with a mapset folder full of exported hitsounds beside the library.</summary>
public sealed class SampleLibraryTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "hsassist-library-" + Guid.NewGuid().ToString("N"));
    private string Mapset => Path.Combine(_folder, "mapset");
    private string Packs => Path.Combine(_folder, "packs");

    public SampleLibraryTests() { Directory.CreateDirectory(Mapset); Directory.CreateDirectory(Packs); }
    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>Each file with its own bytes: the library lists the same bytes once.</summary>
    private static void Wav(string folder, string name) => File.WriteAllText(Path.Combine(folder, name + ".wav"), Path.Combine(folder, name));

    private List<string> Listed(string query, params string[] roots) => new SampleLibrary(roots).Search(query, [Mapset]).Select(e => e.Name).ToList();

    [Fact]
    public void The_library_comes_first_however_many_files_exports_left_in_the_mapset()
    {
        for (int i = 2; i < 460; i++) Wav(Mapset, $"drum-hitnormal{i}");
        for (int i = 0; i < 350; i++) Wav(Mapset, $"hsa-kick-{i}");
        Wav(Packs, "Kick 01"); Wav(Packs, "Snare 01");
        var listed = Listed("", Packs);
        Assert.Equal(["Kick 01", "Snare 01"], listed.Take(2));
        Assert.Equal(300, listed.Count);                    // the mapset's files fill what room is left
        Assert.Equal("Kick 01", Listed("kick", Packs)[0]);
    }

    [Fact]
    public void The_mapsets_own_samples_are_found_by_a_search_and_listed_without_a_library()
    {
        for (int i = 0; i < 400; i++) Wav(Packs, $"Kick {i:000}");
        Wav(Mapset, "soft-hitclap"); Wav(Mapset, "my snare");
        Assert.DoesNotContain("soft-hitclap", Listed("", Packs));       // a large library fills the list
        Assert.Equal(["soft-hitclap"], Listed("soft-hitclap", Packs));
        Assert.Equal(["my snare"], Listed("snare", Packs));
        Assert.Equal(["my snare", "soft-hitclap"], Listed("").Order());
    }
}
