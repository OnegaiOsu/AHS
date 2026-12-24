using HSAssist.Core.Audio;
using HSAssist.Server;

namespace HSAssist.Tests.Server;

/// <summary>The sample library as the browser lists it: everything a search finds, and its folders.</summary>
public sealed class SampleLibraryTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "hsassist-library-" + Guid.NewGuid().ToString("N"));
    private string Extra => Path.Combine(_folder, "extra");
    private string Packs => Path.Combine(_folder, "packs");

    public SampleLibraryTests() { Directory.CreateDirectory(Extra); Directory.CreateDirectory(Packs); }
    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>Each file with its own bytes unless said otherwise: a search lists the same bytes once.</summary>
    private static void Wav(string folder, string name, string? bytes = null)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, name + ".wav"), bytes ?? Path.Combine(folder, name));
    }

    private List<string> Listed(string query, params string[] roots) => new SampleLibrary(roots).Search(query, [Extra]).Select(e => e.Name).ToList();
    private static List<string> Shown(IEnumerable<BrowserRow> rows) => [.. rows.Select(r => new string(' ', r.Depth) + (r.Folder is { } f ? $"[{f.Name} {f.Count}]" : r.Sample!.Name))];

    [Fact]
    public void A_search_lists_everything_it_finds_the_library_first()
    {
        for (int i = 0; i < 700; i++) Wav(Packs, $"Kick {i:000}");
        Wav(Extra, "my kick"); Wav(Extra, "my snare");
        Assert.Equal(701, Listed("kick", Packs).Count);
        Assert.Equal("my kick", Listed("kick", Packs)[^1]);
        Assert.Equal(["my snare"], Listed("snare", Packs));
        Assert.Equal(["my kick", "my snare"], Listed(""));
    }

    [Fact]
    public void Folders_open_where_they_stand_with_all_their_files_in_explorers_order()
    {
        string a = Path.Combine(Packs, "Pack 2"), b = Path.Combine(Packs, "Pack 10"), kicks = Path.Combine(a, "Kicks");
        Wav(kicks, "kick 10"); Wav(kicks, "kick 2"); Wav(a, "loose"); Wav(b, "copy of kick 2", Path.Combine(kicks, "kick 2")); Wav(Packs, "top");
        Directory.CreateDirectory(Path.Combine(Packs, "empty"));
        var library = new SampleLibrary([Packs]);
        Assert.DoesNotContain("copy of kick 2", library.Search("").Select(e => e.Name));        // a search has each sound once
        var top = SampleFolders.Top([(Packs, null)], library.Files);
        Assert.Equal(["[Pack 2 3]", "[Pack 10 1]", "top"], Shown(top));                          // one root: what is in it
        Assert.Equal(["[Pack 2 3]", " [Kicks 2]", "  kick 2", "  kick 10", " loose", "[Pack 10 1]", "top"], Shown(SampleFolders.Rows(top, new HashSet<string> { a, kicks })));
        Assert.Equal(["[Pack 2 3]", "[Pack 10 1]", "top"], Shown(SampleFolders.Rows(top, new HashSet<string> { kicks })));   // inside a closed one
    }

    [Fact]
    public void Several_folders_each_have_a_row_and_one_without_samples_has_none()
    {
        Wav(Packs, "kick"); Wav(Extra, "mine");
        var library = new SampleLibrary([Packs]);
        var top = SampleFolders.Top([(Packs + "\\", null), (Path.Combine(_folder, "none"), null), (Extra, "In this project")], library.Files.Concat(SampleLibrary.In(Extra)));
        Assert.Equal(["[packs 1]", "[In this project 1]"], Shown(top));
    }

    [Fact]
    public void Samples_of_every_kind_are_listed_whatever_folder_they_are_in()
    {
        foreach (string folder in new[] { Packs, Extra })
            foreach (string name in new[] { "kick.wav", "kick.ogg", "Snare.MP3", "hat.flac", "readme.txt", "cover.jpg", "map.osz" })
                File.WriteAllText(Path.Combine(folder, name), Path.Combine(folder, name));
        string[] all = ["hat.flac", "kick.ogg", "kick", "Snare.MP3"];
        Assert.Equal(all, new SampleLibrary([Packs]).Files.Select(e => e.Name));
        Assert.Equal(all, SampleLibrary.In(Extra).Select(e => e.Name));
        Assert.Equal(["kick.ogg", "kick", "kick.ogg", "kick"], Listed("kick", Packs));
        Assert.Contains("snare", SampleLibrary.In(Extra)[^1].Tags);
        Assert.DoesNotContain("mp3", SampleLibrary.In(Extra)[^1].Tags);
    }

    [Fact]
    public void The_songs_beside_the_samples_are_none()
    {
        // The song of a difficulty, whatever its length, and compressed files as long as songs.
        File.WriteAllText(Path.Combine(Extra, "a.osu"), "osu file format v14\r\n\r\n[General]\r\nAudioFilename: short song.ogg\r\n\r\n[Events]\r\n");
        File.WriteAllText(Path.Combine(Extra, "b.osu"), "osu file format v14\r\n\r\n[General]\r\nAudioFilename:Song.wav\r\n\r\n[HitObjects]\r\nAudioFilename: hat.ogg\r\n");
        var random = new Random(1);
        AudioBuffer Noise(double seconds) => new(44100, [[.. Enumerable.Range(0, (int)(44100 * seconds)).Select(_ => (float)(random.NextDouble() - 0.5))]]);
        SoundFiles.Write(Path.Combine(Extra, "short song.ogg"), SoundFiles.Ogg);
        SoundFiles.Write(Path.Combine(Extra, "song.wav"), SoundFiles.Wav);
        SoundFiles.Write(Path.Combine(Extra, "another song.ogg"), SoundFiles.Ogg, Noise(31));
        SoundFiles.Write(Path.Combine(Extra, "ambience.ogg"), SoundFiles.Ogg, Noise(29));
        SoundFiles.Write(Path.Combine(Extra, "long.wav"), SoundFiles.Wav, new AudioBuffer(8000, [new float[8000 * 40]]));
        SoundFiles.Write(Path.Combine(Extra, "hat.ogg"), SoundFiles.Ogg);
        Assert.Equal(["ambience.ogg", "hat.ogg", "long"], SampleLibrary.In(Extra).Select(e => e.Name));
        // A folder of the library shows all that is in it.
        Assert.Equal(6, new SampleLibrary([Extra]).Files.Count);
    }

    [Fact]
    public void A_folder_that_is_gone_has_no_samples() => Assert.Empty(SampleLibrary.In(Path.Combine(_folder, "gone")));

    [Theory]
    [InlineData(0.24, "0.24 s")]
    [InlineData(3.14, "3.1 s")]
    [InlineData(9.96, "10 s")]
    [InlineData(59.6, "1:00")]
    [InlineData(125, "2:05")]
    [InlineData(0, "")]
    public void A_length_reads_short(double seconds, string text) => Assert.Equal(text, SoundHeader.Text(seconds));

    [Fact]
    public void A_wavs_length_comes_from_its_header()
    {
        string file = Path.Combine(_folder, "a.wav");
        AudioFile.WriteWav(file, new AudioBuffer(44100, [new float[11025], new float[11025]]));
        Assert.Equal(0.25, SoundHeader.Of(file)!.Seconds, 6);
        Assert.Null(SoundHeader.Of(Path.Combine(_folder, "none.wav")));
        // Another chunk of odd size before the sound, as recorders write them.
        var bytes = File.ReadAllBytes(file).ToList();
        int data = System.Text.Encoding.ASCII.GetString([.. bytes]).IndexOf("data", StringComparison.Ordinal);
        bytes.InsertRange(data, [.. "LIST"u8, 3, 0, 0, 0, 1, 2, 3, 0]);
        File.WriteAllBytes(file, [.. bytes]);
        Assert.Equal(0.25, SoundHeader.Of(file)!.Seconds, 6);
        File.WriteAllBytes(file, [.. bytes.Take(30)]);
        Assert.Null(SoundHeader.Of(file));
        File.WriteAllText(file, "not a sound at all, but long enough");
        Assert.Null(SoundHeader.Of(file));
    }
}
