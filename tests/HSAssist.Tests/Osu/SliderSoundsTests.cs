using System.Text.Json;
using HSAssist.Core.Audio;
using HSAssist.Osu;

namespace HSAssist.Tests.Osu;

/// <summary>Hits that land on no object: on a slider tick they play a bit quieter, and an export leaves none of an earlier one's sounds in a slider.</summary>
public sealed class SliderSoundsTests : IDisposable
{
    private const string Normal = "A - T (c) [Normal].osu", Other = "A - T (c) [Other].osu";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hsassist-sliders-" + Guid.NewGuid().ToString("N"));
    private string Mapset => Path.Combine(_root, "Songs", "1 Made up");
    private string Work => Path.Combine(_root, "project", "osu");
    private string In(string name) => Path.Combine(Mapset, name);
    private readonly string _kick, _hat, _rim;

    // Two sliders, each of them 140 px a beat (500 ms): 2000 to 3500 with ticks at 2500 and 3000, and 5000 to 7000 and back at
    // 6000, with ticks at 5500 and 6500.
    private static string Map(string version, params string[] lines) => $"""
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
        0,500,4,2,0,60,1,0
        {string.Join("\n", lines)}

        [HitObjects]
        256,192,1000,1,0,0:0:0:0:
        0,192,2000,2,0,L|420:192,1,420
        256,192,4000,1,0,0:0:0:0:
        0,192,5000,2,0,L|280:192,2,280
        256,192,8000,1,0,0:0:0:0:
        """.ReplaceLineEndings("\r\n");

    public SliderSoundsTests()
    {
        Directory.CreateDirectory(Mapset);
        File.WriteAllText(In(Normal), Map("Normal"));
        string Sound(string name, double hz, double level)
        {
            string file = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "samples")).FullName, name + ".wav");
            AudioFile.WriteWav(file, new AudioBuffer(44100, [[.. Enumerable.Range(0, 4410).Select(i => (float)(level * Math.Cos(2 * Math.PI * hz * i / 44100) * Math.Exp(-i / 800.0)))]]));
            return file;
        }
        (_kick, _hat, _rim) = (Sound("kick", 60, 0.8), Sound("hat", 4000, 0.6), Sound("rim", 900, 0.4));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private ApplyOptions Options => new() { MapsetFolder = Mapset, Difficulties = [Normal], WorkFolder = Work, HitsOnNoObject = true };

    private OsuLayer[] Layers(double[] hats, params double[] rims) =>
    [
        new("kick", OsuSampleSet.Drum, OsuHitsound.Normal, _kick, [1000, 2000, 4000, 5000, 8000]) { Priority = 0 },
        .. hats.Length == 0 ? Array.Empty<OsuLayer>() : [new("hat", OsuSampleSet.Soft, OsuHitsound.Whistle, _hat, hats) { Priority = 1 }],
        .. rims.Length == 0 ? Array.Empty<OsuLayer>() : [new("rim", OsuSampleSet.Normal, OsuHitsound.Clap, _rim, rims) { Priority = 2 }],
    ];

    private ApplyPlan Export(OsuLayer[] layers, ApplyOptions? options = null) { var plan = MapsetApply.Plan(layers, options ?? Options); MapsetApply.Write(plan); return plan; }

    /// <summary>The file of the mapset a slider plays at a moment within it, as a tick or a slide; null: it has none, so the skin's plays.</summary>
    private string? InSlider(double at, string sound = "slidertick", string difficulty = Normal)
    {
        var line = Line(at, difficulty);
        string stem = $"{line.Set}-{sound}{(line.Number == 1 ? "" : line.Number)}";
        return line.Number == 0 ? null : OsuFiles.SampleFormats.Select(e => stem + e).FirstOrDefault(f => File.Exists(In(f)));
    }

    /// <summary>What a slider's tick plays: "hat" (4000 Hz), "rim" (900 Hz) or null, the skin's.</summary>
    private string? OnTick(double at)
    {
        if (InSlider(at) is not { } file) return null;
        var x = AudioFile.Read(In(file)).Channels[0];
        return Enumerable.Range(1, 999).Count(i => x[i] < 0 != x[i - 1] < 0) > 100 ? "hat" : "rim";
    }

    private (string Set, int Number, double Volume) Line(double at, string difficulty = Normal)
    {
        var map = OsuFiles.Decode(File.ReadAllText(In(difficulty))).Beatmap!;
        var line = map.BeatmapTiming.GetTimingPointAtTime(at + 2);
        return (SilentSlides.SetOf(line, SilentSlides.SetOf(map)), line.SampleIndex, line.Volume);
    }

    private double Peak(string file) => AudioFile.Read(In(file)).Channels.SelectMany(c => c).Max(Math.Abs);

    private string[] SliderFiles => [.. Directory.GetFiles(Mapset, "*-slider*").Select(f => Path.GetFileName(f)!).Order()];

    /// <summary>An export of 0.1 or 0.2.0 that put a sound on a slider's body: the file, its line, and a backup without hashes.</summary>
    private void Earlier(string file, params string[] lines)
    {
        File.Copy(_hat, In(file));
        File.WriteAllText(In(Normal), Map("Normal", lines));
        string backup = Directory.CreateDirectory(Path.Combine(Work, "backups", "20261216-164307")).FullName;
        Directory.CreateDirectory(Path.Combine(backup, "files"));
        File.WriteAllText(Path.Combine(backup, "manifest.json"), JsonSerializer.Serialize(new { mapsetFolder = Mapset, time = new DateTime(2026, 12, 16), created = new[] { file }, replaced = new[] { Normal }, removed = Array.Empty<string>(), complete = true, restored = false }));
    }

    [Theory]
    [InlineData("wav")]
    [InlineData("ogg")]
    public void A_hit_on_a_slider_tick_plays_there_6_dB_quieter_and_one_beside_it_is_dropped(string format)
    {
        var plan = Export(Layers([1000, 2500, 2750]), Options with { Format = new SampleFormat(format) });
        var d = plan.Difficulties.Single();
        Assert.Equal((5, 1, 1), (d.Matched, d.OnTicks, d.Dropped));
        var found = ExportSummary.Of(plan);
        Assert.Equal((5, 1, 1), (found.OnObjects, found.OnTicks, found.Dropped));
        Assert.Equal("5 hits on objects  ·  1 on slider ticks  ·  1 dropped", found.HitsText);
        Assert.Equal(["Normal: 1 of 7 hits land on no object or slider tick and are dropped"], found.DroppedLines);

        Assert.Equal([$"soft-slidertick100.{format}"], SliderFiles);
        Assert.Equal(SliderFiles[0], InSlider(2500));
        Assert.Null(InSlider(2750));
        Assert.Null(InSlider(3000));
        string hat = plan.Export.SampleFiles.Single(f => f.StartsWith("soft-hitwhistle", StringComparison.Ordinal));
        // osu! plays a whistle at 85 % of its line and a tick at all of it: the file has that difference too.
        Assert.Equal(0.501 * 0.85, Peak(SliderFiles[0]) / Peak(hat), format == "wav" ? 0.001 : 0.05);
    }

    [Fact]
    public void The_default_hitnormal_is_heard_under_a_click_and_not_on_a_slider_tick()
    {
        string own = Path.Combine(_root, "samples", "own.wav");
        AudioFile.WriteWav(own, new AudioBuffer(44100, [[.. Enumerable.Range(0, 4410).Select(i => (float)(0.9 * Math.Cos(2 * Math.PI * 200 * i / 44100) * Math.Exp(-i / 800.0)))]]));
        // The hat has no kick under it at the tick (2500) and at the last circle (8000).
        var layers = Layers([2500, 8000]);
        layers[0] = layers[0] with { TimesMs = [1000, 2000, 4000, 5000] };
        var plan = Export(layers, Options with { DefaultHitnormal = new(own) });
        Assert.Equal(1, plan.Difficulties[0].OnTicks);
        Assert.Equal("hat", OnTick(2500));
        Assert.Equal(0.6 * 0.85 * Math.Pow(10, SliderSounds.TickDb / 20), Peak(InSlider(2500)!), 0.02);
        var last = Line(8000);
        Assert.Equal(0.9, Peak($"soft-hitnormal{(last.Number == 1 ? "" : last.Number)}.wav"), 0.01);
    }

    [Fact]
    public void Without_the_option_a_hit_on_a_tick_is_dropped_too()
    {
        var plan = Export(Layers([2500, 2750]), Options with { HitsOnNoObject = false });
        Assert.Equal((0, 2), (plan.Difficulties.Single().OnTicks, plan.Difficulties.Single().Dropped));
        Assert.Equal("Normal: 2 of 7 hits land on no object and are dropped", ExportSummary.Of(plan).DroppedLines.Single());
        Assert.Empty(SliderFiles);
    }

    /// <summary>Regression: the ticks' sounds are numbered anew each time, and the old tick kept its line: it played the sound that has its number now.</summary>
    [Fact]
    public void A_hit_that_left_a_tick_is_not_heard_there_any_more()
    {
        Export(Layers([2500]));
        Assert.Equal(("hat", null), (OnTick(2500), OnTick(3000)));
        Export(Layers([], 3000));
        Assert.Equal((null, "rim"), (OnTick(2500), OnTick(3000)));
        Assert.Single(SliderFiles);

        Export(Layers([5500], 6500));
        Assert.Equal((null, null, "hat", "rim"), (OnTick(2500), OnTick(3000), OnTick(5500), OnTick(6500)));
        Assert.Equal(2, SliderFiles.Length);

        // Off again: the map is as it would be without them.
        Export(Layers([5500], 6500), Options with { HitsOnNoObject = false });
        Assert.Empty(SliderFiles);
        Assert.All(new[] { 2500.0, 3000, 5500, 6500 }, t => Assert.NotInRange(Line(t).Number, 100, int.MaxValue));
    }

    /// <summary>What 0.2.0 put on slider bodies goes with the next export, and nothing else in the slider changes.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_sound_an_earlier_export_put_on_a_slider_body_goes(bool ticks)
    {
        Earlier("soft-sliderslide100.wav", "2750,-100,4,2,100,45,0,0", "3500,-100,4,2,0,60,0,0", "5600,-50,4,2,0,60,0,0");
        Assert.Equal("soft-sliderslide100.wav", InSlider(2800, "sliderslide"));
        var plan = Export(Layers([]), Options with { HitsOnNoObject = ticks });
        Assert.Contains(plan.Files, f => f is { Name: "soft-sliderslide100.wav", Action: "remove" });
        Assert.Empty(SliderFiles);
        // The slider goes on as its head has it.
        Assert.Equal(Line(2000), Line(2800));
        Assert.Equal(("soft", 0, 60.0), Line(3500));
        Assert.Contains("5600,-50,", File.ReadAllText(In(Normal)));          // a line of the mapper's own inside a slider
        Assert.True(File.Exists(Path.Combine(Directory.GetDirectories(Path.Combine(Work, "backups")).Max()!, "files", "soft-sliderslide100.wav")));
    }

    /// <summary>A slider's end, or a circle after it, may have gone by the line in the slider: it keeps what it plays.</summary>
    [Fact]
    public void Hits_that_went_by_such_a_line_keep_their_sound()
    {
        File.Copy(_rim, In("soft-hitnormal100.wav"));
        Earlier("soft-sliderslide100.wav", "2750,-100,4,2,100,45,0,0", "7500,-100,4,2,0,60,0,0");
        Export([new("kick", OsuSampleSet.Drum, OsuHitsound.Normal, _kick, [1000, 8000])]);
        Assert.Equal([], SliderFiles);
        Assert.NotEqual(100, Line(2800).Number);
        Assert.Equal(("soft", 100, 45.0), Line(3500));
        Assert.Equal(("soft", 100, 45.0), Line(4000));
        Assert.Equal(("soft", 100, 45.0), Line(6000));
        Assert.True(File.Exists(In("soft-hitnormal100.wav")));
    }

    [Fact]
    public void A_slider_sound_that_another_difficulty_plays_stays()
    {
        Earlier("soft-sliderslide100.wav", "2750,-100,4,2,100,45,0,0", "3500,-100,4,2,0,60,0,0");
        File.WriteAllText(In(Other), Map("Other", "2750,-100,4,2,100,45,0,0", "3500,-100,4,2,0,60,0,0"));
        Export(Layers([]));
        Assert.Equal(["soft-sliderslide100.wav"], SliderFiles);
        Assert.Null(InSlider(2800, "sliderslide"));
        Assert.Equal("soft-sliderslide100.wav", InSlider(2800, "sliderslide", Other));
        // That one exported into as well: nothing plays it any more.
        Export(Layers([]), Options with { Difficulties = [Normal, Other] });
        Assert.Empty(SliderFiles);
    }

    [Fact]
    public void The_mapsets_own_slider_sounds_are_left_alone()
    {
        File.Copy(_hat, In("soft-sliderslide100.wav"));
        File.Copy(_hat, In("soft-slidertick100.wav"));
        File.WriteAllText(In(Normal), Map("Normal", "2750,-100,4,2,100,45,0,0", "3500,-100,4,2,0,60,0,0"));
        Export(Layers([2500]));
        Assert.Equal("soft-sliderslide100.wav", InSlider(2800, "sliderslide"));
        Assert.Equal(["soft-sliderslide100.wav", "soft-slidertick100.wav", "soft-slidertick101.wav"], SliderFiles);
        Assert.Equal("soft-slidertick101.wav", InSlider(2500));         // a number of its own
        Assert.Equal(File.ReadAllBytes(_hat), File.ReadAllBytes(In("soft-slidertick100.wav")));
    }

    [Fact]
    public void With_muted_slides_an_old_sound_becomes_an_empty_one()
    {
        Earlier("soft-sliderslide100.wav", "2750,-100,4,2,100,45,0,0", "3500,-100,4,2,0,60,0,0", "4000,-100,4,2,100,60,0,0", "5400,-100,4,2,0,60,0,0");
        var plan = Export([new("kick", OsuSampleSet.Drum, OsuHitsound.Normal, _kick, [1000, 8000])], Options with { MuteSliderSlides = true });
        Assert.Contains(plan.Files, f => f is { Name: "soft-sliderslide100.wav", Action: "replace", Kind: "silent slide" });
        Assert.All(SliderFiles, f => Assert.True(SilentSlides.Is(In(f)), f));
        Assert.Contains("soft-sliderslide100.wav", SliderFiles);        // the slider at 5000 still has the number
    }

    /// <summary>Regression: from the hundredth number on, the ticks of a slider played the sound a tick elsewhere got under the same number.</summary>
    [Fact]
    public void The_ticks_numbers_are_over_the_hits_own()
    {
        string Sound(int i)
        {
            string file = Path.Combine(_root, "samples", $"kick {i}.wav");
            AudioFile.WriteWav(file, new AudioBuffer(44100, [[.. Enumerable.Range(0, 60).Select(n => (float)(0.6 * Math.Cos(n * (0.1 + 0.01 * i)) * (1 - n / 60.0)))]]));
            return file;
        }
        // The last of them on a slider with a tick.
        double[] at = [.. Enumerable.Range(0, 110).Select(i => 9000.0 + 100 * i), 2000];
        var plan = Export([.. at.Select((t, i) => new OsuLayer($"kick {i}", OsuSampleSet.Soft, OsuHitsound.Normal, Sound(i), [t])), new("hat", OsuSampleSet.Soft, OsuHitsound.Whistle, _hat, [5500])]);
        Assert.InRange(plan.Check.MaxIndex, 101, 120);
        Assert.Equal($"soft-slidertick{plan.Check.MaxIndex + 1}.wav", InSlider(5500));
        Assert.Null(InSlider(2500));
    }
}
