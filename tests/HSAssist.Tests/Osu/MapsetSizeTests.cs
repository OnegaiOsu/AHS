using System.IO.Compression;
using HSAssist.Osu;

namespace HSAssist.Tests.Osu;

/// <summary>What a mapset takes of the size osu! allows, against what a real .osz of it takes.</summary>
public sealed class MapsetSizeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hsassist-size-" + Guid.NewGuid().ToString("N"));
    private string Mapset => Path.Combine(_root, "Songs", "1 Made up");
    private string In(string name) => Path.Combine(Mapset, name);
    private const string Easy = "A - T (c) [Easy].osu", Hard = "A - T (c) [Hard].osu";

    private static string Map(string version, string events, string objects) => $"""
        osu file format v14

        [General]
        AudioFilename: Song File.mp3
        SampleSet: Soft
        Mode: 0

        [Metadata]
        Title:T
        Artist:A
        Creator:c
        Version:{version}

        [Difficulty]
        HPDrainRate:5
        CircleSize:4
        OverallDifficulty:8
        ApproachRate:9
        SliderMultiplier:1.4
        SliderTickRate:1

        [Events]
        {events}

        [TimingPoints]
        0,500,4,2,0,60,1,0

        [HitObjects]
        {objects}

        """.ReplaceLineEndings("\r\n");

    public MapsetSizeTests()
    {
        Directory.CreateDirectory(Mapset);
        // The last object is a spinner that ends at 65 s in one difficulty, and a slider of 2 beats in the other.
        File.WriteAllText(In(Easy), Map("Easy", "0,0,\"back.jpg\",0,0\nVideo,0,\"clip.mp4\"", "256,192,1000,1,0,0:0:0:0:\n256,192,64000,12,0,65000,0:0:0:0:"));
        File.WriteAllText(In(Hard), Map("Hard", "0,0,\"sub/other back.png\",0,0", "256,192,1000,1,0,0:0:0:0:\n256,192,60000,2,0,L|536:192,1,280"));
        Noise("song file.mp3", 300_000, 1);
        Noise("back.jpg", 40_000, 2);
        Noise(Path.Combine("sub", "other back.png"), 20_000, 3);
        Noise("clip.mp4", 50_000, 4);
        SoundFiles.Write(In("soft-hitnormal.wav"), SoundFiles.Wav, SoundFiles.Hit(1.5));
        SoundFiles.Write(In("drum-hitclap2.ogg"), SoundFiles.Ogg, SoundFiles.Hit(1.5));
        File.WriteAllText(In("A - T (c).osb"), string.Concat(Enumerable.Repeat("Sprite,Background,Centre,\"sb\\a.png\",320,240\r\n", 400)));
        File.WriteAllBytes(In("soft-sliderslide.wav"), []);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Noise(string name, int bytes, int seed)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(In(name))!);
        var data = new byte[bytes];
        new Random(seed).NextBytes(data);
        File.WriteAllBytes(In(name), data);
    }

    /// <summary>The folder as a .osz. What it holds beside the files may be a few bytes a file apart: programs write it a little differently.</summary>
    internal static void AssertAsPacked(string mapset, MapsetSize size)
    {
        string osz = Path.Combine(Path.GetTempPath(), "hsassist-packed-" + Guid.NewGuid().ToString("N") + ".osz");
        try
        {
            ZipFile.CreateFromDirectory(mapset, osz, CompressionLevel.Optimal, includeBaseDirectory: false);
            long real = new FileInfo(osz).Length;
            int files = Directory.GetFiles(mapset, "*", SearchOption.AllDirectories).Length;
            Assert.InRange(size.Total, real - 24 * files - 22 - real / 1000, real + 24 * files + real / 1000);
        }
        finally { File.Delete(osz); }
    }

    [Fact]
    public void It_is_what_a_real_osz_of_the_folder_takes_by_song_background_hitsounds_and_the_rest()
    {
        var size = MapsetSize.Of(Mapset);
        AssertAsPacked(Mapset, size);
        Assert.InRange(size.Song, 300_000, 300_200);                    // whatever case the difficulty writes its name in
        Assert.InRange(size.Background, 60_000, 60_400);                // both difficulties', the one in a folder too
        long unpacked = new FileInfo(In("soft-hitnormal.wav")).Length + new FileInfo(In("drum-hitclap2.ogg")).Length;
        Assert.InRange(size.Hitsounds, unpacked / 10, unpacked - 1000);
        Assert.InRange(size.Other, 50_000, 53_000);                     // the video, the storyboard and the difficulties
        Assert.Equal(size.Song + size.Background + size.Hitsounds + size.Other, size.Total);
    }

    [Fact]
    public void Sounds_for_hits_that_nothing_plays_are_told_apart()
    {
        long Packed(string name) => MapsetSize.Packed(In(name), name);
        SoundFiles.Write(In("normal-hitfinish7.wav"), SoundFiles.Wav, SoundFiles.Hit(0.5));
        Noise("combobreak.wav", 5000, 5);                               // not one for hits
        // The lines ask for the skin's sounds.
        var before = MapsetSize.Of(Mapset);
        Assert.Equal(Packed("soft-hitnormal.wav") + Packed("soft-sliderslide.wav") + Packed("drum-hitclap2.ogg") + Packed("normal-hitfinish7.wav"), before.Unplayed);
        Assert.Equal(before.Unplayed + Packed("combobreak.wav"), before.Hitsounds);

        // A line for the map's first sounds, a hit with a clap of its own, and a storyboard sample.
        File.WriteAllText(In(Hard), File.ReadAllText(In(Hard)).Replace("0,500,4,2,0,60,1,0", "0,500,4,2,1,60,1,0").Replace("256,192,1000,1,0,0:0:0:0:", "256,192,1000,1,8,0:3:2:0:"));
        Assert.Equal(Packed("normal-hitfinish7.wav"), MapsetSize.Of(Mapset).Unplayed);
        File.AppendAllText(In("A - T (c).osb"), "Sample,1000,0,\"normal-hitfinish7.wav\",80\r\n");
        Assert.Equal(0, MapsetSize.Of(Mapset).Unplayed);
        // As a write would leave it: the difficulty plays the skin's again.
        string next = Path.Combine(_root, Hard);
        File.WriteAllText(next, File.ReadAllText(In(Hard)).Replace("0,500,4,2,1,60,1,0", "0,500,4,2,0,60,1,0"));
        Assert.Equal(Packed("soft-hitnormal.wav") + Packed("soft-sliderslide.wav"), MapsetSize.Of(Mapset, [new(Hard, "replace", "difficulty", next)]).Unplayed);
    }

    [Fact]
    public void The_limit_is_osus_rule_up_to_the_end_of_the_last_object()
    {
        Assert.Equal(65_000, MapsetSize.Of(Mapset).LengthMs);           // where the spinner ends, not where it starts
        File.WriteAllText(In(Easy), File.ReadAllText(In(Easy)).Replace("256,192,64000,12,0,65000,0:0:0:0:\r\n", ""));
        Assert.Equal(61_000, MapsetSize.Of(Mapset).LengthMs, 1);        // the slider's end: 280 px at 140 px a beat of 500 ms
        Assert.Equal(5 * 1024 * 1024, MapsetSize.LimitFor(0));
        Assert.Equal(5 * 1024 * 1024 + 10_000_020, MapsetSize.LimitFor(60_000));
        Assert.Equal(100 * 1024 * 1024, MapsetSize.LimitFor(20 * 60_000));
        Assert.Equal((0, 0), (new MapsetSize(0, 0, 0, 0, 0).Over, new MapsetSize(5 * 1024 * 1024, 0, 0, 0, 0).Over));
        Assert.Equal(7, new MapsetSize(5 * 1024 * 1024, 0, 7, 0, 0).Over);
    }

    [Fact]
    public void A_file_that_changed_is_measured_anew_and_a_write_counts_as_if_it_had_happened()
    {
        var before = MapsetSize.Of(Mapset);
        Assert.Equal(before, MapsetSize.Of(Mapset));
        SoundFiles.Write(In("soft-hitnormal.wav"), SoundFiles.Wav, SoundFiles.Hit(3));
        Assert.True(MapsetSize.Of(Mapset).Hitsounds > before.Hitsounds + 20_000);

        // One new, one replaced, one removed: the same as after doing it.
        string made = SoundFiles.Write(Path.Combine(_root, "staged", "a.wav"), SoundFiles.Wav, SoundFiles.Hit(0.5)), next = Path.Combine(_root, "staged", Hard);
        File.WriteAllText(next, File.ReadAllText(In(Hard)).Replace("AudioFilename: Song File.mp3", "AudioFilename: clip.mp4"));
        PlannedFile[] files = [new("normal-hitfinish7.wav", "new", "sample", made), new(Hard, "replace", "difficulty", next), new("drum-hitclap2.ogg", "remove", "old sample", null)];
        var planned = MapsetSize.Of(Mapset, files);
        File.Copy(made, In("normal-hitfinish7.wav"));
        File.Copy(next, In(Hard), overwrite: true);
        File.Delete(In("drum-hitclap2.ogg"));
        Assert.Equal(planned, MapsetSize.Of(Mapset));
        Assert.InRange(planned.Song, 350_000, 350_400);                 // each difficulty's own song counts
        AssertAsPacked(Mapset, planned);
    }

    [Fact]
    public void A_file_another_program_holds_counts_as_it_is()
    {
        using (new FileStream(In("soft-hitnormal.wav"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.True(MapsetSize.Of(Mapset).Hitsounds >= new FileInfo(In("soft-hitnormal.wav")).Length);
        AssertAsPacked(Mapset, MapsetSize.Of(Mapset));                  // and is measured once it is free
    }
}
