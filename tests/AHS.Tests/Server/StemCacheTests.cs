using AHS.Core.Audio;
using AHS.Core.Beats;
using AHS.Core.Separation;
using AHS.Server;

namespace AHS.Tests.Server;

/// <summary>A song's stems count as there only once all of them and their levels are saved.</summary>
public sealed class StemCacheTests : IDisposable
{
    private static readonly string[] Kit = ["kick", "snare", "toms", "hh", "ride", "crash"];
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ahs-stems-" + Guid.NewGuid().ToString("N"));
    private readonly StemCache _cache;

    public StemCacheTests() => _cache = new StemCache(_folder);
    public void Dispose() { if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true); }

    private static AudioBuffer Stem(float peak)
    {
        var x = Enumerable.Range(0, 4410).Select(i => peak * (float)Math.Sin(i * 0.05)).ToArray();
        return new AudioBuffer(44100, [x, [.. x]]);
    }

    /// <summary>The same stems, on a disk that is full when it comes to this one.</summary>
    private StemCache FullAt(string stem) => new(_folder)
    {
        Pack = (path, audio) => Path.GetFileName(path).StartsWith(stem, StringComparison.Ordinal) ? throw new IOException("There is not enough space on the disk.") : FlacWriter.Write(path, audio),
    };

    /// <summary>Saves the song's stems, the drums over full scale. Cut off: AHS was ended after so many kit stems, with an empty list and no hits.</summary>
    private void Save(int kit, bool cut = false, float drums = 1.5f)
    {
        var stems = Kit.Take(kit).ToDictionary(name => name, _ => Stem(1.2f));
        if (!cut) { _cache.Save("song", Stem(drums), new StemSet(stems), []); return; }
        string dir = Directory.CreateDirectory(_cache.Folder("song")).FullName;
        File.WriteAllText(Path.Combine(dir, "stems.json"), """{"Gains":{},"Whole":false}""");
        FlacWriter.Write(Path.Combine(dir, "drums.flac"), Stem(drums));
        foreach (var (name, stem) in stems) FlacWriter.Write(Path.Combine(dir, $"kit_{name}.flac"), stem);
    }

    /// <summary>The song's files and what is in them.</summary>
    private Dictionary<string, string> Files() => Directory.GetFiles(_cache.Folder("song")).ToDictionary(f => Path.GetFileName(f), f => Convert.ToHexString(File.ReadAllBytes(f)));

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public void A_save_that_fails_leaves_the_stems_that_were_there(int before)
    {
        Save(before);
        SaveGrid();
        var files = Files();
        var stems = Kit.ToDictionary(name => name, _ => Stem(0.5f));
        Assert.Throws<IOException>(() => FullAt("kit_hh").Save("song", Stem(0.5f), new StemSet(stems), []));
        Assert.Equal(files, Files());
        Assert.NotNull(_cache.TryLoadNames("song", needKit: before > 0));
        Assert.Equal(1.5, _cache.TryLoad("song", needKit: before > 0)!.Drums.Channels[0].Max(), 0.001);
    }

    /// <summary>New stems lie beside old ones when a save ends while they take their places: neither count until all of it is there.</summary>
    [Theory]
    [InlineData("drums.flac")]
    [InlineData("kit_hh.flac")]
    [InlineData(TranscribedHitsFile.Name)]
    public void A_save_that_ends_between_the_files_leaves_stems_that_do_not_count(string last)
    {
        Save(6);
        SaveGrid();
        // It can't be replaced: the save gets that far and no further.
        string blocked = Path.Combine(_cache.Folder("song"), last);
        File.SetAttributes(blocked, FileAttributes.ReadOnly);
        try { Assert.ThrowsAny<Exception>(() => Save(6, drums: 0.5f)); }
        finally { File.SetAttributes(blocked, FileAttributes.Normal); }
        AssertNotThere();

        Save(6, drums: 0.5f);
        Assert.Equal(0.5, _cache.TryLoad("song")!.Drums.Channels[0].Max(), 0.001);
    }

    [Fact]
    public void A_failed_first_save_leaves_nothing()
    {
        Assert.Throws<IOException>(() => FullAt("drums").Save("song", Stem(1), new StemSet(Kit.ToDictionary(name => name, _ => Stem(1))), []));
        Assert.Empty(Files());
        AssertNotThere();
    }

    /// <summary>The stems packed side by side are the same files, with the same levels, as one after the other.</summary>
    [Fact]
    public void Stems_packed_side_by_side_are_the_ones_packed_one_by_one()
    {
        var stems = Kit.Select((name, i) => (Name: name, Audio: Stem(0.4f + 0.2f * i))).ToDictionary(x => x.Name, x => x.Audio);
        _cache.Save("song", Stem(1.5f), new StemSet(stems), []);
        string alone = Path.Combine(_folder, "alone.flac");
        foreach (var (name, audio) in stems.Select(s => ("kit_" + s.Key, s.Value)).Prepend(("drums", Stem(1.5f))))
        {
            var (path, gain) = _cache.FileOf("song", name)!.Value;
            Assert.Equal(FlacWriter.Write(alone, audio), gain);
            AudioBuffer a = AudioFile.Read(alone), b = AudioFile.Read(path);
            Assert.Equal(a.Channels[0], b.Channels[0]);
            Assert.Equal(a.Channels[1], b.Channels[1]);
        }
        Assert.Equal(["drums.flac", .. Kit.Order().Select(k => $"kit_{k}.flac"), "stems.json", TranscribedHitsFile.Name], Files().Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Stems_are_packed_at_once_and_playback_does_not_wait_for_them()
    {
        using var all = new CountdownEvent(Kit.Length + 1);
        using var played = new ManualResetEventSlim();
        var limit = TimeSpan.FromSeconds(60);
        var cache = new StemCache(_folder)
        {
            Pack = (path, audio) =>
            {
                all.Signal();
                Assert.True(all.Wait(limit), "one stem waits for another");
                Assert.True(played.Wait(limit), "playback waits for the stems");
                return FlacWriter.Write(path, audio);
            },
        };
        var save = Task.Run(() => cache.Save("song", Stem(1.5f), new StemSet(Kit.ToDictionary(name => name, _ => Stem(1.2f))), []));
        Assert.True(all.Wait(limit));
        Assert.Equal(1.1, cache.Playback("song", "song", () => Stem(1.1f)).Gain, 0.01);
        // Who opens the same song waits, and then has them: they are not made twice.
        using var opened = new ManualResetEventSlim();
        var open = Task.Run(() => { try { return cache.TryLoad("song"); } finally { opened.Set(); } });
        // Waited for on this thread: an await here came back only once another test left one free.
        Assert.False(opened.Wait(100), "opened before the stems were there");
        played.Set();
        await save.WaitAsync(limit);
        Assert.Equal(1.5, (await open.WaitAsync(limit))!.Drums.Channels[0].Max(), 0.001);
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

    /// <summary>A stem as versions up to 0.2.3 wrote it, with Windows' encoder: 1000 samples of a tone that peaks at 1.5, half as loud on the right.</summary>
    private const string FromWindows =
        "ZkxhQwAAACIQABAAAAaOAAaOCsRDcAAAA+hE80JgrlzjTgGi8wzne1qdAwAAEgAAAAAAAAAAAAAAAAAAAAAD6IQAACggAAAAcmVmZXJlbmNlIGxpYkZMQUMgMS41LjAgMjAyNTAyMTEAAAAA//h5nA" +
        "AD5+sYAAAAAMyCwMxBYJjfUBaKJsrssuuOkCDplwuUKlypgyXNGDRo0aNmTJ0yWOmSpsqYLFCpQiUIOk2nm2W1V10F080NMtdd+ePO/faXlX+nVqVa1W1Ut1rNqzXuVrlmrcr2K9epZp1KVWj9Ro8/" +
        "99b9acY6Y4paoqMLLOrvOPkHCpIkTLlShosYMmTRYQKHjJswbNGi5ssZLlTBMoVIEyLpBxx1dpRtBZFDNXFjLbnjj/enxV9p0K1KrWq2K1ixZsWLVutbsW6tyrbp2a1StU/r/U/fvvOuudt89csEcF" +
        "kN11WmmX3H3SZIkRLFyZY2UMmjBoyaOGDJ8qcMmyxwoZNETJIuQJk2yrTrrTDK6qaiSOa2Guu3HXPvX9Dyt5Wp1KlavWsV7FurbtV7VqxZs2K1yjco16tShTo0uqfH/PPOnWG2KmKiGq6q7TbL7rxF" +
        "8oRLEi5UuXNFTZosfKni5wycMGjBsuXMlipYoVfLOk2yLbLyrSqySqOamCue3On3HdDuj7W+p1qVepYr1rNmtcrXal6vYt1blavWsVK1KrT+q+/f9+dccb57Y54ooJqrqNrutPOvk3SpMoSMlSxoqb" +
        "LnCx4sdNGDhk2XOFTpI4TLlSZUk+TeIMkV22k2klEkk8Eds9+N+++//f6VGhX/s1aVutWt1bVypbuVL1azZr2LNOzRt/06lCl3U3oc+ad6a6YaZIoLpLNKuNuOvEXipAmXJFzBQ2WMmjJk4YNHSx00" +
        "XOGC5kyVLkzJAqRIkXSLLzazaqyiaKSmKeuvGvXfnVD2jR/q06tKzTtVbNixYuVbta7Tv1bNivYq1qtahVp/UKXfvnXPO+XOCuaeaSyTSrTTjZFsiTIEipYgdJlTpU0aLmzpU8ZMHi5oyZNFDJogZK" +
        "ES7pR0k22QUeUYUUTRRxVwYz7z+3+98o0Pq/9StVqWK9evbr1r9S5Ys2bNqpcqWa1OvTq0aFTun3553r7jxririhmog4k2s+y86QIvlCZIyQOETpYsdLmjZg6WPljpc2ZMGDJUwWImnyhAk88+2y4u" +
        "wqqmimjnixltzzv935R9pf1v69SpYqW6lm3Uu2LFm5VuWK9i3StVK9OrT/q/+096O/kYAAAAAzILBmIKCY31AWO6q6rbi75BomQJkCxQqXKHCZsyXOmDB00YOlzhg2WNly5UwXfLlHiZB10gw02quu" +
        "iohmnjplxtx5rS5/+p/UqtKtRuUq9qvXs26t2xYs269mzVtVbFOvSrf1KH/1Dj/jrfbXTPHBFHhFZlVxpt5wk8TIFCxEwXJniJ0wZNGTZsueLHi5subLGS5YoZIki7hR9111pphhVRVFBDFbHXjbnn" +
        "v7uh9Ro06dOrWrVbNexZr27Fi5XtV7divXs1bFGzSpVKFD+h3713tzrvgrnurosg2o0y460RfIkChMoUMkzBoqcKnS54sbOGDhg2YMmi5cuXKlCZdws8+6QXdbTbTWRUTyR0z4z572/899p/U6VWha" +
        "pWK1ivZsWLVqtep361e1Zq2LFKvWoVv6f1Huhx7v5lxnpnopkqkquyww+42RfJESZMqVMFDBoqcLHTBk4aMmzJswbMGC5omYKlChN8o+6864u4sssmkkjinpl1l5v3919T7qUK39r+5Rt1bNi1VvVb" +
        "le1asV7NmrapWKlWnQq/UKPP/fXHG22eeOSeaqTCjbDTrhB0gUeLkipYsWNFTZgwdLHTRc8YNlzpguZMlDRMsUJFCJFwk408wuysmqgiilpg1nzv333/7Q/p06FatSsWKlmzYsWbVizbr2bdaxZrVq" +
        "9WrSq0aX1Lz7zvjrfXXTHLJDJRRlNxh1l8g8QJEixEqaInChk2XNGjJo6WPFjxY4XNFy5gqXJGHihRoqyRXeYYWWUUQxQR1y307294oefUvatKjYo2adqrZsV7lW7VvVbdizXuUblSrZ/r0qFT2h95" +
        "37t3nzjvijggokymyy02+0SeIkihMmXLFi5smdMGjJo4XOGzBswdJnSxcuXJFyhAq4VbeeZcWbUVVRQTSzy11362/3o90f6VGlWqUrVSxXsWLNmzYtW61utcrWa1axVqVaVT+n/7/351ztxrlplkgj" +
        "umssy0y64QdJPlCZMqXKGSxkwaMGy58qeLnip4uaMGSpwiZKFCZN8q2QcdbZZVYUSWV0R1x1432+3+/7o0KVOjUr069ipbrWLVqrerWblW3ZrWLFarXqUqtGlQ+/+5+4jDuQ==";

    [Fact]
    public void Stems_written_with_Windows_encoder_still_open()
    {
        string dir = Directory.CreateDirectory(_cache.Folder("song")).FullName;
        var names = Kit.Select(k => "kit_" + k).Prepend("drums").ToList();
        foreach (string name in names) File.WriteAllBytes(Path.Combine(dir, name + ".flac"), Convert.FromBase64String(FromWindows));
        Later();
        TranscribedHitsFile.Write(Path.Combine(dir, TranscribedHitsFile.Name), []);
        Later();
        File.WriteAllText(Path.Combine(dir, "stems.json"), $"{{\"Gains\":{{{string.Join(",", names.Select(n => $"\"{n}\":1.5014943417844113"))}}}}}");
        SaveGrid();

        Assert.Equal(Kit.Order(), _cache.TryLoadNames("song")!.Kit.Names.Order());
        var stems = _cache.TryLoad("song")!;
        foreach (var stem in Kit.Select(k => stems.Kit[k]).Prepend(stems.Drums).Append(_cache.ReadStem("song", "kit_hh")))
        {
            Assert.Equal((1000, 2, 44100), (stem.Length, stem.ChannelCount, stem.SampleRate));
            for (int i = 0; i < 1000; i++)
            {
                Assert.Equal(1.5 * Math.Sin(i * 0.05), stem.Channels[0][i], 1e-6);
                Assert.Equal(0.75 * Math.Sin(i * 0.05), stem.Channels[1][i], 1e-6);
            }
        }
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
