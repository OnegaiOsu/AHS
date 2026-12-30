using HSAssist.Core.Audio;
using HSAssist.Core.Beats;
using HSAssist.Core.Separation;
using HSAssist.Server;

namespace HSAssist.Tests.Server;

/// <summary>A song's stems count as there only once all of them and their levels are saved.</summary>
public sealed class StemCacheTests : IDisposable
{
    private static readonly string[] Kit = ["kick", "snare", "toms", "hh", "ride", "crash"];
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "hsassist-stems-" + Guid.NewGuid().ToString("N"));
    private readonly StemCache _cache;

    public StemCacheTests() => _cache = new StemCache(_folder);
    public void Dispose() { if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true); }

    private static AudioBuffer Stem(float peak, int rate = 44100)
    {
        var x = Enumerable.Range(0, 4410).Select(i => peak * (float)Math.Sin(i * 0.05)).ToArray();
        return new AudioBuffer(rate, [x, [.. x]]);
    }

    /// <summary>Saves the song's stems, the drums over full scale. With <paramref name="kit"/> less than all, the next one can't be written.</summary>
    private void Save(int kit, bool cut = false, float drums = 1.5f)
    {
        var stems = Kit.Take(kit).ToDictionary(name => name, _ => Stem(1.2f));
        // No FLAC has this rate, so the save ends here with an error, as with a full disk.
        if (cut) stems[Kit[kit]] = Stem(1, rate: 12345);
        void Now() => _cache.Save("song", Stem(drums), new StemSet(stems), []);
        if (cut) Assert.ThrowsAny<Exception>(Now); else Now();
    }

    private void SaveGrid() => _cache.SaveGrid("song", new BeatGrid([0, 0.5, 1], 4, [new TempoSegment(0, 2, 0.5, true, 0)], 1));

    private void AssertNotThere()
    {
        Assert.False(_cache.Has("song"));
        Assert.Null(_cache.FileOf("song", "drums"));
        foreach (bool needKit in new[] { false, true })
        {
            Assert.Null(_cache.TryLoadNames("song", needKit));
            Assert.Null(_cache.TryLoad("song", needKit));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(5)]
    public void Stems_whose_save_was_cut_off_are_not_there_and_can_be_saved_again(int written)
    {
        SaveGrid();
        Save(written, cut: true);
        Assert.True(File.Exists(Path.Combine(_cache.Folder("song"), "drums.flac")));
        AssertNotThere();

        Save(6);
        var stems = _cache.TryLoad("song")!;
        Assert.Equal(1.5, stems.Drums.Channels[0].Max(), 0.001);
        Assert.Equal(Kit.Order(), stems.Kit.Names.Order());
        Assert.All(Kit, name => Assert.Equal(1.2, stems.Kit[name].Channels[0].Max(), 0.001));
        Assert.Equal(Kit.Order(), _cache.TryLoadNames("song")!.Kit.Names.Order());
    }

    [Fact]
    public void A_kit_split_added_later_and_cut_off_leaves_no_half_of_it()
    {
        Save(0);
        SaveGrid();
        Assert.NotNull(_cache.TryLoadNames("song", needKit: false));
        Assert.Null(_cache.TryLoadNames("song", needKit: true));
        Save(4, cut: true);
        AssertNotThere();
    }

    /// <summary>The song may be played from a cut-off save, also with an earlier version, which then noted levels for what it found.</summary>
    [Fact]
    public void Playing_from_a_cut_off_save_does_not_make_it_whole()
    {
        Save(4, cut: true);
        _cache.Playback("song", "song", () => Stem(1.1f));
        AssertNotThere();
        _cache.Playback("song", "drums", () => Stem(1));
        foreach (string name in Kit.Take(4)) _cache.Playback("song", "kit_" + name, () => Stem(1));
        Assert.False(_cache.Has("song"));
        Assert.Null(_cache.TryLoad("song"));
    }

    /// <summary>
    /// 0.2.3 opened a song with the stems of a cut-off save and could play them, the drums first: each was then written again and a
    /// level noted. At the next opening it wrote the hits.
    /// </summary>
    [Theory]
    [InlineData(4, false, false)]
    [InlineData(4, false, true)]
    [InlineData(4, true, false)]
    [InlineData(0, false, false)]
    [InlineData(0, false, true)]
    [InlineData(0, true, false)]
    public void Stems_played_from_a_cut_off_save_are_not_whole(int written, bool savedBefore, bool openedAgain)
    {
        SaveGrid();
        if (savedBefore) Save(0);
        Later();
        Save(written, cut: true);
        foreach (string name in Kit.Take(written).Select(n => "kit_" + n).Prepend("drums")) _cache.Playback("song", name, () => _cache.ReadStem("song", name));
        Later();
        if (openedAgain) TranscribedHitsFile.Write(Path.Combine(_cache.Folder("song"), TranscribedHitsFile.Name), []);
        AssertNotThere();

        Save(6);
        Assert.Equal(1.5, _cache.TryLoad("song")!.Drums.Channels[0].Max(), 0.001);
        Assert.NotNull(_cache.FileOf("song", "kit_hh"));
    }

    /// <summary>Longer than the steps a file's time goes in.</summary>
    private static void Later() => Thread.Sleep(50);

    /// <summary>A copy to another drive may give every file a new time.</summary>
    [Fact]
    public void Whole_stems_stay_whole_with_other_file_times()
    {
        Save(6);
        SaveGrid();
        _cache.Playback("song", "song", () => Stem(1.1f));
        File.SetLastWriteTimeUtc(Path.Combine(_cache.Folder("song"), "drums.flac"), DateTime.UtcNow.AddHours(1));
        Assert.Equal(1.5, _cache.TryLoad("song")!.Drums.Channels[0].Max(), 0.001);
        Assert.NotNull(_cache.TryLoadNames("song"));
    }

    [Fact]
    public void Stems_saved_by_an_earlier_version_stay_there()
    {
        Save(6);
        SaveGrid();
        string list = Path.Combine(_cache.Folder("song"), "stems.json");
        // As 0.2.3 wrote it, with what was played since. A kit stem without a level is from yet another split.
        File.WriteAllText(list, """{"Gains":{"drums":1.5015015015015014,"kit_kick":1.2,"kit_snare":1.2,"kit_toms":1.2,"kit_hh":1.2,"kit_ride":1.2,"kit_crash":1.2,"song":1.1,"nodrums":1.3}}""");
        File.Copy(Path.Combine(_cache.Folder("song"), "kit_hh.flac"), Path.Combine(_cache.Folder("song"), "kit_cymbals.flac"));
        Assert.True(_cache.Has("song"));
        Assert.Equal(Kit.Order(), _cache.TryLoadNames("song")!.Kit.Names.Order());
        Assert.Equal(1.5, _cache.TryLoad("song")!.Drums.Channels[0].Max(), 0.001);
        Assert.Equal(1.2, _cache.FileOf("song", "kit_hh")!.Value.Gain);

        File.Delete(Path.Combine(_cache.Folder("song"), "kit_hh.flac"));
        Assert.False(_cache.Has("song"));
        Assert.Null(_cache.TryLoad("song"));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"Gains":null}""")]
    [InlineData("""{"Gains":{"dru""")]
    public void A_damaged_list_means_no_stems(string list)
    {
        Save(6);
        File.WriteAllText(Path.Combine(_cache.Folder("song"), "stems.json"), list);
        AssertNotThere();
    }
}
