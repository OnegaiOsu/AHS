using AHS.Core.Audio;
using AHS.Osu;
using Mapping_Tools.Core.Audio;
using NAudio.Wave;

namespace AHS.Tests.Osu;

public sealed class StandardExportTests : IDisposable
{
    private const string BaseMap = """
        osu file format v14

        [General]
        AudioFilename: audio.mp3
        AudioLeadIn: 0
        PreviewTime: -1
        Countdown: 0
        SampleSet: Soft
        StackLeniency: 0.7
        Mode: 0
        LetterboxInBreaks: 0
        WidescreenStoryboard: 0

        [Editor]
        DistanceSpacing: 1
        BeatDivisor: 4
        GridSize: 32
        TimelineZoom: 1

        [Metadata]
        Title:Test
        TitleUnicode:Test
        Artist:AHS
        ArtistUnicode:AHS
        Creator:tester
        Version:Normal
        Source:
        Tags:
        BeatmapID:0
        BeatmapSetID:-1

        [Difficulty]
        HPDrainRate:5
        CircleSize:4
        OverallDifficulty:5
        ApproachRate:5
        SliderMultiplier:1.4
        SliderTickRate:1

        [Events]
        //Background and Video events
        //Break Periods
        //Storyboard Layer 0 (Background)
        //Storyboard Layer 1 (Fail)
        //Storyboard Layer 2 (Pass)
        //Storyboard Layer 3 (Foreground)
        //Storyboard Layer 4 (Overlay)
        //Storyboard Sound Samples

        [TimingPoints]
        1000,500,4,2,0,60,1,0
        1200,-200,4,2,0,60,0,0


        [HitObjects]
        256,192,1000,1,0,0:0:0:0:
        256,192,1500,1,0,0:0:0:0:

        """;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ahs-osu-" + Guid.NewGuid().ToString("N"));
    private readonly string _basePath;
    private readonly string _kick;
    private readonly string _clap;

    public StandardExportTests()
    {
        Directory.CreateDirectory(_folder);
        _basePath = Path.Combine(_folder, "base.osu");
        File.WriteAllText(_basePath, BaseMap.ReplaceLineEndings("\r\n"));
        _kick = Path.Combine(_folder, "kick.wav");
        _clap = Path.Combine(_folder, "clap.wav");
        SoundFiles.Write(_kick, SoundFiles.Sixteen, Burst(44100, channels: 1, frequency: 60, peak: 0.8f));
        SoundFiles.Write(_clap, SoundFiles.Sixteen, Burst(48000, channels: 2, frequency: 1500, peak: 0.5f));
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private OsuLayer[] Layers() =>
    [
        new("kick", OsuSampleSet.Drum, OsuHitsound.Normal, _kick, [1000.4, 1499.6, 2000]) { Priority = 0 },
        new("clap", OsuSampleSet.Normal, OsuHitsound.Clap, _clap, [1500.2, 2500]) { Priority = 1, Volume = 0.5 },
    ];

    // Hitsound Studio's own hitnormal rule in the older tests; the strict one has its own test.
    private StandardExportOptions Options(string output) => new()
    {
        BaseBeatmapPath = _basePath,
        OutputFolder = output,
        SchemaPath = Path.Combine(_folder, "schema.json"),
        StrictHitnormals = false,
    };

    [Fact]
    public void A_moment_without_a_hitnormal_never_plays_another_moments_hitnormal()
    {
        // A kick with a clap at 1000 (index 1 gets drum-hitnormal = kick), and a clap alone at 2000 on a
        // map set to Drum: strict, 2000 gets an index with no drum-hitnormal file, so the skin's plays
        // (Hitsound Studio's rule lets such a moment share an index with a kick: 659 of 1252 moments on
        // ITO KASHITARO played a hitnormal they had no hit for).
        string map = Path.Combine(_folder, "drum.osu");
        File.WriteAllText(map, BaseMap.Replace(",4,2,0,60,", ",4,3,0,60,").ReplaceLineEndings("\r\n"));
        var layers = new[]
        {
            new OsuLayer("kick", OsuSampleSet.Drum, OsuHitsound.Normal, _kick, [1000]) { Priority = 0 },
            new OsuLayer("clap", OsuSampleSet.Drum, OsuHitsound.Clap, _clap, [1000, 2000]) { Priority = 1 },
        };
        var options = Options(Path.Combine(_folder, "strict")) with { SchemaPath = null, StrictHitnormals = true };
        var strict = StandardExport.Run(layers, options with { BaseBeatmapPath = map });
        Assert.Equal(2, strict.CustomIndices);
        // On the Soft map it plays the soft hitnormal: the kick's file is not in its way.
        var soft = StandardExport.Run(layers, options with { OutputFolder = Path.Combine(_folder, "soft") });
        Assert.Equal(1, soft.CustomIndices);
        Assert.Equal(["soft-hitnormal", "drum-hitclap"], Played(soft)[2000]);
        Assert.Equal((0, 0), (strict.BorrowedHitnormals, soft.BorrowedHitnormals));
        Assert.DoesNotContain(strict.SampleFiles, f => f.Contains("skin", StringComparison.OrdinalIgnoreCase));
        // The clap-alone moment's index has no drum-hitnormal file: the skin's plays there.
        var objects = File.ReadLines(strict.BeatmapPath).SkipWhile(l => l != "[HitObjects]").Skip(1).TakeWhile(l => l.Length > 0).ToList();
        var lines = File.ReadLines(strict.BeatmapPath).SkipWhile(l => l != "[TimingPoints]").Skip(1).TakeWhile(l => l.Length > 0)
            .Select(l => l.Split(',')).Select(f => (Time: double.Parse(f[0], System.Globalization.CultureInfo.InvariantCulture), Index: int.Parse(f[4]))).ToList();
        int indexAt2000 = lines.Last(l => l.Time <= 2000).Index;
        Assert.DoesNotContain($"drum-hitnormal{(indexAt2000 == 1 ? "" : indexAt2000.ToString())}.wav", strict.SampleFiles);
    }

    /// <summary>What osu! plays at every object of an exported difficulty, by file name.</summary>
    private static Dictionary<int, string[]> Played(StandardExportResult export)
    {
        var map = OsuFiles.Decode(File.ReadAllText(export.BeatmapPath)).Beatmap!;
        return map.HitObjects.ToDictionary(o => (int)o.Time, o =>
        {
            int index = map.BeatmapTiming.GetTimingPointAtTime(o.Time + 5).SampleIndex;
            string Name(object set, string sound) => $"{set.ToString()!.ToLowerInvariant()}-hit{sound}{(index == 1 ? "" : index.ToString())}";
            return new[] { Name(o.SampleSet, "normal") }.Concat(o.Clap ? [Name(o.AdditionSet, "clap")] : []).Concat(o.Whistle ? [Name(o.AdditionSet, "whistle")] : []).ToArray();
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_sound_without_a_hitnormal_plays_the_one_of_the_set_the_map_is_on(bool strict)
    {
        // Soft from the start, Drum from 3000, open (so the whole map's: Soft) from 4000, Normal from 5000.
        string map = Path.Combine(_folder, "sets.osu");
        File.WriteAllText(map, BaseMap.Replace("1200,-200,4,2,0,60,0,0", "1200,-200,4,2,0,60,0,0\n3000,-200,4,3,0,60,0,0\n4000,-200,4,0,0,60,0,0\n5000,-200,4,1,0,60,0,0").ReplaceLineEndings("\r\n"));
        var layers = new[]
        {
            new OsuLayer("kick", OsuSampleSet.Drum, OsuHitsound.Normal, _kick, [1000, 3000]) { Priority = 0 },
            new OsuLayer("snare", OsuSampleSet.Normal, OsuHitsound.Clap, _clap, [1000, 2000, 2996, 3500, 4500, 5500]) { Priority = 1 },
            new OsuLayer("hat", OsuSampleSet.Soft, OsuHitsound.Whistle, _clap, [2500, 5700]) { Priority = 2 },
        };
        var options = Options(Path.Combine(_folder, "sets")) with { BaseBeatmapPath = map, SchemaPath = null, StrictHitnormals = strict };
        var export = StandardExport.Run(layers, options);
        var played = Played(export);
        // By the file names' beginnings: the numbers are the export's business.
        string[] Sets(int time) => [.. played[time].Select(n => n.TrimEnd('1', '2', '3', '4', '5', '6', '7', '8', '9'))];
        Assert.Equal(["drum-hitnormal", "normal-hitclap"], Sets(1000));     // with the kick, as before
        Assert.Equal(["soft-hitnormal", "normal-hitclap"], Sets(2000));
        Assert.Equal(["soft-hitnormal", "soft-hitwhistle"], Sets(2500));
        Assert.Equal(["drum-hitnormal", "normal-hitclap"], Sets(3500));
        Assert.Equal(["soft-hitnormal", "normal-hitclap"], Sets(4500));
        Assert.Equal(["normal-hitnormal", "normal-hitclap"], Sets(5500));
        Assert.Equal(["normal-hitnormal", "soft-hitwhistle"], Sets(5700));
        // No hitnormal file of the export's own is played there: a kick's would be heard on a Drum stretch.
        if (strict)
        {
            Assert.Equal(0, export.BorrowedHitnormals);
            foreach (int time in new[] { 2000, 2500, 3500, 4500, 5500, 5700 }) Assert.DoesNotContain(played[time][0] + ".wav", export.SampleFiles);
        }
        Assert.Equal((export.Moments, export.CustomIndices, export.SampleFiles.Count), StandardExport.Estimate(layers, strictHitnormals: strict, baseBeatmapPath: map));
    }

    /// <summary>What sounds as the hitnormal at a moment: its file's peak at the volume of the line there.</summary>
    private static double HitnormalAt(StandardExportResult export, int time) => HeardAt(export, time, 0);
    private static double HeardAt(StandardExportResult export, int time, int sound)
    {
        var map = OsuFiles.Decode(File.ReadAllText(export.BeatmapPath)).Beatmap!;
        string file = Path.Combine(Path.GetDirectoryName(export.BeatmapPath)!, Played(export)[time][sound] + ".wav");
        return File.Exists(file) ? AudioFile.Read(file).Channels[0].Max(Math.Abs) * (map.BeatmapTiming.GetTimingPointAtTime(time + 5).Volume / 100) : 0;
    }

    private static void Near(double expected, double heard, double db = 0.2) =>
        Assert.True(Math.Abs(20 * Math.Log10(heard / expected)) <= db, $"{heard:0.0000} is not {expected:0.0000}");

    [Theory]
    [InlineData(1, true)]
    [InlineData(0.5, true)]
    [InlineData(0.5, false)]
    public void The_default_hitnormal_plays_where_the_project_has_none(double level, bool strict)
    {
        // Its file peaks at 0.6. The clap alone: as loud as the lane, at half volume, and at 2 %, which is under osu!'s quietest line.
        string own = Path.Combine(_folder, "own.wav");
        SoundFiles.Write(own, SoundFiles.Sixteen, Burst(44100, 1, 200, 0.6f));
        var layers = new[]
        {
            new OsuLayer("kick", OsuSampleSet.Drum, OsuHitsound.Normal, _kick, [1000, 1500]) { Priority = 0 },
            new OsuLayer("clap", OsuSampleSet.Normal, OsuHitsound.Clap, _clap, [1500, 2000]) { Priority = 1 },
            new OsuLayer("clap", OsuSampleSet.Normal, OsuHitsound.Clap, _clap, [2500]) { Priority = 1, Volume = 0.5 },
            new OsuLayer("clap", OsuSampleSet.Normal, OsuHitsound.Clap, _clap, [3000]) { Priority = 1, Volume = 0.02 },
        };
        var options = Options(Path.Combine(_folder, "own")) with { SchemaPath = null, StrictHitnormals = strict, DefaultHitnormal = new(own, level) };
        var export = StandardExport.Run(layers, options);
        Assert.Empty(export.Warnings);
        var played = Played(export);
        Assert.StartsWith("drum-hitnormal", played[1000][0]);
        Assert.Equal(played[1000][0], played[1500][0]);
        Near(0.8, HitnormalAt(export, 1500));                               // the kick's, nothing added
        Assert.All([2000, 2500, 3000], time => Assert.StartsWith("soft-hitnormal", played[time][0]));      // of the map's set
        Near(0.6 * level, HitnormalAt(export, 2000));
        Near(0.6 * level * 0.5, HitnormalAt(export, 2500));
        Near(0.6 * level * 0.02, HitnormalAt(export, 3000), 0.3);
        Assert.Equal(played[2000][0], played[2500][0]);                     // the line carries the volume: one file for both
        Assert.Equal([.. new[] { played[2000][0], played[3000][0] }.Order()], export.Defaults.Order());
        Assert.Empty(export.OnlySynths);
        Assert.Equal((export.Moments, export.CustomIndices, export.SampleFiles.Count),
                     StandardExport.Estimate(layers, strictHitnormals: strict, baseBeatmapPath: _basePath, defaultHitnormal: options.DefaultHitnormal));
        if (level == 1) Assert.Equal(File.ReadAllBytes(own), File.ReadAllBytes(Path.Combine(_folder, "own", played[2000][0] + ".wav")));      // as it is
    }

    [Fact]
    public void The_default_hitnormal_is_no_louder_than_the_line_at_a_moment_over_100_percent()
    {
        // A synth (peaking at 0.2) turned up on a whistle, alone: its file is made louder, the default's (0.6, at half) is not.
        // osu! plays a file at the line's percentage, 100 at most: the line, and what both are heard at, worked out by hand.
        string own = Path.Combine(_folder, "own.wav"), synth = Path.Combine(_folder, "synth.wav");
        SoundFiles.Write(own, SoundFiles.Sixteen, Burst(44100, 1, 200, 0.6f));
        AudioFile.WriteWav(synth, Burst(44100, 1, 300, 0.2f));
        foreach (var (db, line, hitnormal, whistle) in new[] { (0.0, 100, 0.300, 0.2000), (2, 89, 0.267, 0.2518), (3, 100, 0.300, 0.2825), (4, 79, 0.237, 0.3170), (6, 100, 0.300, 0.3991) })
        {
            double loudest = Math.Pow(10, db / 20);
            var layers = new[] { new OsuLayer("synth", OsuSampleSet.Drum, OsuHitsound.Whistle, synth, [1000]) { Volume = loudest, Synth = true } };
            var export = StandardExport.Run(layers, Options(Path.Combine(_folder, $"over{db}")) with { SchemaPath = null, DefaultHitnormal = new(own, 0.5) });
            Assert.Empty(export.Warnings);
            var map = OsuFiles.Decode(File.ReadAllText(export.BeatmapPath)).Beatmap!;
            Assert.Equal(line, map.BeatmapTiming.GetTimingPointAtTime(1005).Volume, 0.6);
            Near(hitnormal, HitnormalAt(export, 1000), 0.1);
            Near(whistle, HeardAt(export, 1000, 1), 0.1);
            Assert.Equal((export.Moments, export.CustomIndices, export.SampleFiles.Count), StandardExport.Estimate(layers, defaultHitnormal: new(own, 0.5)));
        }
    }

    [Fact]
    public void The_default_hitnormal_can_also_play_quietly_under_moments_with_only_synths()
    {
        // The synth has the hitnormal: alone at 1000, with a snare at 1500, and a second synth's whistle over it at 2000.
        string own = Path.Combine(_folder, "own.wav"), silent = Path.Combine(_folder, "silent.wav");
        SoundFiles.Write(own, SoundFiles.Sixteen, Burst(44100, 1, 200, 0.8f));
        AudioFile.WriteWav(silent, new AudioBuffer(44100, [new float[4410]]));
        var layers = new[]
        {
            new OsuLayer("bass", OsuSampleSet.Drum, OsuHitsound.Normal, silent, [1000, 1500, 2000]) { Priority = 0, Synth = true },
            new OsuLayer("lead", OsuSampleSet.Drum, OsuHitsound.Whistle, _clap, [2000, 2500]) { Priority = 1, Synth = true },
            new OsuLayer("snare", OsuSampleSet.Normal, OsuHitsound.Clap, _clap, [1500]) { Priority = 2 },
        };
        var options = Options(Path.Combine(_folder, "off")) with { SchemaPath = null };
        var none = StandardExport.Run(layers, options);
        Assert.Equal([1000, 2000], none.OnlySynths);                        // 2500 has no hitnormal at all: the skin's plays there
        var off = StandardExport.Run(layers, options with { OutputFolder = Path.Combine(_folder, "off2"), DefaultHitnormal = new(own) });
        Assert.Equal([1000, 2000], off.OnlySynths);
        Assert.Equal(0, HitnormalAt(off, 1000));
        Near(0.8, HitnormalAt(off, 2500));
        var on = StandardExport.Run(layers, options with { OutputFolder = Path.Combine(_folder, "on"), DefaultHitnormal = new(own, UnderSynths: true) });
        Assert.Empty(on.Warnings);
        Assert.Empty(on.OnlySynths);
        double quiet = 0.8 * Math.Pow(10, DefaultHitnormal.UnderSynthsDb / 20);
        Near(quiet, HitnormalAt(on, 1000));                                 // mixed into the bass's file
        Near(quiet, HitnormalAt(on, 2000));
        Assert.Equal(0, HitnormalAt(on, 1500));                             // the snare makes it a drum's moment
        Near(0.8, HitnormalAt(on, 2500));                                   // no hitnormal: at its own level
        Assert.All([1000, 1500, 2000], time => Assert.StartsWith("drum-hitnormal", Played(on)[time][0]));
        // Where the bass plays too, the file is not the default's alone.
        Assert.Equal([Played(on)[2500][0]], on.Defaults);
        Assert.Equal((on.Moments, on.CustomIndices, on.SampleFiles.Count), StandardExport.Estimate(layers, baseBeatmapPath: _basePath, defaultHitnormal: new(own, UnderSynths: true)));
    }

    [Fact]
    public void Without_the_default_hitnormals_file_the_skins_plays_and_the_export_says_so()
    {
        var options = Options(Path.Combine(_folder, "before")) with { SchemaPath = null, StrictHitnormals = true };
        var before = StandardExport.Run(Layers(), options);
        string gone = Path.Combine(_folder, "gone.wav");
        var export = StandardExport.Run(Layers(), options with { OutputFolder = Path.Combine(_folder, "after"), DefaultHitnormal = new(gone, UnderSynths: true) });
        Assert.Equal($"Default hitnormal missing, so the skin's plays: {gone}", Assert.Single(export.Warnings));
        Assert.Equal(before.SampleFiles, export.SampleFiles);
        Assert.Equal(Played(before), Played(export));
        Assert.Empty(export.Defaults);
    }

    [Fact]
    public void An_earlier_export_keeps_its_numbers_when_only_the_hitnormals_set_changes()
    {
        // As it was written before: the lone clap asked for no normal-hitnormal, not for no soft-hitnormal.
        string schema = Path.Combine(_folder, "schema.json");
        var strict = Options(Path.Combine(_folder, "a")) with { StrictHitnormals = true };
        var first = StandardExport.Run(Layers(), strict);
        string text = File.ReadAllText(schema);
        Assert.Contains("soft-hitnormal", text);
        File.WriteAllText(schema, text.Replace("soft-hitnormal", "normal-hitnormal"));
        var second = StandardExport.Run(Layers(), strict with { OutputFolder = Path.Combine(_folder, "b") });
        Assert.Equal(first.SampleFiles, second.SampleFiles);
        Assert.Equal(first.CustomIndices, second.CustomIndices);
        Assert.Equal(Played(first).OrderBy(x => x.Key).Select(x => string.Join(' ', x.Value)), Played(second).OrderBy(x => x.Key).Select(x => string.Join(' ', x.Value)));
    }

    [Fact]
    public void A_track_turned_up_above_0_dB_is_exported_as_loud_as_it_plays()
    {
        // The hat at 0 dB; the synth (peaking at 0.2) at +6 dB alone, then at +6 dB with the hat, then +4 dB alone.
        string synth = Path.Combine(_folder, "synth.wav");
        AudioFile.WriteWav(synth, Burst(44100, 2, 300, 0.2f));
        double plus6 = Math.Pow(1.4125375446227544, 2), plus4 = Math.Pow(10, 4 / 20.0);
        var layers = new[]
        {
            new OsuLayer("synth", OsuSampleSet.Drum, OsuHitsound.Whistle, synth, [1000, 1500]) { Priority = 0, Volume = plus6 },
            new OsuLayer("synth", OsuSampleSet.Drum, OsuHitsound.Whistle, synth, [2000]) { Priority = 0, Volume = plus4 },
            new OsuLayer("hat", OsuSampleSet.Drum, OsuHitsound.Finish, _clap, [500, 1500]) { Priority = 1 },
        };
        string output = Path.Combine(_folder, "loud");
        var result = StandardExport.Run(layers, Options(output) with { SchemaPath = null, StrictHitnormals = true });
        Assert.Empty(result.Warnings);
        var lines = File.ReadLines(result.BeatmapPath).SkipWhile(l => l != "[TimingPoints]").Skip(1).TakeWhile(l => l.Length > 0)
            .Select(l => l.Split(',')).Select(f => (Time: double.Parse(f[0], System.Globalization.CultureInfo.InvariantCulture), Index: int.Parse(f[4]), Volume: int.Parse(f[5]))).ToList();
        double Heard(double time, string slot)
        {
            var line = lines.Last(l => l.Time <= time);
            string file = Path.Combine(output, $"drum-{slot}{(line.Index == 1 ? "" : line.Index.ToString())}.wav");
            return AudioFile.Read(file).Channels[0].Max(Math.Abs) * (line.Volume / 100.0);
        }
        static void Same(double expected, double heard) => Assert.InRange(20 * Math.Log10(heard / expected), -0.15, 0.15);
        Same(0.5, Heard(500, "hitfinish"));
        Same(0.2 * Math.Pow(10, 6 / 20.0), Heard(1000, "hitwhistle"));
        Same(0.2 * Math.Pow(10, 6 / 20.0), Heard(1500, "hitwhistle"));
        Same(0.5, Heard(1500, "hitfinish"));
        Same(0.2 * Math.Pow(10, 4 / 20.0), Heard(2000, "hitwhistle"));
        Assert.Equal(StandardExport.Estimate(layers).SampleFiles, result.SampleFiles.Count);

        // Up so far that the file is over full scale: limited, and said so.
        var tooLoud = StandardExport.Run([new OsuLayer("clap", OsuSampleSet.Drum, OsuHitsound.Clap, _clap, [1000]) { Volume = 4 }],
                                         Options(Path.Combine(_folder, "too-loud")) with { SchemaPath = null });
        Assert.Single(tooLoud.Limited);
        Assert.InRange(AudioFile.Read(Path.Combine(_folder, "too-loud", tooLoud.SampleFiles[0])).Channels[0].Max(Math.Abs), 0.8, 1);
    }

    [Fact]
    public void Base_map_round_trips_unchanged()
    {
        var result = OsuRoundTrip.Check(_basePath);
        Assert.Null(result.Error);
        Assert.Empty(result.Removed);
        Assert.Empty(result.Added);
    }

    [Fact]
    public void Export_writes_one_object_per_moment_and_one_file_per_used_slot()
    {
        string output = Path.Combine(_folder, "export");
        var layers = Layers();
        var result = StandardExport.Run(layers, Options(output));

        Assert.Equal(4, result.Moments);                 // 1000, 1500 (kick + clap), 2000, 2500
        Assert.Equal(1, result.CustomIndices);
        Assert.Equal(["drum-hitnormal.wav", "normal-hitclap.wav"], result.SampleFiles);
        Assert.Empty(result.Warnings);
        Assert.Equal("AHS - Test (tester) [Hitsounds].osu", Path.GetFileName(result.BeatmapPath));

        // The lone kick at full volume is copied byte for byte; the clap at volume 0.5 is rendered.
        Assert.Equal(File.ReadAllBytes(_kick), File.ReadAllBytes(Path.Combine(output, "drum-hitnormal.wav")));
        using (var reader = new WaveFileReader(Path.Combine(output, "normal-hitclap.wav")))
        {
            Assert.Equal(16, reader.WaveFormat.BitsPerSample);
            Assert.Equal(48000, reader.WaveFormat.SampleRate);
            Assert.Equal(2, reader.WaveFormat.Channels);
        }
        float peak = AudioFile.Read(Path.Combine(output, "normal-hitclap.wav")).Channels[0].Max(Math.Abs);
        Assert.Equal(0.5 * 0.5, peak, 3);

        var check = ExportCheck.Run(result, layers);
        Assert.Equal(5, check.Hits);
        Assert.Equal(5, check.HitsPlaced);
        Assert.Equal(6, check.Lookups);                  // four hitnormals and two claps
        Assert.Equal(5, check.LookupsFound);
        Assert.Equal(["soft-hitnormal"], check.MissingFiles);     // 2500 has no kick: the skin's hitnormal plays, of the map's set
        Assert.Empty(check.UnusedFiles);
        Assert.Equal(100, check.MinVolume);           // the base map's 60 % lines do not scale the hitsounds down
        Assert.Equal(1, check.MaxIndex);
        Assert.True(check.RoundTrip.Identical);

        // One index and one volume throughout, so the index rides on the red line and no green
        // line is needed (the base map's slider-velocity line is not kept in a hitsound-only map).
        var timing = File.ReadLines(result.BeatmapPath).SkipWhile(l => l != "[TimingPoints]").Skip(1).TakeWhile(l => l.Length > 0).ToList();
        Assert.Equal(["1000,500,4,2,1,100,1,0"], timing);
        var objectTimes = File.ReadLines(result.BeatmapPath).SkipWhile(l => l != "[HitObjects]").Skip(1).TakeWhile(l => l.Length > 0)
            .Select(l => l.Split(',')[2]).ToList();
        Assert.Equal(["1000", "1500", "2000", "2500"], objectTimes);   // 1000.4, 1499.6 and 1500.2 rounded and grouped
    }

    [Fact]
    public void Budget_estimate_matches_what_the_export_writes()
    {
        var layers = Layers().Append(new OsuLayer("kick 2", OsuSampleSet.Drum, OsuHitsound.Normal, _clap, [2000]) { Priority = 0 }).ToArray();
        var estimate = StandardExport.Estimate(layers, strictHitnormals: false);
        var result = StandardExport.Run(layers, Options(Path.Combine(_folder, "budget")));
        Assert.Equal((result.Moments, result.CustomIndices, result.SampleFiles.Count), estimate);
    }

    [Fact]
    public void Saved_schema_keeps_indices_and_new_mixes_get_new_ones()
    {
        var first = StandardExport.Run(Layers(), Options(Path.Combine(_folder, "a")));
        string schema = File.ReadAllText(Path.Combine(_folder, "schema.json"));

        var second = StandardExport.Run(Layers(), Options(Path.Combine(_folder, "b")));
        Assert.Equal(first.SampleFiles, second.SampleFiles);
        Assert.Equal(schema, File.ReadAllText(Path.Combine(_folder, "schema.json")));

        // A second kick sound at the same moment as the first cannot share the drum-hitnormal file.
        var layers = Layers().Append(new OsuLayer("kick 2", OsuSampleSet.Drum, OsuHitsound.Normal, _clap, [2000]) { Priority = 0 }).ToArray();
        var third = StandardExport.Run(layers, Options(Path.Combine(_folder, "c")));
        Assert.Equal(2, third.CustomIndices);
        Assert.Contains("drum-hitnormal.wav", third.SampleFiles);
        Assert.Contains("drum-hitnormal2.wav", third.SampleFiles);
    }

    [Fact]
    public void Two_lanes_on_one_moment_are_mixed_into_one_file_and_limited()
    {
        // As Hitsound Studio does: two hitnormal sounds at one moment are summed into one bounced
        // file for that moment's index; both lanes are heard, neither wins. A sum over the ceiling
        // is limited instead of clipping.
        string loud = Path.Combine(_folder, "loud.wav");
        AudioFile.WriteWav(loud, Burst(44100, channels: 1, frequency: 60, peak: 0.8f));
        var layers = new[]
        {
            new OsuLayer("kick", OsuSampleSet.Drum, OsuHitsound.Normal, _kick, [1000, 2000]) { Priority = 0 },
            new OsuLayer("sub", OsuSampleSet.Soft, OsuHitsound.Normal, loud, [2000]) { Priority = 1 },
        };
        string output = Path.Combine(_folder, "together");
        var result = StandardExport.Run(layers, Options(output));
        Assert.Equal(2, result.Moments);
        Assert.Equal(2, result.CustomIndices);               // the kick alone, and the kick + sub mix
        string mixed = result.SampleFiles.Single(f => f != "drum-hitnormal.wav");
        Assert.StartsWith("drum-hitnormal", mixed);          // the higher lane picks the sample set only
        var alone = AudioFile.Read(Path.Combine(output, "drum-hitnormal.wav"));
        var both = AudioFile.Read(Path.Combine(output, mixed));
        double Rms(AudioBuffer a) => Math.Sqrt(a.Channels[0].Average(x => (double)x * x));
        Assert.True(Rms(both) > Rms(alone) * 1.5, $"the mix ({Rms(both):0.000}) should hold both sounds ({Rms(alone):0.000} alone)");
        Assert.True(both.Channels[0].Max(Math.Abs) <= Math.Pow(10, -0.3 / 20) + 1e-3);    // limited at -0.3 dBFS
        Assert.Equal(20 * Math.Log10(1.6) + 0.3, Assert.Single(result.Limited).Db, 1);
        Assert.Equal(mixed, result.Limited[0].Key + ".wav");
    }

    /// <summary>The volume of the line in force at a time, 0 to 1.</summary>
    private static double LineAt(StandardExportResult result, double time) =>
        File.ReadLines(result.BeatmapPath).SkipWhile(l => l != "[TimingPoints]").Skip(1).TakeWhile(l => l.Length > 0).Select(l => l.Split(','))
            .Last(f => double.Parse(f[0], System.Globalization.CultureInfo.InvariantCulture) <= time)[5] is var volume ? int.Parse(volume) / 100.0 : 0;

    [Fact]
    public void Sounds_too_loud_together_go_by_the_green_line_where_it_has_room()
    {
        // Each fits, the two together peak at 1.6. At half volume that is 0.8: nothing has to be held down.
        string sub = Path.Combine(_folder, "sub.wav");
        AudioFile.WriteWav(sub, Burst(44100, channels: 1, frequency: 60, peak: 0.8f));
        OsuLayer[] At(double volume) => [new("kick", OsuSampleSet.Drum, OsuHitsound.Normal, _kick, [1000]) { Volume = volume }, new("sub", OsuSampleSet.Drum, OsuHitsound.Normal, sub, [1000]) { Volume = volume, Priority = 1 }];
        StandardExportResult Run(string name, double volume) => StandardExport.Run(At(volume), Options(Path.Combine(_folder, name)) with { SchemaPath = null });
        double PeakOf(string name) => AudioFile.Read(Path.Combine(_folder, name, "drum-hitnormal.wav")).Channels[0].Max(Math.Abs);

        var half = Run("half", 0.5);
        Assert.Empty(half.Limited);
        Assert.Single(half.SampleFiles);
        Assert.InRange(PeakOf("half"), 0.7, 0.967);
        Assert.InRange(PeakOf("half") * LineAt(half, 1000), 0.79, 0.81);
        // At full volume the line has no room; a little under it, what it has helps some.
        var full = Run("full", 1);
        var under = Run("under", 0.7);
        Assert.Equal((4.4, 1.4), (Math.Round(full.Limited.Single().Db, 1), Math.Round(under.Limited.Single().Db, 1)));
        Assert.Equal(0.99, LineAt(under, 1000), 0.011);

        // Two that are loud one after the other fit in one file as they are.
        var late = new float[8820];
        Array.Copy(Burst(44100, 1, 60, 0.8f).Channels[0], 0, late, 4410, 4410);
        AudioFile.WriteWav(sub, new AudioBuffer(44100, [late]));
        Assert.Empty(Run("apart", 1).Limited);
        Assert.Equal(0.5, LineAt(Run("apart half", 0.5), 1000));
    }

    [Fact]
    public void The_line_does_not_go_up_under_the_skins_own_hitnormal()
    {
        // A clap alone: the skin's hitnormal plays with it, by the line only. Louder than full scale or not, the line is the same.
        string loud = Path.Combine(_folder, "loud.wav");
        AudioFile.WriteWav(loud, Burst(44100, channels: 1, frequency: 60, peak: 1.4f));
        StandardExportResult Run(string name, string clap) =>
            StandardExport.Run([new("clap", OsuSampleSet.Drum, OsuHitsound.Clap, clap, [1000]) { Volume = 0.5 }], Options(Path.Combine(_folder, name)) with { SchemaPath = null, StrictHitnormals = true });
        Assert.Equal(LineAt(Run("quiet", _clap), 1000), LineAt(Run("over", loud), 1000));
    }

    [Fact]
    public void Room_on_the_line_does_not_double_the_files()
    {
        // 40 pairs that are too loud together, each at full volume (where nothing helps) and at half volume (where a file of its own would).
        var layers = new List<OsuLayer>();
        for (int i = 0; i < 40; i++)
        {
            string file = Path.Combine(_folder, $"hit{i}.wav");
            AudioFile.WriteWav(file, Burst(44100, channels: 1, frequency: 60 + i, peak: 0.8f));
            layers.Add(new("a", OsuSampleSet.Drum, OsuHitsound.Normal, _kick, [1000 + 100 * i]));
            layers.Add(new("b", OsuSampleSet.Drum, OsuHitsound.Normal, file, [1000 + 100 * i]) { Priority = 1 });
            layers.Add(new("a", OsuSampleSet.Drum, OsuHitsound.Normal, _kick, [1050 + 100 * i]) { Volume = 0.5 });
            layers.Add(new("b", OsuSampleSet.Drum, OsuHitsound.Normal, file, [1050 + 100 * i]) { Volume = 0.5, Priority = 1 });
        }
        var both = StandardExport.Run(layers, Options(Path.Combine(_folder, "both")) with { SchemaPath = null });
        Assert.Equal((48, 40), (both.SampleFiles.Count, both.Limited.Count));
        // Without the loud ones no file is needed twice, and none is limited.
        var quiet = StandardExport.Run([.. layers.Where(l => l.Volume < 1)], Options(Path.Combine(_folder, "quiet")) with { SchemaPath = null });
        Assert.Equal((40, 0), (quiet.SampleFiles.Count, quiet.Limited.Count));
    }

    [Fact]
    public void The_line_goes_up_by_what_is_needed_and_by_no_more_than_all_moments_of_a_file_have_room_for()
    {
        // 0.8 and 0.33 are 1.4 dB over the ceiling together. Lines at 85 % have 1.4 dB of room, those at 95 % 0.4.
        var layers = new List<OsuLayer>();
        void Add(string name, params (double Time, double Volume)[] at)
        {
            string file = Path.Combine(_folder, name + ".wav");
            AudioFile.WriteWav(file, Burst(44100, channels: 1, frequency: 60, peak: 0.33f));
            foreach (var (time, volume) in at)
            {
                layers.Add(new("a", OsuSampleSet.Drum, OsuHitsound.Normal, _kick, [time]) { Volume = volume });
                layers.Add(new("b", OsuSampleSet.Drum, OsuHitsound.Normal, file, [time]) { Volume = volume, Priority = 1 });
            }
        }
        Add("all have room", (1000, 0.85), (1500, 0.8));
        Add("one has less", (2000, 0.95), (2500, 0.95));
        Add("one has none", (3000, 1));
        var result = StandardExport.Run(layers, Options(Path.Combine(_folder, "room")) with { SchemaPath = null });
        Assert.Equal((3, 2), (result.SampleFiles.Count, result.Limited.Count));
        Assert.Equal([1, 1.4], result.Limited.Select(l => Math.Round(l.Db, 1)).Order());
        foreach (var (time, volume) in new[] { (1000, 0.85), (1500, 0.8) }) Assert.InRange(HitnormalAt(result, time), 1.13 * volume * 0.99, 1.13 * volume * 1.01);
        // A sound they share in another slot: one more level of it, not one for each moment.
        foreach (double time in new[] { 1000, 1500 }) layers.Add(new("hat", OsuSampleSet.Drum, OsuHitsound.Whistle, _clap, [time]) { Volume = time == 1000 ? 0.85 : 0.8 });
        layers.Add(new("hat", OsuSampleSet.Drum, OsuHitsound.Whistle, _clap, [4000]));
        var shared = StandardExport.Run(layers, Options(Path.Combine(_folder, "shared")) with { SchemaPath = null });
        Assert.Equal((3 + 2, 2), (shared.SampleFiles.Count, shared.Limited.Count));
    }

    [Fact]
    public void A_sound_in_many_files_is_decoded_once()
    {
        var sounds = new DecodedSounds();
        Parallel.For(0, 200, i => sounds.Read(i % 2 == 0 ? _kick : _clap));
        Assert.Equal((2, 4L * (4410 + 2 * 4800)), sounds.Work);
        Assert.Equal(0.8, sounds.PeakOf(_kick), 3);
        // Kept up to so many bytes: the one used last stays.
        var few = new DecodedSounds(4 * 4410);
        Assert.Same(few.Read(_kick), few.Read(_kick));
        few.Read(_clap);
        Assert.Equal((2, 4L * 2 * 4800), few.Work);
        few.Read(_kick);
        Assert.Equal((3, 4L * 4410), few.Work);
        Assert.Throws<FileNotFoundException>(() => few.Read(Path.Combine(_folder, "none.wav")));
        Assert.Equal(4L * 4410, few.Work.Bytes);
    }

    [Fact]
    public void A_late_peak_is_trimmed_to_the_5_ms_rule_quietly()
    {
        // 20 ms of silence, then the burst: its peak comes 20 ms in.
        string late = Path.Combine(_folder, "late.wav");
        var burst = Burst(44100, 1, 60, 0.8f);
        var padded = new float[882 + burst.Channels[0].Length];
        Array.Copy(burst.Channels[0], 0, padded, 882, burst.Channels[0].Length);
        SoundFiles.Write(late, SoundFiles.Sixteen, new AudioBuffer(44100, [padded]));
        Assert.Equal(20, SampleChecks.FirstPeakMs(AudioFile.Read(late))!.Value, 1);
        var layers = new[] { new OsuLayer("kick", OsuSampleSet.Drum, OsuHitsound.Normal, late, [1000]) };
        var trimmed = StandardExport.Run(layers, Options(Path.Combine(_folder, "trim")));
        Assert.True(SampleChecks.FirstPeakMs(AudioFile.Read(Path.Combine(_folder, "trim", "drum-hitnormal.wav")))!.Value <= 1.1);
        Assert.DoesNotContain(trimmed.Warnings, w => w.Contains("5 ms") || w.Contains("peak"));
        var kept = StandardExport.Run(layers, Options(Path.Combine(_folder, "keep")) with { TrimLatePeaks = false, SchemaPath = null });
        Assert.Equal(File.ReadAllBytes(late), File.ReadAllBytes(Path.Combine(_folder, "keep", "drum-hitnormal.wav")));
    }

    [Fact]
    public void A_quieter_sound_keeps_its_level_to_half_a_step_however_quiet_it_is()
    {
        // Kick at 100 % and clap at 98 % (0.3 dB) on one moment: with 1 dB steps the clap plays at the
        // green line's volume (copied, not rendered); exactly, its level is baked into its file.
        var layers = new[]
        {
            new OsuLayer("kick", OsuSampleSet.Drum, OsuHitsound.Normal, _kick, [1000]) { Priority = 0 },
            new OsuLayer("clap", OsuSampleSet.Normal, OsuHitsound.Clap, _clap, [1000]) { Priority = 1, Volume = 0.98 },
        };
        var loose = StandardExport.Run(layers, Options(Path.Combine(_folder, "loose")) with { LevelStepDb = 1, SchemaPath = null });
        Assert.Equal(File.ReadAllBytes(_clap), File.ReadAllBytes(Path.Combine(_folder, "loose", "normal-hitclap.wav")));
        var exact = StandardExport.Run(layers, Options(Path.Combine(_folder, "exact")) with { SchemaPath = null });
        Assert.NotEqual(File.ReadAllBytes(_clap), File.ReadAllBytes(Path.Combine(_folder, "exact", "normal-hitclap.wav")));
        // Clap at every level under the kick: the file is within half a step of it.
        float whole = AudioFile.Read(_clap).Channels[0].Max(Math.Abs);
        foreach (double volume in new[] { 0.9, 0.62, 0.35, 0.2, 0.13 })
        {
            string folder = Path.Combine(_folder, $"level{volume * 100:0}");
            StandardExport.Run([layers[0], layers[1] with { Volume = volume }], Options(folder) with { LevelStepDb = 1, SchemaPath = null });
            float heard = AudioFile.Read(Path.Combine(folder, "normal-hitclap.wav")).Channels[0].Max(Math.Abs);
            Assert.InRange(20 * Math.Log10(heard / whole / volume), -0.55, 0.55);
        }
        // A moment under osu!'s quietest line, 8 %: the green line stays there and the file carries the rest.
        var quiet = new[] { new OsuLayer("kick", OsuSampleSet.Drum, OsuHitsound.Normal, _kick, [1000]) { Volume = 0.02 } };
        var low = StandardExport.Run(quiet, Options(Path.Combine(_folder, "low")) with { SchemaPath = null });
        var timing = File.ReadLines(low.BeatmapPath).SkipWhile(l => l != "[TimingPoints]").Skip(1).TakeWhile(l => l.Length > 0).ToList();
        Assert.All(timing, l => Assert.Equal("8", l.Split(',')[5]));
        float peak = AudioFile.Read(Path.Combine(_folder, "low", "drum-hitnormal.wav")).Channels[0].Max(Math.Abs);
        Near(0.8 * 0.02, peak * 0.08, 0.05);
        // Whole steps go into the files and the lines have the rest, so a curve down there makes few of them.
        double[] volumes = [0.078, 0.07, 0.065, 0.06, 0.055, 0.05, 0.045, 0.041];
        var curve = StandardExport.Run([.. volumes.Select((v, i) => new OsuLayer("kick", OsuSampleSet.Drum, OsuHitsound.Normal, _kick, [1000 + 500 * i]) { Volume = v })],
                                       Options(Path.Combine(_folder, "curve")) with { SchemaPath = null });
        Assert.Equal(2, curve.SampleFiles.Count);
        for (int i = 0; i < volumes.Length; i++) Near(0.8 * volumes[i], HitnormalAt(curve, 1000 + 500 * i), 0.6);       // a line is a whole percent
    }

    [Fact]
    public void A_rendered_sound_over_full_scale_keeps_its_peak_where_the_green_line_has_room()
    {
        // Peaks at 1.4 (a loud sound panned to one side) and plays at half amplitude: nothing about it needs limiting.
        string renders = Path.Combine(_folder, "renders");
        Directory.CreateDirectory(renders);
        string loud = Path.Combine(renders, "loud.wav");
        AudioFile.WriteWav(loud, new AudioBuffer(44100, [Enumerable.Range(0, 4410).Select(i => (float)(1.4 * Math.Cos(i * 0.05) * Math.Exp(-i / 900.0))).ToArray()]));
        double half = 0.5;
        var layer = new OsuLayer("loud", OsuSampleSet.Drum, OsuHitsound.Normal, loud, [1000]);
        var options = Options(Path.Combine(_folder, "room")) with { SchemaPath = null, RenderFolder = renders };
        var result = StandardExport.Run([layer with { Volume = half }], options);
        Assert.Empty(result.Limited);
        double line = double.Parse(File.ReadLines(result.BeatmapPath).SkipWhile(l => l != "[TimingPoints]").Skip(1).TakeWhile(l => l.Length > 0).Last().Split(',')[5], System.Globalization.CultureInfo.InvariantCulture) / 100;
        float peak = AudioFile.Read(Path.Combine(_folder, "room", "drum-hitnormal.wav")).Channels[0].Max(Math.Abs);
        Assert.InRange(peak, 0.9, 1);
        Assert.Equal(0.7, peak * line, 1);
        // At full volume there is no room left: held under the ceiling, and said.
        var full = StandardExport.Run([layer], options with { OutputFolder = Path.Combine(_folder, "full") });
        Assert.Single(full.Limited);
    }

    [Fact]
    public void Sample_format_mono_at_a_lower_rate_or_ogg_that_keeps_the_timing()
    {
        var layers = new[] { new OsuLayer("clap", OsuSampleSet.Normal, OsuHitsound.Clap, _clap, [1000]) };
        var small = StandardExport.Run(layers, Options(Path.Combine(_folder, "small")) with { SchemaPath = null, Format = new SampleFormat("wav", 22050, Mono: true) });
        using (var reader = new WaveFileReader(Path.Combine(_folder, "small", "normal-hitclap.wav")))
        {
            Assert.Equal(22050, reader.WaveFormat.SampleRate);
            Assert.Equal(1, reader.WaveFormat.Channels);
        }
        Assert.Equal(new SampleFormat("wav", 22050, true).EstimateBytes(0.1, 48000, 2), new FileInfo(Path.Combine(_folder, "small", "normal-hitclap.wav")).Length, 0.02 * 4500);
        // OGG Vorbis keeps the timing: same length back, the peak still within 5 ms.
        var ogg = StandardExport.Run(layers, Options(Path.Combine(_folder, "ogg")) with { SchemaPath = null, Format = new SampleFormat("ogg", OggQuality: 0.4) });
        Assert.Equal(["normal-hitclap.ogg"], ogg.SampleFiles);
        string oggFile = Path.Combine(_folder, "ogg", "normal-hitclap.ogg");
        Assert.DoesNotContain(SampleChecks.Check(oggFile), problem => problem.Contains("later than 5 ms"));
        var back = AHS.Core.Audio.AudioFile.Read(oggFile);
        Assert.InRange(back.Length, 0.1 * 48000 - 64, 0.1 * 48000 + 64);
        Assert.True(new FileInfo(oggFile).Length < new FileInfo(Path.Combine(_folder, "small", "normal-hitclap.wav")).Length * 4);
    }

    [Fact]
    public void Stereo_share_tells_panned_from_centred()
    {
        var sine = Enumerable.Range(0, 4800).Select(i => MathF.Sin(i * 0.1f)).ToArray();
        Assert.Equal(0, SampleChecks.StereoShare(new AHS.Core.Audio.AudioBuffer(48000, [sine, sine])), 6);
        Assert.Equal(1, SampleChecks.StereoShare(new AHS.Core.Audio.AudioBuffer(48000, [sine, new float[4800]])), 6);
        Assert.Equal(0, SampleChecks.StereoShare(new AHS.Core.Audio.AudioBuffer(48000, [sine])));
    }

    [Fact]
    public void Missing_sample_is_reported_and_not_written()
    {
        var layers = new[] { new OsuLayer("ghost", OsuSampleSet.Soft, OsuHitsound.Whistle, Path.Combine(_folder, "none.wav"), [1000]) };
        var result = StandardExport.Run(layers, Options(Path.Combine(_folder, "export")));
        Assert.Empty(result.SampleFiles);
        Assert.Single(result.Warnings);
        Assert.Equal(1, result.Moments);
    }

    private static AudioBuffer Burst(int rate, int channels, double frequency, float peak)
    {
        int length = rate / 10;
        var data = new float[channels][];
        for (int c = 0; c < channels; c++)
        {
            data[c] = new float[length];
            for (int i = 0; i < length; i++)
                data[c][i] = (float)(peak * Math.Cos(2 * Math.PI * frequency * i / rate) * Math.Exp(-30.0 * i / rate));
        }
        return new AudioBuffer(rate, data);
    }
}
