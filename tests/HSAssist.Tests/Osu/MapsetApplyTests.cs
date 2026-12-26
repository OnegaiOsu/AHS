using HSAssist.Core.Audio;
using HSAssist.Osu;

namespace HSAssist.Tests.Osu;

/// <summary>Applying to a mapset made up in a temp folder: dry run, write, restore.</summary>
public sealed class MapsetApplyTests : IDisposable
{
    private static string Map(string version, string formatVersion, bool approachRate, string objects) => $"""
        osu file format v{formatVersion}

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
        Artist:HSAssist
        ArtistUnicode:HSAssist
        Creator:tester
        Version:{version}
        Source:
        Tags:
        BeatmapID:123
        BeatmapSetID:45

        [Difficulty]
        HPDrainRate:5
        CircleSize:4
        OverallDifficulty:8
        {(approachRate ? "ApproachRate:9" : "")}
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
        1800,-50,4,2,0,60,0,0


        [HitObjects]
        {objects}

        """;

    // Circles at 1000 and 1500, a slider from 2000 (at 2x slider velocity), and a circle at 3000
    // with its own whistle that no HSAssist hit lands on.
    private const string Objects = """
        256,192,1000,1,0,0:0:0:0:
        256,192,1500,1,0,0:0:0:0:
        256,192,2000,2,0,L|356:192,1,140
        256,192,3000,1,2,0:0:0:0:
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "hsassist-apply-" + Guid.NewGuid().ToString("N"));
    private readonly string _mapset;
    private readonly string _work;
    private readonly string _kick;
    private readonly string _clap;
    private const string Normal = "HSAssist - Test (tester) [Normal].osu";
    private const string Old = "HSAssist - Test (tester) [Old].osu";

    public MapsetApplyTests()
    {
        _mapset = Path.Combine(_root, "Songs", "1 HSAssist - Test");
        _work = Path.Combine(_root, "project", "osu");
        Directory.CreateDirectory(_mapset);
        File.WriteAllText(Path.Combine(_mapset, Normal), Map("Normal", "14", true, Objects).ReplaceLineEndings("\r\n"));
        File.WriteAllText(Path.Combine(_mapset, Old), Map("Old", "7", false, Objects).ReplaceLineEndings("\r\n"));
        // A file of the mapset's own under a name the export will use, in another format.
        File.WriteAllBytes(Path.Combine(_mapset, "drum-hitnormal.ogg"), [1, 2, 3]);

        string samples = Path.Combine(_root, "samples");
        Directory.CreateDirectory(samples);
        _kick = Path.Combine(samples, "kick.wav");
        _clap = Path.Combine(samples, "clap.wav");
        AudioFile.WriteWav(_kick, Burst(44100, 60, 0.8f));
        AudioFile.WriteWav(_clap, Burst(44100, 1500, 0.5f));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private OsuLayer[] Layers() =>
    [
        new("kick", OsuSampleSet.Drum, OsuHitsound.Normal, _kick, [1000, 1500, 2000]) { Priority = 0 },
        new("clap", OsuSampleSet.Normal, OsuHitsound.Clap, _clap, [1500, 2500]) { Priority = 1 },   // 2500: no object there
    ];

    private ApplyOptions Options(CopyMode mode = CopyMode.Smart) => new()
    {
        MapsetFolder = _mapset,
        Difficulties = [Normal, Old],
        WorkFolder = _work,
        Mode = mode,
    };

    private Dictionary<string, byte[]> Snapshot() =>
        Directory.EnumerateFiles(_mapset).ToDictionary(f => Path.GetFileName(f), File.ReadAllBytes);

    [Fact]
    public void Dry_run_changes_nothing_in_the_mapset_and_reports_each_difficulty()
    {
        var before = Snapshot();
        var plan = MapsetApply.Plan(Layers(), Options());
        var after = Snapshot();
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
        Assert.All(before, kv => Assert.Equal(kv.Value, after[kv.Key]));

        Assert.Equal(2, plan.Difficulties.Count);
        foreach (var d in plan.Difficulties)
        {
            Assert.Null(d.Error);
            Assert.True(d.TimingSafe);                 // red lines and slider velocity untouched
            Assert.True(d.WillWrite);
            Assert.Equal(4, d.SourceHits);             // moments 1000, 1500, 2000, 2500
            Assert.Equal(3, d.Matched);
            Assert.Equal(1, d.Unmatched);              // 2500 lands on no object and is dropped
            Assert.Equal(0, d.ObjectsWithOwnHitsoundsChanged);   // smart mode leaves the whistle at 3000 alone
        }
        Assert.Contains(plan.Difficulties.Single(d => d.FileName == Old).Notes, n => n.Contains("ApproachRate:8"));

        Assert.Contains(plan.Files, f => f is { Name: "drum-hitnormal.wav", Action: "new" });
        Assert.Contains(plan.Files, f => f is { Name: "drum-hitnormal.ogg", Action: "remove" });
        Assert.DoesNotContain(plan.Files, f => f.Kind == "preview");      // nothing but what the maps play
        Assert.Contains(plan.Warnings, w => w.Code == "E7");
        Assert.False(File.Exists(Path.Combine(_work, "sample-schema.json")));   // saved only by a write
    }

    /// <summary>What has to be clicked: circles and the starts of sliders, not their ends or a spinner. Two objects at one time are one click.</summary>
    [Fact]
    public void The_clicks_that_no_hit_lands_on_are_listed()
    {
        File.WriteAllText(Path.Combine(_mapset, Normal), Map("Normal", "14", true, """
            256,192,1000,1,0,0:0:0:0:
            256,192,1504,1,0,0:0:0:0:
            256,192,1800,1,0,0:0:0:0:
            100,192,1900,1,0,0:0:0:0:
            300,192,1900,1,0,0:0:0:0:
            256,192,2000,2,0,L|356:192,1,140
            256,192,2600,2,0,L|356:192,1,140
            256,192,3000,1,2,0:0:0:0:
            256,192,3500,12,0,4500,0:0:0:0:
            256,192,5006,1,0,0:0:0:0:
            """).ReplaceLineEndings("\r\n"));
        var layers = new[] { new OsuLayer("kick", OsuSampleSet.Drum, OsuHitsound.Normal, _kick, [1000, 1499.6, 2000, 2850, 3600, 5000]) };
        var plan = MapsetApply.Plan(layers, Options() with { Difficulties = [Normal] });
        var d = Assert.Single(plan.Difficulties);
        Assert.Equal([1000, 1504, 1800, 1900, 2000, 2600, 3000, 5006], d.Clicks);
        Assert.Equal([1800, 1900, 2600, 3000, 5006], d.SilentClicks);
        // As near as a hit may be to land on it, on either side.
        Assert.Equal([994, 1006], MapsetApply.Without([994, 995, 1000, 1005, 1006], [1000], 5));
        Assert.Equal([1, 2], MapsetApply.Without([1, 2], [], 5));

        // Sounds up to 15 ms apart are one moment, where the first track that has one there plays.
        OsuLayer snare = new("snare", OsuSampleSet.Drum, OsuHitsound.Clap, _clap, [1010, 1980, 2000.4]), kick = layers[0];
        var moments = StandardExport.MomentsOf([kick, snare]);
        Assert.Equal([1000, 1500, 1980, 2000, 2850, 3600, 5000], moments.Select(m => m.Time));
        Assert.Equal([[kick, snare], [kick], [snare], [kick, snare]], moments.Take(4).Select(m => m.Layers));
        Assert.Equal([1010, 1980, 2000], StandardExport.MomentsOf([snare, kick]).Where(m => m.Layers.Contains(snare)).Select(m => m.Time));
    }

    /// <summary>A song's notes as the only sound of a click are not allowed in ranked maps of osu! and osu!catch, and are in osu!mania.</summary>
    [Fact]
    public void Clicks_with_only_a_synth_are_counted_and_the_default_hitnormal_under_them_ends_the_warning()
    {
        string file = Path.Combine(_mapset, Normal);
        File.WriteAllText(file, Map("Normal", "14", true, string.Join("\n", new[] { 1000, 1502, 2000, 2500, 3000, 3500 }.Select(t => $"256,192,{t},1,0,0:0:0:0:"))).ReplaceLineEndings("\r\n"));
        // The synth has the hitnormal: alone at 1000 and 1500 and on no object at 2250, with the clap at 2000. The kick is not one, and at 3000 a second synth has only a whistle: the skin's hitnormal rings with it.
        var layers = new[]
        {
            new OsuLayer("synth", OsuSampleSet.Drum, OsuHitsound.Normal, _kick, [1000, 1500, 2000, 2250]) { Synth = true },
            new OsuLayer("clap", OsuSampleSet.Drum, OsuHitsound.Clap, _clap, [2000]) { Priority = 1 },
            new OsuLayer("kick", OsuSampleSet.Drum, OsuHitsound.Normal, _kick, [2500]) { Priority = 2 },
            new OsuLayer("lead", OsuSampleSet.Drum, OsuHitsound.Whistle, _clap, [3000]) { Priority = 3, Synth = true },
        };
        var options = Options() with { Difficulties = [Normal] };
        var plan = MapsetApply.Plan(layers, options);
        Assert.Equal([1000, 1502], Assert.Single(plan.Difficulties).SynthClicks);
        string said = Assert.Single(plan.Warnings, w => w.Code == "H6").Text;
        Assert.Equal("Normal: 2 of 6 clicks have only a synth, which the ranking criteria don't count. Pick a default hitnormal and tick \"Also under synth-only clicks\"", said);
        Assert.Contains(said, ExportSummary.Of(plan).Warnings.Select(w => w.Text));

        plan = MapsetApply.Plan(layers, options with { DefaultHitnormal = new(_clap) });
        Assert.EndsWith(" don't count. Tick \"Also under synth-only clicks\"", Assert.Single(plan.Warnings, w => w.Code == "H6").Text);
        Assert.StartsWith("Normal: 1 of 6 clicks has only a synth", Assert.Single(MapsetApply.Plan([layers[0] with { TimesMs = [1000] }, .. layers[1..]], options).Warnings, w => w.Code == "H6").Text);
        plan = MapsetApply.Plan(layers, options with { DefaultHitnormal = new(_clap, UnderSynths: true) });
        Assert.DoesNotContain(plan.Warnings, w => w.Code == "H6");
        File.WriteAllText(file, File.ReadAllText(file).Replace("Mode: 0", "Mode: 3"));
        Assert.Empty(Assert.Single(MapsetApply.Plan(layers, options).Difficulties).SynthClicks);
    }

    [Fact]
    public void Hits_under_osus_quietest_line_are_said_to_be_hardly_heard()
    {
        List<string> Quiet(params double[] volumes) => [.. MapsetApply.Plan([.. volumes.Select((v, i) => new OsuLayer("kick", OsuSampleSet.Drum, OsuHitsound.Normal, _kick, [1000 + 500 * i]) { Volume = v })], Options())
            .Warnings.Where(w => w is { Code: "H3", Note: true }).Select(w => w.Text)];
        Assert.Empty(Quiet(1, 0.08));
        Assert.StartsWith("1 hit is under 8 %, osu!'s quietest volume,", Assert.Single(Quiet(1, 0.05)));
        Assert.StartsWith("2 hits are under 8 %", Assert.Single(Quiet(0.02, 0.05, 0.3)));
    }

    [Fact]
    public void Writing_and_restoring_say_how_far_they_are()
    {
        var before = Snapshot();
        SeenProgress written = new(), restored = new();
        var plan = MapsetApply.Plan(Layers(), Options());
        var done = MapsetApply.Write(plan, written.Progress);
        MapsetApply.Restore(done.BackupFolder, restored.Progress);
        Assert.Equal(before, Snapshot());
        foreach (var seen in new[] { written, restored })
        {
            seen.Progress.Finish();
            seen.Holds();
        }
        // It counts what the finished write says it did.
        Assert.True(done.Created > 0 && done.Replaced > 0);
        Assert.Equal([ExportStage.BackingUp, ExportStage.Writing], written.Stages);
        Assert.Equal((done.Replaced + done.Removed, 0), written.Left(ExportStage.BackingUp));
        Assert.Equal((done.Created + done.Replaced + done.Removed, 0), written.Left(ExportStage.Writing));
        Assert.Equal([ExportStage.Restoring], restored.Stages);
        Assert.Equal((done.Created + done.Replaced + done.Removed, 0), restored.Left(ExportStage.Restoring));
    }

    [Fact]
    public void A_difficulty_is_read_again_only_when_its_file_changed()
    {
        var first = OsuFiles.ListDifficulties(_mapset);
        Assert.True(first.Count > 1);
        Assert.All(first.Zip(OsuFiles.ListDifficulties(_mapset)), x => Assert.Same(x.First, x.Second));
        string file = Path.Combine(_mapset, Normal), more = Path.Combine(_mapset, "HSAssist - Test (tester) [More].osu");
        int objects = first.Single(d => d.FileName == Normal).Objects;
        File.AppendAllText(file, "256,192,4000,1,0,0:0:0:0:\r\n");
        File.Copy(file, more);
        var second = OsuFiles.ListDifficulties(_mapset);
        Assert.Equal(first.Count + 1, second.Count);
        Assert.Equal(objects + 1, second.Single(d => d.FileName == Normal).Objects);
        Assert.All(first.Where(d => d.FileName != Normal), d => Assert.Same(d, second.Single(x => x.FileName == d.FileName)));
        // Another one of the same size, saved later.
        var time = File.GetLastWriteTimeUtc(file);
        File.WriteAllText(file, File.ReadAllText(file).Replace("Version:Normal", "Version:Narmol"));
        File.SetLastWriteTimeUtc(file, time.AddSeconds(2));
        File.Delete(more);
        var third = OsuFiles.ListDifficulties(_mapset);
        Assert.Equal((first.Count, "Narmol"), (third.Count, third.Single(d => d.FileName == Normal).Version));
    }

    /// <summary>What was planned is the map as the dry run read it: written over a map that was changed in osu! since, it would take the change back.</summary>
    [Fact]
    public void A_map_that_was_changed_since_the_dry_run_is_not_written()
    {
        string file = Path.Combine(_mapset, Normal), more = Path.Combine(_mapset, "HSAssist - Test (tester) [More].osu");
        var plan = MapsetApply.Plan(Layers(), Options());
        // A sound that is added says nothing about the maps.
        File.WriteAllBytes(Path.Combine(_mapset, "own.wav"), [1]);
        Assert.False(MapsetApply.MapsChanged(plan));
        var (text, time) = (File.ReadAllText(file), File.GetLastWriteTimeUtc(file));

        void Refused(Action change, Action back)
        {
            change();
            var before = Snapshot();
            Assert.True(MapsetApply.MapsChanged(plan));
            Assert.Equal("The map changed since the dry run. Run it again.", Assert.Throws<InvalidOperationException>(() => MapsetApply.Write(plan)).Message);
            Assert.Equal(before.Keys.Order(), Snapshot().Keys.Order());
            Assert.All(before, kv => Assert.Equal(kv.Value, Snapshot()[kv.Key]));
            Assert.Empty(MapsetApply.Backups(_work));
            back();
        }
        Refused(() => File.AppendAllText(file, "256,192,4000,1,0,0:0:0:0:\r\n"), () => { File.WriteAllText(file, text); File.SetLastWriteTimeUtc(file, time); });
        Refused(() => File.Copy(file, more), () => File.Delete(more));
        Refused(() => File.Move(file, more), () => File.Move(more, file));
        MapsetApply.Write(plan);
        Assert.Contains("0:0:0:0:", File.ReadAllText(file));
        Assert.Single(MapsetApply.Backups(_work));
    }

    [Theory]
    [InlineData(CopyMode.Smart)]
    [InlineData(CopyMode.OverwriteEverything)]
    public void A_clap_alone_plays_the_hitnormal_of_the_maps_set_in_every_difficulty(CopyMode mode)
    {
        // The circle at 1500 names the Normal set, as an export before this one left it; the slider's two ends name none.
        string file = Path.Combine(_mapset, Normal);
        File.WriteAllText(file, File.ReadAllText(file).Replace("256,192,1500,1,0,0:0:0:0:", "256,192,1500,1,8,1:1:0:0:"));
        var layers = new[]
        {
            new OsuLayer("kick", OsuSampleSet.Drum, OsuHitsound.Normal, _kick, [1000]) { Priority = 0 },
            new OsuLayer("clap", OsuSampleSet.Normal, OsuHitsound.Clap, _clap, [1500, 2000, 2250]) { Priority = 1 },
        };
        MapsetApply.Write(MapsetApply.Plan(layers, Options(mode)));
        foreach (string name in new[] { Normal, Old })
        {
            var map = OsuFiles.Decode(File.ReadAllText(Path.Combine(_mapset, name))).Beatmap!;
            var sets = new MapSampleSets(map);
            string Set(object own, double time) => own.ToString() is { } s and not "None" ? s : sets.At(time).ToString();
            var circle = map.HitObjects.Single(o => o.Time == 1500);
            Assert.Equal(("Soft", "Normal", true), (Set(circle.SampleSet, 1500), circle.AdditionSet.ToString(), circle.Clap));
            var slider = map.HitObjects.Single(o => o.IsSlider);
            Assert.Equal(2250, slider.EndTime, 0);
            Assert.Equal(["Soft", "Soft"], slider.EdgeSampleSets.Select((s, i) => Set(s, 2000 + 250 * i)));
            Assert.Equal(["Normal", "Normal"], slider.EdgeAdditionSets.Select(s => s.ToString()));
            var kick = map.HitObjects.Single(o => o.Time == 1000);
            Assert.Equal("Drum", Set(kick.SampleSet, 1000));
        }
    }

    [Fact]
    public void A_dry_run_sums_up_in_plain_words_with_dropped_hits_apart()
    {
        var plan = MapsetApply.Plan(Layers(), Options());
        var found = ExportSummary.Of(plan);
        Assert.Equal(plan.Files.Count, found.Files);
        Assert.Equal(found.Files, found.New + found.Replaced + found.Removed);
        Assert.Equal((6, 2), (found.OnObjects, found.Dropped));        // three land and one is dropped, in each of the two difficulties
        Assert.Equal(["Normal: 1 of 4 hits dropped (no object there)", "Old: 1 of 4 hits dropped (no object there)"], found.DroppedLines);
        Assert.True(found.Bytes > 0);
        Assert.Contains("2 replaced", found.FilesText);
        Assert.Equal(("6 hits on objects", "6 hits on objects  ·  2 dropped"), (found.LandedText, found.HitsText));
        // The other warnings keep their text, without codes, and dropped hits are not said twice.
        Assert.Equal(plan.Warnings.Count - 2, found.Warnings.Count);
        Assert.DoesNotContain(found.Warnings, w => w.Text.Contains("dropped") || System.Text.RegularExpressions.Regex.IsMatch(w.Text, "^[EFH][0-9]: "));
        // The slider has no tick there, so it changes nothing to ask for ticks.
        Assert.Equal(2, ExportSummary.Of(MapsetApply.Plan(Layers(), Options() with { HitsOnNoObject = true })).Dropped);
    }

    [Theory]
    [InlineData(null)]                        // before it starts
    [InlineData(ExportStage.Mixing)]          // at the first sample file
    [InlineData(ExportStage.Checking)]        // after the last one, before the difficulties
    public void A_cancelled_dry_run_leaves_no_staged_files_and_the_mapset_alone(ExportStage? at)
    {
        var before = Snapshot();
        using var cancel = new CancellationTokenSource();
        if (at is null) cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => MapsetApply.Plan(Layers(), Options(), new SeenProgress(now => { if (now.Stage == at) cancel.Cancel(); }).Progress, cancel.Token));
        Assert.False(Directory.Exists(Path.Combine(_work, "staging")));
        var after = Snapshot();
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
        Assert.All(before, kv => Assert.Equal(kv.Value, after[kv.Key]));
    }

    [Fact]
    public void The_preview_difficulty_is_written_only_when_ticked()
    {
        var plan = MapsetApply.Plan(Layers(), Options() with { PreviewDifficulty = true });
        Assert.Contains(plan.Files, f => f is { Name: "HSAssist - Test (tester) [hs-preview].osu", Action: "new", Kind: "preview" });
        // A normal difficulty: no hsa- files of its own; it plays the export's files, sets, indices and green-line volumes.
        Assert.DoesNotContain(plan.Files, f => f.Action != "remove" && f.Name.StartsWith("hsa-"));
        var preview = File.ReadAllText(plan.Files.Single(f => f.Kind == "preview" && f.Action == "new").Source!);
        var hitsounds = File.ReadAllText(plan.Export.BeatmapPath);
        string Section(string text, string name) => string.Join('\n', text.Split('\n').SkipWhile(l => l.Trim() != name).Skip(1).TakeWhile(l => l.Trim().Length > 0 && !l.StartsWith('[')));
        Assert.Equal(Section(hitsounds, "[HitObjects]"), Section(preview, "[HitObjects]"));
        Assert.Equal(Section(hitsounds, "[TimingPoints]"), Section(preview, "[TimingPoints]"));
        Assert.Contains("Version:hs-preview", preview);
        Assert.DoesNotContain(MapsetApply.Plan(Layers(), Options()).Files, f => f.Kind == "preview");
    }

    [Fact]
    public void A_difficulty_whose_lines_sit_at_60_percent_gets_its_hitsounds_at_full_volume()
    {
        var plan = MapsetApply.Plan(Layers(), Options());
        string staged = Directory.EnumerateFiles(plan.StagingFolder, Normal, SearchOption.AllDirectories).Single();
        var volumes = File.ReadLines(staged).SkipWhile(l => l != "[TimingPoints]").Skip(1).TakeWhile(l => l.Length > 0)
            .Select(l => int.Parse(l.Split(',')[5])).ToList();
        Assert.Equal(100, volumes.Max());
    }

    [Fact]
    public void Slider_ends_with_no_hit_can_be_muted()
    {
        // Only a clap at 1500: the slider's end at 2250 gets no hit, and is muted (5 % volume).
        OsuLayer[] layers = [new("clap", OsuSampleSet.Normal, OsuHitsound.Clap, _clap, [1500]) { Priority = 1 }];
        var plan = MapsetApply.Plan(layers, Options() with { MuteSliderEnds = true });
        string staged = Directory.EnumerateFiles(plan.StagingFolder, Normal, SearchOption.AllDirectories).Single();
        var lines = File.ReadLines(staged).SkipWhile(l => l != "[TimingPoints]").Skip(1).TakeWhile(l => l.Length > 0).ToList();
        Assert.Contains(lines, l => l.StartsWith("2250,") && l.Split(',')[5] == "5");
    }

    [Fact]
    public void Overwrite_everything_clears_the_unmatched_whistle()
    {
        var plan = MapsetApply.Plan(Layers(), Options(CopyMode.OverwriteEverything));
        var normal = plan.Difficulties.Single(d => d.FileName == Normal);
        Assert.Equal(1, normal.ObjectsWithOwnHitsoundsChanged);
        Assert.Equal(1, normal.ObjectsCleared);
        Assert.Contains(plan.Warnings, w => w.Code == "H4");
    }

    [Fact]
    public void What_costs_something_is_listed_before_what_is_only_good_to_know()
    {
        // An old map's missing line is written as osu! read it; an object that loses its own whistle has lost it.
        var plan = MapsetApply.Plan(Layers(), Options(CopyMode.OverwriteEverything));
        Assert.True(Assert.Single(plan.Warnings, w => w.Text.Contains("ApproachRate")).Note);
        Assert.Contains(plan.Warnings, w => w is { Code: "H4", Note: false, Text: "Normal: 1 object with hitsounds changes, 1 loses all of its own" });
        var said = ExportSummary.Of(plan).Warnings;
        Assert.Equal([.. said.Where(w => !w.Note), .. said.Where(w => w.Note)], said);
        Assert.True(said.Count(w => w.Note) > 0 && !said[0].Note);
        Assert.True(plan.Warnings.ToList().FindIndex(w => w.Note) < plan.Warnings.ToList().FindLastIndex(w => !w.Note));       // not in that order before
    }

    [Fact]
    public void An_earlier_preview_and_its_hsa_files_are_removed_and_restore_brings_them_back()
    {
        string previewMap = Path.Combine(_mapset, "HSAssist - Test (tester) [HSAssist preview].osu");
        File.WriteAllText(previewMap, "old preview");
        File.WriteAllBytes(Path.Combine(_mapset, "hsa-kick.wav"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(_mapset, "hsa-notes.txt"), [4]);            // not a sample: left alone
        var original = Snapshot();
        var plan = MapsetApply.Plan(Layers(), Options());
        Assert.Contains(plan.Files, f => f is { Name: "hsa-kick.wav", Action: "remove" });
        Assert.Contains(plan.Files, f => f is { Name: "HSAssist - Test (tester) [HSAssist preview].osu", Action: "remove" });
        MapsetApply.Write(plan);
        var written = Snapshot();
        Assert.DoesNotContain("hsa-kick.wav", written.Keys);
        Assert.False(File.Exists(previewMap));
        Assert.Contains("hsa-notes.txt", written.Keys);
        // A second export finds nothing more to remove.
        Assert.DoesNotContain(MapsetApply.Plan(Layers(), Options()).Files, f => f.Kind == "preview");
        MapsetApply.Restore(MapsetApply.Backups(_work)[0].Folder);
        var restored = Snapshot();
        Assert.Equal(original.Keys.Order(), restored.Keys.Order());
        Assert.All(original, kv => Assert.Equal(kv.Value, restored[kv.Key]));
    }

    [Fact]
    public void A_preview_under_the_old_name_is_replaced_by_hs_preview_and_restore_brings_it_back()
    {
        const string oldName = "HSAssist - Test (tester) [HSAssist preview].osu", newName = "HSAssist - Test (tester) [hs-preview].osu";
        File.WriteAllText(Path.Combine(_mapset, oldName), "old preview");
        var original = Snapshot();
        var on = Options() with { PreviewDifficulty = true };
        var plan = MapsetApply.Plan(Layers(), on);
        Assert.Contains(plan.Files, f => f is { Name: oldName, Action: "remove", Kind: "preview" });
        Assert.Contains(plan.Files, f => f is { Name: newName, Action: "new", Kind: "preview" });
        MapsetApply.Write(plan);
        Assert.False(File.Exists(Path.Combine(_mapset, oldName)));
        Assert.True(File.Exists(Path.Combine(_mapset, newName)));
        // The next export knows its own: replaced when ticked, removed when not.
        Assert.Equal(["replace"], MapsetApply.Plan(Layers(), on).Files.Where(f => f.Kind == "preview").Select(f => f.Action));
        Assert.Equal(["remove"], MapsetApply.Plan(Layers(), Options()).Files.Where(f => f.Kind == "preview").Select(f => f.Action));
        MapsetApply.Restore(MapsetApply.Backups(_work)[0].Folder);
        var restored = Snapshot();
        Assert.Equal(original.Keys.Order(), restored.Keys.Order());
        Assert.All(original, kv => Assert.Equal(kv.Value, restored[kv.Key]));
    }

    [Fact]
    public void A_users_own_difficulty_called_hs_preview_is_never_replaced_or_removed()
    {
        string own = Path.Combine(_mapset, "HSAssist - Test (tester) [hs-preview].osu");
        File.WriteAllText(own, Map("hs-preview", "14", true, Objects));
        Assert.DoesNotContain(MapsetApply.Plan(Layers(), Options()).Files, f => f.Kind == "preview");
        var plan = MapsetApply.Plan(Layers(), Options() with { PreviewDifficulty = true });
        Assert.DoesNotContain(plan.Files, f => f.Kind == "preview");
        Assert.Contains(plan.Warnings, w => w.Code == "F3");
        string before = File.ReadAllText(own);
        MapsetApply.Write(plan);
        Assert.Equal(before, File.ReadAllText(own));
    }

    [Fact]
    public void Write_backs_up_and_restore_puts_the_mapset_back()
    {
        var original = Snapshot();
        var plan = MapsetApply.Plan(Layers(), Options());
        var result = MapsetApply.Write(plan);

        var written = Snapshot();
        Assert.True(written.ContainsKey("drum-hitnormal.wav"));
        Assert.False(written.ContainsKey("drum-hitnormal.ogg"));
        string oldText = File.ReadAllText(Path.Combine(_mapset, Old));
        Assert.Contains("ApproachRate:8", oldText);                 // old map keeps AR = OD
        Assert.DoesNotContain(written.Keys, n => n.StartsWith("hsa-") || n.Contains("[HSAssist preview]") || n.Contains("[hs-preview]"));
        Assert.True(File.Exists(Path.Combine(_work, "sample-schema.json")));
        Assert.Equal(2, result.Replaced);                           // the two difficulties
        Assert.Equal(1, result.Removed);

        var backups = MapsetApply.Backups(_work);
        Assert.Single(backups);
        MapsetApply.Restore(backups[0].Folder);
        var restored = Snapshot();
        Assert.Equal(original.Keys.Order(), restored.Keys.Order());
        Assert.All(original, kv => Assert.Equal(kv.Value, restored[kv.Key]));
        Assert.Throws<InvalidOperationException>(() => MapsetApply.Restore(backups[0].Folder));
    }

    [Fact]
    public void Sounds_changed_from_export_to_export_do_not_pile_up_numbers_and_files()
    {
        var counts = new List<int>();
        for (int round = 0; round < 6; round++)
        {
            string kick = Path.Combine(_root, "samples", $"kick{round}.wav"), second = Path.Combine(_root, "samples", $"second{round}.wav");
            AudioFile.WriteWav(kick, Burst(44100, 60 + round, 0.8f));
            AudioFile.WriteWav(second, Burst(44100, 90 + round, 0.8f));
            OsuLayer[] layers =
            [
                new("kick", OsuSampleSet.Drum, OsuHitsound.Normal, kick, [1000, 2000]),
                new("second", OsuSampleSet.Drum, OsuHitsound.Normal, second, [1500]),
            ];
            var plan = MapsetApply.Plan(layers, Options() with { Difficulties = [Normal] });
            Assert.Equal(2, plan.Export.CustomIndices);
            Assert.Equal(2, plan.Export.SampleFiles.Count);           // what earlier exports made is not made again
            Assert.Empty(plan.Check.MissingFiles);
            MapsetApply.Write(plan);
            counts.Add(plan.Check.MaxIndex);
        }
        Assert.True(counts.Max() <= 4, string.Join(' ', counts));     // the last export's two numbers and this one's
    }

    [Fact]
    public void A_number_another_difficulty_plays_keeps_its_sound()
    {
        OsuLayer[] With(string name, double hz)
        {
            string file = Path.Combine(_root, "samples", name + ".wav");
            AudioFile.WriteWav(file, Burst(44100, hz, 0.8f));
            return [new(name, OsuSampleSet.Drum, OsuHitsound.Normal, file, [1000, 1500, 2000])];
        }
        MapsetApply.Write(MapsetApply.Plan(With("first", 60), Options() with { Difficulties = [Old] }));
        byte[] sound = File.ReadAllBytes(Path.Combine(_mapset, "drum-hitnormal.wav"));
        for (int round = 0; round < 3; round++)
            MapsetApply.Write(MapsetApply.Plan(With($"other{round}", 200 + 50 * round), Options() with { Difficulties = [Normal] }));
        Assert.Contains(1, OsuFiles.CustomIndices(_mapset));
        Assert.Equal(sound, File.ReadAllBytes(Path.Combine(_mapset, "drum-hitnormal.wav")));
    }

    [Fact]
    public void The_numbers_a_mapset_plays_are_read_from_lines_and_objects_also_mania_holds()
    {
        string folder = Path.Combine(_root, "numbers");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "a.osu"), """
            osu file format v14

            [TimingPoints]
            0,500,4,2,7,60,1,0
            100,-100,4,2,0,60,0,0

            [HitObjects]
            256,192,1000,1,0,0:0:12:70:
            256,192,2000,2,0,L|356:192,1,140,0|0,0:0|0:0,0:0:13:0:
            64,192,3000,128,0,3500:0:0:14:0:
            256,192,4000,1,0
            """);
        Assert.Equal([7, 12, 13, 14], OsuFiles.CustomIndices(folder).Order());
    }

    [Fact]
    public void A_cancelled_dry_run_stops_while_it_writes_the_files()
    {
        using var cancel = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() => MapsetApply.Plan(Layers(), Options(), new SeenProgress(_ => cancel.Cancel()).Progress, cancel.Token));
    }

    private static AudioBuffer Burst(int rate, double frequency, float peak)
    {
        var data = new float[rate / 10];
        for (int i = 0; i < data.Length; i++)
            data[i] = (float)(peak * Math.Cos(2 * Math.PI * frequency * i / rate) * Math.Exp(-30.0 * i / rate));
        return new AudioBuffer(rate, [data]);
    }
}
