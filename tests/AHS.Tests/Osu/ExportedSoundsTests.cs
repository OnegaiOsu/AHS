using AHS.Core.Audio;
using AHS.Osu;

namespace AHS.Tests.Osu;

/// <summary>An export has the sounds its difficulties play and no others, the same ones each time, and empty slider slides on request.</summary>
public sealed class ExportedSoundsTests : IDisposable
{
    private const string Normal = "A - T (c) [Normal].osu", Other = "A - T (c) [Other].osu";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ahs-sounds-" + Guid.NewGuid().ToString("N"));
    private string Mapset => Path.Combine(_root, "Songs", "1 Made up");
    private string Work => Path.Combine(_root, "project", "osu");
    private string In(string name) => Path.Combine(Mapset, name);

    private static string Map(string version, string objects, string line = "0,500,4,2,0,100,1,0") => $"""
        osu file format v14

        [General]
        AudioFilename: audio.mp3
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

        [TimingPoints]
        {line}

        [HitObjects]
        {objects}
        """.ReplaceLineEndings("\r\n");

    private static readonly string Sliders = string.Join('\n', Enumerable.Range(0, 16).Select(i => $"256,192,{1000 + 750 * i},2,0,L|356:192,1,140"));
    private static string Circles(int count) => string.Join('\n', Enumerable.Range(0, count).Select(i => $"256,192,{1000 + 250 * i},1,0,0:0:0:0:"));

    public ExportedSoundsTests() { Directory.CreateDirectory(Mapset); File.WriteAllText(In(Normal), Map("Normal", Circles(48))); }
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Sample(string name)
    {
        string file = Path.Combine(_root, "samples", name + ".wav");
        if (File.Exists(file)) return file;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        double hz = 50 + name.Sum(c => c) % 97 * 20;
        var x = Enumerable.Range(0, 2205).Select(i => (float)(0.3 * Math.Cos(2 * Math.PI * hz * i / 44100) * Math.Exp(-i / 500.0))).ToArray();
        AudioFile.WriteWav(file, new AudioBuffer(44100, [x, (float[])x.Clone()]));
        return file;
    }

    /// <summary>Six lanes that meet in many combinations, so that several sounds share a number.</summary>
    private OsuLayer[] Lanes(params string[] without)
    {
        List<double> At(Func<int, bool> on) => [.. Enumerable.Range(0, 48).Where(on).Select(i => 1000.0 + 250 * i)];
        OsuLayer[] all =
        [
            new("kick", OsuSampleSet.Drum, OsuHitsound.Normal, Sample("kick"), At(i => i % 4 == 0)),
            new("low kick", OsuSampleSet.Drum, OsuHitsound.Normal, Sample("low kick"), At(i => i % 4 == 2)),
            new("snare", OsuSampleSet.Soft, OsuHitsound.Clap, Sample("snare"), At(i => i % 8 == 4)),
            new("rim", OsuSampleSet.Soft, OsuHitsound.Clap, Sample("rim"), At(i => i % 6 == 1)),
            new("hat", OsuSampleSet.Soft, OsuHitsound.Whistle, Sample("hat"), At(i => i % 3 == 0)),
            new("crash", OsuSampleSet.Soft, OsuHitsound.Finish, Sample("crash"), At(i => i % 16 == 0 || i % 10 == 7)),
        ];
        return [.. all.Where(l => !without.Contains(l.Name))];
    }

    /// <summary>Overwriting everything: in smart mode a circle that no hit lands on keeps an earlier export's hit, and so its sound.</summary>
    private ApplyOptions Options => new() { MapsetFolder = Mapset, Difficulties = [Normal], WorkFolder = Work, PreviewDifficulty = true, Mode = CopyMode.OverwriteEverything };
    private ApplyPlan Export(OsuLayer[] lanes, ApplyOptions? options = null) { var plan = MapsetApply.Plan(lanes, options ?? Options); MapsetApply.Write(plan); return plan; }
    private Dictionary<string, byte[]> Sounds() => Directory.GetFiles(Mapset, "*.wav").ToDictionary(f => Path.GetFileName(f)!, File.ReadAllBytes);
    private string[] Slides() => [.. Sounds().Keys.Where(n => n.Contains("-sliderslide")).Order()];

    /// <summary>The names Mapping Tools' Mapset Cleaner keeps a file for: as it looks them up, not as the app does.</summary>
    private HashSet<string> Played() => [.. Directory.GetFiles(Mapset, "*.osu").Select(f => OsuFiles.Decode(File.ReadAllText(f)).Beatmap!)
        .SelectMany(m => m.HitObjects.SelectMany(o => o.GetPlayingBodyFilenames(m.BeatmapTiming, 1, false)).Concat(m.GetTimeline().TimelineObjects.SelectMany(o => o.GetPlayingFilenames(includeDefaults: false))))
        .Select(n => Path.GetFileNameWithoutExtension(n))];

    private void NothingUnused() => Assert.Empty(Sounds().Keys.Select(n => Path.GetFileNameWithoutExtension(n)).Except(Played()));

    [Fact]
    public void The_same_hits_exported_again_get_the_same_sounds()
    {
        var first = Export(Lanes());
        Assert.Equal(first.Check.Hits, first.Check.HitsPlaced);
        NothingUnused();
        var before = Sounds();
        for (int round = 0; round < 3; round++)
        {
            var again = Export(Lanes());
            Assert.Equal(first.Export.SampleFiles, again.Export.SampleFiles);
            Assert.DoesNotContain(again.Files, f => f.Action == "remove");
            Assert.Equal(before, Sounds());
        }
    }

    /// <summary>
    /// Regression: a project exported to a second mapset for its preview alone wrote 36 hitnormals there which the preview never
    /// plays. A difficulty of that mapset asks for the numbers they had in the first.
    /// </summary>
    [Fact]
    public void The_preview_alone_brings_only_what_it_plays_into_a_second_mapset()
    {
        OsuLayer[] kicks = [.. Enumerable.Range(0, 36).Select(i => new OsuLayer($"kick {i}", OsuSampleSet.Drum, OsuHitsound.Normal, Sample($"kick {i}"), [1000.0 + 250 * i]))];
        var rest = Lanes("kick", "low kick");
        Export([.. kicks, .. rest], Options with { PreviewDifficulty = false });
        Assert.Equal(36, Sounds().Keys.Count(n => n.StartsWith("drum-hitnormal", StringComparison.Ordinal)));

        string second = Path.Combine(_root, "Songs", "2 Made up");
        Directory.CreateDirectory(second);
        string guest = Path.Combine(second, "A - T (d) [Guest].osu");
        File.WriteAllText(guest, Map("Guest", Circles(36), string.Join("\r\n", Enumerable.Range(0, 36).Select(i => $"{1000 + 250 * i},{(i == 0 ? "500" : "-100")},4,3,{i + 1},100,{(i == 0 ? 1 : 0)},0"))));
        string own = File.ReadAllText(guest);
        var only = Options with { MapsetFolder = second, Difficulties = [], PreviewDifficulty = true };
        var plan = Export(rest, only);
        var written = Directory.GetFiles(second).Select(f => Path.GetFileName(f)!).Except([Path.GetFileName(guest)]).ToList();
        var played = SampleUse.Of([Path.Combine(second, "A - T (c) [hs-preview].osu")]);
        Assert.Equal(plan.Files.Select(f => f.Name).Order(), written.Order());
        Assert.DoesNotContain(written, n => n.Contains("hitnormal"));
        Assert.All(written.Where(n => n.EndsWith(".wav", StringComparison.Ordinal)), n => Assert.True(played.Uses(n), n));
        Assert.Equal(own, File.ReadAllText(guest));
        // The first mapset's sounds are found by their numbers again.
        Assert.DoesNotContain(MapsetApply.Plan([.. kicks, .. rest], Options with { PreviewDifficulty = false }).Files, f => f.Action != "replace");
    }

    /// <summary>A difficulty that is not ticked has its sounds from an earlier export: they stay, and are not written again.</summary>
    [Fact]
    public void Sounds_only_an_unticked_difficulty_plays_stay_as_they_are()
    {
        File.WriteAllText(In(Other), Map("Other", Circles(48)));
        Export(Lanes(), Options with { Difficulties = [Normal, Other], PreviewDifficulty = false });
        var before = Sounds();
        var theirs = SampleUse.Of([In(Other)]);
        string other = File.ReadAllText(In(Other));
        var plan = Export(Lanes("kick", "snare", "hat"), Options with { PreviewDifficulty = false });
        var played = SampleUse.Of([In(Normal)]);
        Assert.All(plan.Files.Where(f => f.Kind == "sample"), f => Assert.True(played.Uses(f.Name), f.Name));
        Assert.True(plan.Files.Count(f => f.Kind == "sample") < before.Count);
        Assert.Equal(other, File.ReadAllText(In(Other)));
        var after = Sounds();
        Assert.All(before.Where(f => theirs.Uses(f.Key)), f => Assert.Equal(f.Value, after[f.Key]));
        Assert.Equal(before.Count, before.Keys.Count(theirs.Uses));
        // Ticked again, it gets the new ones, and nothing of the old ones is left.
        Export(Lanes("kick", "snare", "hat"), Options with { Difficulties = [Normal, Other], PreviewDifficulty = false });
        NothingUnused();
    }

    /// <summary>A map gets sounds that osu! plays and the ranking criteria allow, whatever kind of file a lane has.</summary>
    [Theory]
    [InlineData(SoundFiles.Sixteen, ".wav", true)]
    [InlineData(SoundFiles.Ogg, ".ogg", true)]
    [InlineData(SoundFiles.Ogg, ".OGG", true)]
    [InlineData(SoundFiles.Mp3, ".mp3", false)]
    [InlineData(SoundFiles.Flac, ".flac", false)]
    [InlineData(SoundFiles.Eight, ".wav", false)]
    [InlineData(SoundFiles.TwentyFour, ".wav", false)]
    [InlineData(SoundFiles.Wav, ".wav", false)]
    [InlineData(SoundFiles.LongForm, ".wav", false)]
    [InlineData(SoundFiles.MuLaw, ".wav", false)]
    [InlineData(SoundFiles.OggInWav, ".wav", false)]
    [InlineData(SoundFiles.OggInWav, ".ogg", false)]
    [InlineData(SoundFiles.Ogg, ".wav", false)]
    [InlineData(SoundFiles.Wav, ".ogg", false)]
    public void A_lanes_only_sample_is_copied_if_osu_plays_it_as_it_is_and_written_as_a_wav_if_not(string kind, string extension, bool copied)
    {
        string file = SoundFiles.Write(Path.Combine(_root, "samples", "kick" + extension), kind);
        var plan = Export([new("kick", OsuSampleSet.Drum, OsuHitsound.Normal, file, [1000, 2000, 3000])]);
        Assert.Equal(3, plan.Check.HitsPlaced);
        string made = In(plan.Export.SampleFiles.Single(n => n.StartsWith("drum-hitnormal", StringComparison.Ordinal)));
        if (copied) Assert.Equal(File.ReadAllBytes(file), File.ReadAllBytes(made));
        Assert.Equal(copied ? extension.ToLowerInvariant() : ".wav", Path.GetExtension(made));
        Assert.Equal(copied && kind == SoundFiles.Ogg ? SoundKind.Ogg : SoundKind.Wav, SoundHeader.Of(made)!.Kind);
        Assert.Equal(0.6, AudioFile.Read(made).Channels[0].Max(), 0.05);
        if (!made.EndsWith(".ogg", StringComparison.Ordinal)) Assert.Equal((16, 2), (SoundHeader.Of(made)!.Bits, SoundHeader.Of(made)!.Channels));
    }

    /// <summary>One with more than two channels is written with its front two, as playback has it; one with a single channel stays so.</summary>
    [Theory]
    [InlineData(1, true)]
    [InlineData(4, false)]
    [InlineData(6, false)]
    public void A_sample_with_more_than_two_channels_becomes_stereo(int channels, bool copied)
    {
        var hit = SoundFiles.Hit();
        string file = SoundFiles.Write(Path.Combine(_root, "samples", "kick.wav"), SoundFiles.Sixteen, new AudioBuffer(hit.SampleRate, [.. Enumerable.Range(0, channels).Select(c => hit.Channels[c % 2])]));
        var plan = Export([new("kick", OsuSampleSet.Drum, OsuHitsound.Normal, file, [1000, 2000, 3000])]);
        string made = In(plan.Export.SampleFiles.Single(n => n.StartsWith("drum-hitnormal", StringComparison.Ordinal)));
        Assert.Equal(copied, File.ReadAllBytes(file).SequenceEqual(File.ReadAllBytes(made)));
        Assert.Equal((SoundKind.Wav, 16, Math.Min(channels, 2)), (SoundHeader.Of(made)!.Kind, SoundHeader.Of(made)!.Bits, SoundHeader.Of(made)!.Channels));
        Assert.Equal(0.6, AudioFile.Read(made).Channels[0].Max(), 0.05);
        // What the export window tells about its size goes by the same.
        Assert.Equal(copied, plan.Sounds.Single().AsItIs > 0);
    }

    /// <summary>Nothing goes into a map with a sound missing that the user counts on: the dry run ends and names the file.</summary>
    [Fact]
    public void A_sample_that_cannot_be_read_ends_the_export_and_is_named()
    {
        string file = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "samples")).FullName, "broken.ogg");
        File.WriteAllText(file, "no sound");
        var ended = Assert.Throws<InvalidDataException>(() => Export([new("kick", OsuSampleSet.Drum, OsuHitsound.Normal, file, [1000, 2000])]));
        Assert.Equal("broken.ogg can't be read.", ended.Message);
    }

    /// <summary>A pack of OGGs, as most mapsets have, layered and written in each format.</summary>
    [Theory]
    [InlineData("wav")]
    [InlineData("ogg")]
    public void Samples_of_different_kinds_sound_together(string format)
    {
        string At(string name) => Path.Combine(_root, "samples", name);
        string[] files = [SoundFiles.Write(At("a.ogg"), SoundFiles.Ogg), SoundFiles.Write(At("b.flac"), SoundFiles.Flac, SoundFiles.Hit(0.3, hz: 900)), SoundFiles.Write(At("c.wav"), SoundFiles.LongForm, SoundFiles.Hit(0.1, 48000, 200))];
        var plan = Export([.. files.Select((f, i) => new OsuLayer(Path.GetFileName(f), OsuSampleSet.Drum, OsuHitsound.Normal, f, [1000, 2000]))], Options with { Format = new SampleFormat(format) });
        Assert.Empty(plan.Export.Warnings.Where(w => w.Contains("read", StringComparison.OrdinalIgnoreCase)));
        var made = AudioFile.Read(In(plan.Export.SampleFiles.Single(n => n.StartsWith("drum-hitnormal", StringComparison.Ordinal))));
        Assert.Equal((48000, 0.3), (made.SampleRate, Math.Round(made.DurationSeconds, 1)));
        Assert.InRange(made.Channels[0].Max(), 0.8, 1);
    }

    [Theory]
    [InlineData("hat")]
    [InlineData("rim")]
    [InlineData("low kick")]
    [InlineData("crash")]
    public void The_sounds_of_a_lane_that_is_gone_go_with_it(string lane)
    {
        Export(Lanes());
        int count = Sounds().Count;
        for (int round = 0; round < 2; round++)
        {
            var plan = Export(Lanes(lane));
            Assert.Equal(plan.Check.Hits, plan.Check.HitsPlaced);
            NothingUnused();
            Assert.True(Sounds().Count < count, $"{Sounds().Count} of {count}");
        }
        Export(Lanes());            // back again: nothing of the two exports in between is left over
        NothingUnused();
    }

    [Fact]
    public void A_circle_that_keeps_an_earlier_hit_keeps_its_sound()
    {
        var smart = Options with { Mode = CopyMode.Smart };
        Export(Lanes(), smart);
        var before = Sounds();
        Export(Lanes("rim"), smart);                // the circles where only the rim was keep it in the difficulty
        NothingUnused();
        var normal = SampleUse.Played(OsuFiles.Decode(File.ReadAllText(In(Normal))).Beatmap!);
        Assert.NotEmpty(before.Keys.Where(n => n.StartsWith("soft-hitclap") && normal.Contains(Path.GetFileNameWithoutExtension(n))));
        Assert.All(before.Where(s => normal.Contains(Path.GetFileNameWithoutExtension(s.Key))), s => Assert.Equal(s.Value, File.ReadAllBytes(In(s.Key))));
    }

    [Fact]
    public void One_sound_of_a_number_that_another_difficulty_plays_stays_and_the_others_of_that_number_go()
    {
        var first = Export(Lanes());
        // A number with a hitnormal and an addition: the other difficulty has circles with no additions there.
        var number = first.Export.SampleFiles.GroupBy(n => SchemaFile.IndexOf(Path.GetFileNameWithoutExtension(n))).First(g => g.Any(n => n.StartsWith("drum-hitnormal")) && g.Any(n => n.StartsWith("soft-")));
        string normal = number.Single(n => n.StartsWith("drum-hitnormal")), addition = number.First(n => n.StartsWith("soft-"));
        byte[] sound = File.ReadAllBytes(In(normal));
        File.WriteAllText(In(Other), Map("Other", "256,192,1000,1,0,0:0:0:0:", $"0,500,4,3,{number.Key},100,1,0"));
        OsuLayer[] rest = [new("tom", OsuSampleSet.Normal, OsuHitsound.Normal, Sample("tom"), [1000, 1500])];
        for (int round = 0; round < 2; round++)
        {
            Export(rest);
            Assert.Equal(sound, File.ReadAllBytes(In(normal)));
            Assert.False(File.Exists(In(addition)));
            NothingUnused();
        }
    }

    [Fact]
    public void An_empty_slide_is_written_where_a_slider_of_the_mapset_plays_it_and_nowhere_else()
    {
        var on = Options with { MuteSliderSlides = true };
        Assert.DoesNotContain(Export(Lanes(), on).Files, f => f.Kind == "silent slide");      // only circles: Mapset Cleaner would take it out
        NothingUnused();

        // The hitsounds are copied to a difficulty that is not ticked and has sliders, on two of the export's numbers.
        File.WriteAllText(In(Other), Map("Other", "256,192,1000,2,0,L|356:192,1,140\n256,192,3000,2,0,L|356:192,1,140", "0,500,4,2,1,100,1,0\n2900,-100,4,3,2,100,0,0"));
        var plan = Export(Lanes(), on);
        var slides = Slides();
        Assert.Equal(["drum-sliderslide2.wav", "soft-sliderslide.wav"], slides);
        NothingUnused();
        Assert.All(slides, n => Assert.Equal(44, new FileInfo(In(n)).Length));
        var empty = AudioFile.Read(In(slides[0]));
        Assert.Equal((44100, 2, 0), (empty.SampleRate, empty.Channels.Length, empty.Channels[0].Length));
        Assert.Equal(slides, plan.Files.Where(f => f.Kind == "silent slide").Select(f => f.Name).Order());

        // They stay on the next export and are not written again.
        for (int round = 0; round < 2; round++)
        {
            Assert.DoesNotContain(Export(Lanes(), on).Files, f => f.Kind is "silent slide" or "old sample");
            Assert.Equal(slides, Slides());
        }
        // Off: gone, and nothing else is.
        var off = Export(Lanes());
        Assert.Equal(slides, off.Files.Where(f => f.Action == "remove").Select(f => f.Name).Order());
        Assert.Empty(Slides());
        NothingUnused();
    }

    [Fact]
    public void Every_slider_of_the_ticked_difficulties_has_an_empty_slide()
    {
        File.WriteAllText(In(Normal), Map("Normal", Sliders));
        Export(Lanes(), Options with { MuteSliderSlides = true, MuteSliderEnds = true });
        var bodies = Played().Where(n => n.Contains("-sliderslide") && !n.StartsWith("none-")).ToList();      // with no set: a muted end, where the slide is over
        Assert.NotEmpty(bodies);
        NothingUnused();
        Assert.All(bodies, n => Assert.True(SilentSlides.Is(In(n + ".wav")), n));
        // Slides of numbers that are no longer used go, also while the option is on.
        Export([new("kick", OsuSampleSet.Drum, OsuHitsound.Normal, Sample("kick"), [1000, 1750])], Options with { MuteSliderSlides = true });
        Assert.All(Slides(), n => Assert.Equal(1, SchemaFile.IndexOf(Path.GetFileNameWithoutExtension(n))));
    }

    /// <summary>Regression: a muted slider end has no sample set and kept the hitnormals of all three under its number, which nothing plays.</summary>
    [Fact]
    public void A_muted_slider_end_keeps_no_sound()
    {
        File.WriteAllText(In(Normal), Map("Normal", "256,192,1000,2,0,L|356:192,1,140\n256,192,3000,2,0,L|356:192,1,140"));
        OsuLayer kick = new("kick", OsuSampleSet.Drum, OsuHitsound.Normal, Sample("kick"), [1000]), tom = new("tom", OsuSampleSet.Soft, OsuHitsound.Normal, Sample("tom"), [3000]);
        var mute = Options with { MuteSliderEnds = true };
        Export([kick, tom], mute);
        Assert.Equal(["drum-hitnormal.wav", "soft-hitnormal.wav"], Sounds().Keys.Order());
        Export([tom], mute);
        Assert.Contains("none-hitnormal", Played());
        Assert.Equal(["soft-hitnormal.wav"], Sounds().Keys);
        NothingUnused();
    }

    /// <summary>Mapset Cleaner misses these; osu! plays them.</summary>
    [Fact]
    public void A_sound_with_no_sample_set_that_can_be_heard_is_the_difficultys_own_sets()
    {
        OsuLayer kick = new("kick", OsuSampleSet.Drum, OsuHitsound.Normal, Sample("kick"), [1000]), tom = new("tom", OsuSampleSet.Soft, OsuHitsound.Normal, Sample("tom"), [3000]);
        Export([kick, tom]);
        File.WriteAllText(In(Other), Map("Other", "256,192,1000,1,0,0:0:0:0:", "0,500,4,0,1,60,1,0"));
        Export([new("rim", OsuSampleSet.Normal, OsuHitsound.Normal, Sample("rim"), [1000])]);
        Assert.Contains("soft-hitnormal.wav", Sounds().Keys);
        Assert.DoesNotContain("drum-hitnormal.wav", Sounds().Keys);
    }

    [Fact]
    public void A_slide_sound_of_the_mapsets_own_stays_with_the_option_on_and_off()
    {
        // The sliders of both difficulties play a slide of the mapper's, one of the drum set.
        File.WriteAllText(In(Normal), Map("Normal", Sliders));
        File.WriteAllText(In(Other), Map("Other", "256,192,1000,2,0,L|356:192,1,140", "0,500,4,3,1,100,1,0"));
        File.WriteAllText(In("drum-sliderslide.ogg"), "the mapper's own slide, longer than forty-four bytes");
        File.WriteAllText(In("soft-sliderslide.wav"), "the mapper's own empty one");
        var plan = Export(Lanes(), Options with { MuteSliderSlides = true });
        Assert.DoesNotContain(plan.Files, f => f.Name.StartsWith("drum-sliderslide.") || f.Name.StartsWith("soft-sliderslide."));
        Assert.Contains(plan.Warnings, w => w.Text.Contains("drum-sliderslide.ogg") && !w.Text.Contains("soft-sliderslide.wav"));
        Export(Lanes());
        Assert.Equal("the mapper's own slide, longer than forty-four bytes", File.ReadAllText(In("drum-sliderslide.ogg")));
        Assert.Equal(["soft-sliderslide.wav"], Slides());
    }

    [Fact]
    public void A_restore_takes_the_empty_slides_away_again()
    {
        File.WriteAllText(In(Normal), Map("Normal", Sliders));
        var before = Directory.GetFiles(Mapset).ToDictionary(f => f, File.ReadAllBytes);
        var written = MapsetApply.Write(MapsetApply.Plan(Lanes(), Options with { MuteSliderSlides = true }));
        Assert.NotEmpty(Slides());
        MapsetApply.Restore(written.BackupFolder);
        Assert.Equal(before, Directory.GetFiles(Mapset).ToDictionary(f => f, File.ReadAllBytes));
    }
}
