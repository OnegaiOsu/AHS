using System.Text.Json;
using System.Text.Json.Nodes;
using AHS.Core.Audio;
using AHS.Core.Beats;
using AHS.Core.Drums;
using AHS.Core.Pipeline;
using AHS.Core.Refinement;
using AHS.Core.Separation;
using AHS.Osu;
using AHS.Server;

namespace AHS.Tests.Server;

/// <summary>One project exported to several mapsets: each keeps its ticks, its sounds' numbers and its files.</summary>
public sealed class SeveralMapsetsTests : IDisposable
{
    private const int Rate = 44100;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ahs-mapsets-" + Guid.NewGuid().ToString("N"));
    private readonly PluginService _plugins = new();
    private string One => Path.Combine(_root, "Songs", "1 First");
    private string Two => Path.Combine(_root, "Songs", "2 Second");
    private string Three => Path.Combine(_root, "Songs", "3 Third");
    private string Project => Path.Combine(_root, "project");
    private static string Name(string version) => $"A - T (c) [{version}].osu";

    /// <param name="line">The first timing point: its fifth number is the custom number the objects play.</param>
    private static void Map(string mapset, string version, int objects = 16, string line = "0,500,4,2,0,100,1,0")
    {
        Directory.CreateDirectory(mapset);
        File.WriteAllText(Path.Combine(mapset, Name(version)), ($"""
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

            """ + string.Concat(Enumerable.Range(1, objects).Select(i => $"256,192,{i * 500},1,0,0:0:0:0:\n"))).ReplaceLineEndings("\r\n"));
    }

    public SeveralMapsetsTests() { Map(One, "Normal"); Map(One, "Insane"); Map(Two, "Extra", 20); Map(Two, "Easy", 4); Map(Three, "Hard"); }
    public void Dispose() { _plugins.Dispose(); Directory.Delete(_root, recursive: true); }

    private static AudioBuffer Burst(double hz)
    {
        float[] x = [.. Enumerable.Range(0, Rate / 10).Select(i => (float)(0.5 * Math.Cos(2 * Math.PI * hz * i / Rate) * Math.Exp(-i * 12.0 / Rate)))];
        return new AudioBuffer(Rate, [x, (float[])x.Clone()]);
    }

    private ProjectSession Open(RefineFile? made = null, string? folder = null)
    {
        var silence = new AudioBuffer(Rate, [new float[Rate * 16], new float[Rate * 16]]);
        var grid = new BeatGrid(Enumerable.Range(0, 33).Select(i => i * 0.5).ToList(), 4, [new TempoSegment(0, 32, 0.5, true, 0)], 16);
        var result = new DrumPipelineResult
        {
            Mix = silence, Beats = null!, MemberDrumStems = new Dictionary<string, AudioBuffer>(), DrumStem = silence,
            Kit = new StemSet([new("kick", silence)]), Alignment = new GridAlignment(grid, 0, 0, "test"), TranscribedHits = [], Timings = [],
        };
        folder ??= Project;
        Directory.CreateDirectory(folder);
        return ProjectSession.FromResult(Path.Combine(_root, "song.wav"), folder, result, made ?? RefineFile.Load(Path.Combine(folder, "refine.json")), new StemCache(Path.Combine(_root, "stems")));
    }

    /// <summary>A project with a kick on every second half beat, a snare on the others and a hat on some, at places where the maps have objects.</summary>
    private ProjectSession Made(string? kick = null)
    {
        var refine = new RefineFile { InstrumentLanes = [new() { Id = "kick", Type = "kick" }, new() { Id = "snare", Type = "snare" }, new() { Id = "hat", Type = "hat" }], PlacedOnly = true, AudioHash = "test" };
        foreach (var (lane, hz) in new[] { ("kick", 80.0), ("snare", 900), ("hat", 4000) })
        {
            string file = lane == "kick" && kick is not null ? kick : Path.Combine(_root, lane + ".wav");
            AudioFile.WriteWav(file, Burst(hz));
            refine.LaneSamples[lane] = [file];
        }
        var p = Open(refine);
        p.AddHits("kick", [1, 2, 3, 4, 5, 6]);
        p.AddHits("snare", [1.5, 2.5, 3.5, 4.5]);
        p.AddHits("hat", [1, 1.5, 3, 3.5, 6]);
        return p;
    }

    private static OsuEndpoints.OsuSettings Of(ProjectSession p) => OsuEndpoints.SettingsOf(p);
    private static void Pick(ProjectSession p, string mapset) => OsuEndpoints.SetSettings(p, MapsetChoices.Pick(p, Of(p), mapset));
    private static void Tick(ProjectSession p, params string[] versions) => OsuEndpoints.SetSettings(p, Of(p) with { Difficulties = [.. versions.Select(Name)] });
    private static void Preview(ProjectSession p) => OsuEndpoints.SetSettings(p, Of(p) with { PreviewDifficulty = true });

    private (ApplyPlan Plan, WriteResult Written) Export(ProjectSession p, params string[] without)
    {
        var plan = OsuEndpoints.DryRun(p, _plugins, mutes: new(without, false)).Plan;
        var written = OsuEndpoints.Write(p);
        OsuEndpoints.CleanUp(p, plan.Options.MapsetFolder);
        return (plan, written);
    }

    private static Dictionary<string, string> Files(string mapset, string pattern = "*") =>
        Directory.GetFiles(mapset, pattern).ToDictionary(f => Path.GetFileName(f), f => Convert.ToHexString(File.ReadAllBytes(f)));

    // ---- The ticks ------------------------------------------------------------------------------------

    [Fact]
    public void Each_mapset_has_its_own_ticks_again_when_it_is_picked_again()
    {
        var p = Made();
        Pick(p, One);
        OsuEndpoints.SetSettings(p, Of(p) with { Difficulties = [Name("Normal"), Name("Insane")], Mode = CopyMode.OverwriteEverything, MuteSliderEnds = true, MuteSliderSlides = true });
        var one = Of(p);

        // A new one: nothing is ticked, not even the preview, and its maps are treated like the last one's.
        Preview(p);
        Pick(p, Two);
        Assert.Equal((Two, 0, false, CopyMode.OverwriteEverything, true), (Of(p).MapsetFolder, Of(p).Difficulties.Count, Of(p).PreviewDifficulty, Of(p).Mode, Of(p).MuteSliderSlides));
        OsuEndpoints.SetSettings(p, Of(p) with { PreviewDifficulty = true, Mode = CopyMode.Smart, HitsOnNoObject = true, MuteSliderSlides = false, LevelStepDb = 2 });

        // How the project sounds is the same for all of them.
        Pick(p, One);
        Assert.Equal(OsuEndpoints.TextOf(one with { PreviewDifficulty = true, LevelStepDb = 2 }), OsuEndpoints.TextOf(Of(p)));
        Pick(p, Two);
        Assert.Equal((0, true, CopyMode.Smart, true, true, false), (Of(p).Difficulties.Count, Of(p).PreviewDifficulty, Of(p).Mode, Of(p).HitsOnNoObject, Of(p).MuteSliderEnds, Of(p).MuteSliderSlides));
        // Also in another run of the app, and by another spelling of the folder.
        var again = Open();
        Pick(again, One.ToUpperInvariant() + Path.DirectorySeparatorChar);
        Assert.Equal([Name("Normal"), Name("Insane")], MapsetChoices.Pick(again, Of(again), One).Difficulties);
    }

    [Fact]
    public void A_project_from_before_keeps_the_ticks_of_its_mapset()
    {
        var p = Made();
        OsuEndpoints.SetSettings(p, new() { MapsetFolder = One, Difficulties = [Name("Insane")], PreviewDifficulty = true });
        File.Delete(Path.Combine(Project, "osu", "mapsets.json"));
        p = Open();
        Assert.Equal((One, Name("Insane"), true), (Of(p).MapsetFolder, Assert.Single(Of(p).Difficulties), Of(p).PreviewDifficulty));
        Pick(p, Two);
        Assert.Empty(Of(p).Difficulties);
        Pick(p, One);
        Assert.Equal((Name("Insane"), true), (Assert.Single(Of(p).Difficulties), Of(p).PreviewDifficulty));
    }

    /// <summary>0.2.1 and 0.2.2 read and write settings.json alone, and know nothing of the ticks beside it.</summary>
    [Fact]
    public void An_earlier_version_finds_its_settings_as_ever_and_what_it_saves_counts()
    {
        var p = Made();
        Pick(p, One); Tick(p, "Normal");
        Pick(p, Two); Tick(p, "Extra"); Preview(p);
        string settings = Path.Combine(Project, "osu", "settings.json");
        // What those versions read: every name they know, and no other.
        var saved = JsonNode.Parse(File.ReadAllText(settings))!.AsObject();
        Assert.Equal(["songsFolder", "mapsetFolder", "difficulties", "baseDifficulty", "mode", "hitsOnNoObject", "slots", "strictHitnormals", "previewDifficulty", "format",
            "muteSliderEnds", "muteSliderSlides", "levelStepDb", "trimLatePeaks", "limits", "hitnormal"], saved.Select(x => x.Key));
        Assert.Equal((Two, Name("Extra"), true), ((string)saved["mapsetFolder"]!, (string)saved["difficulties"]![0]!, (bool)saved["previewDifficulty"]!));
        // There, the second mapset gets another tick, then the first one is picked and gets one.
        saved["difficulties"] = new JsonArray(Name("Easy"));
        File.WriteAllText(settings, saved.ToJsonString());
        p = Open();
        Pick(p, One);
        Assert.Equal([Name("Normal")], Of(p).Difficulties);
        Pick(p, Two);
        Assert.Equal([Name("Easy")], Of(p).Difficulties);
        saved["mapsetFolder"] = One;
        saved["difficulties"] = new JsonArray(Name("Insane"));
        File.WriteAllText(settings, saved.ToJsonString());
        p = Open();
        Assert.Equal([Name("Insane")], Of(p).Difficulties);
        Pick(p, Two); Pick(p, One);
        Assert.Equal([Name("Insane")], Of(p).Difficulties);
    }

    [Fact]
    public void Difficulties_that_went_came_or_got_another_name_meanwhile()
    {
        var p = Made();
        Pick(p, One); Tick(p, "Normal", "Insane");
        Pick(p, Two); Preview(p);
        File.Move(Path.Combine(One, Name("Insane")), Path.Combine(One, Name("Expert [v2]")));
        Map(One, "Hard");
        Pick(p, One);
        // The renamed one is another file to tick, and the dry run says that one is missing.
        Assert.Equal([Name("Normal")], Of(p).Difficulties);
        var plan = OsuEndpoints.DryRun(p, _plugins).Plan;
        Assert.Equal("Insane is missing from the mapset. Tick it again if you renamed it", Assert.Single(plan.Warnings, w => w.Code == "tick-gone").Text);
        Assert.Equal(["Normal"], plan.Difficulties.Select(d => d.Version));
        // Once something is ticked again it is not asked for any more.
        Tick(p, "Normal", "Expert [v2]");
        plan = OsuEndpoints.DryRun(p, _plugins).Plan;
        Assert.DoesNotContain(plan.Warnings, w => w.Code == "tick-gone");
        Assert.Equal(2, plan.Difficulties.Count);
        Assert.Equal(["Expert [v2]", "Normal"], MapsetChoices.Of(p).Single(m => m.Folder == One).Ticked.Order());
    }

    [Fact]
    public void The_mapsets_with_ticks_or_an_export_are_listed()
    {
        var p = Made();
        Assert.Empty(MapsetChoices.Of(p));
        Pick(p, Three);
        Pick(p, Two); Preview(p);
        Pick(p, One); Tick(p, "Normal");
        var (_, written) = Export(p);
        Tick(p);
        var listed = MapsetChoices.Of(p);
        Assert.Equal([(One, "", true), (Two, "hs-preview", false)], listed.Select(m => (m.Folder, string.Join(", ", m.Ticked), m.Written is not null)));
        // Undone, and with no tick left, it is none of them any more; one whose folder is gone neither.
        OsuEndpoints.Restore(p, written.BackupFolder);
        Directory.Move(Two, Two + " moved");
        Assert.Empty(MapsetChoices.Of(p));
    }

    [Fact]
    public void Damaged_ticks_are_kept_beside_it_and_the_project_opens()
    {
        var p = Made();
        Pick(p, One); Tick(p, "Normal");
        Pick(p, Two);
        string file = Path.Combine(Project, "osu", "mapsets.json");
        Assert.Contains(file, ProjectFormat.BackedUp(Project));
        File.WriteAllText(file, "{ \"half");
        Assert.Equal("other mapsets' ticks", Assert.Single(ProjectFormat.DamagedParts(Project)).Holds);
        Assert.Equal(Two, Of(p).MapsetFolder);
        Pick(p, One);
        Assert.Empty(Of(p).Difficulties);
        Tick(p, "Insane");
        Pick(p, Two); Pick(p, One);
        Assert.Equal([Name("Insane")], Of(p).Difficulties);
        Assert.True(File.Exists(file + ".damaged"));
        // Names and folders nobody can use are left out.
        File.WriteAllText(file, JsonSerializer.Serialize(new Dictionary<string, object?> { [""] = new { difficulties = Array.Empty<string>() }, [Two] = null, [Three] = new { difficulties = (string[]?)null } }));
        Assert.Equal([One], MapsetChoices.Of(p).Select(m => m.Folder));
    }

    // ---- hs-preview alone -------------------------------------------------------------------------------

    [Fact]
    public void The_preview_can_be_all_that_is_written()
    {
        var p = Made();
        Pick(p, Two);
        Assert.Equal("Tick a difficulty first.", Assert.Throws<InvalidOperationException>(() => OsuEndpoints.DryRun(p, _plugins)).Message);
        Preview(p);
        var before = Files(Two);
        var seen = new SeenProgress();
        var plan = OsuEndpoints.DryRun(p, _plugins, seen.Progress).Plan;
        seen.Holds();
        var summary = ExportSummary.Of(plan);
        // Ten moments; the timing is of the difficulty with the most objects.
        Assert.Equal(("hs-preview: 10 circles", "hs-preview: 10 circles"), (summary.PreviewText, summary.HitsText));
        Assert.Empty(summary.DroppedLines);
        Assert.Equal(Name("Extra"), MapsetApply.BaseOf(Two));
        var written = OsuEndpoints.Write(p);
        var after = Files(Two);
        Assert.Equal((plan.Files.Count, 0, 0), (written.Created, written.Replaced, written.Removed));
        Assert.All(before, f => Assert.Equal(f.Value, after[f.Key]));
        Assert.Contains(Name("hs-preview"), after.Keys);
        // Its sounds and no others.
        var played = SampleUse.Of([Path.Combine(Two, Name("hs-preview"))]);
        var sounds = after.Keys.Except(before.Keys).Where(n => n.EndsWith(".wav", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(sounds);
        Assert.All(sounds, n => Assert.True(played.Uses(n), n));
        // Again: the preview that is there now is not what it goes by, also not when it has the most objects, and gets no second tag.
        Export(p);
        Assert.Equal(after, Files(Two));
        Map(Two, "Extra", 2); Map(Two, "Easy", 1);
        File.Delete(Path.Combine(Two, Name("Easy")));
        Assert.Equal(Name("Extra"), MapsetApply.BaseOf(Two));
        // With no other difficulty left it goes by itself.
        File.Delete(Path.Combine(Two, Name("Extra")));
        Export(p);
        Assert.Single(File.ReadLines(Path.Combine(Two, Name("hs-preview"))), l => l == "Tags:ahs-preview");
        OsuEndpoints.Restore(p, written.BackupFolder);
        Assert.Empty(Files(Two));
    }

    /// <summary>Windows gives changes that follow each other closely the same time: the folder's does not say that one more went.</summary>
    [Fact]
    public void A_difficulty_that_is_gone_is_not_the_one_to_go_by_whatever_the_folders_time_says()
    {
        Assert.Equal(Name("Extra"), MapsetApply.BaseOf(Two));
        var time = Directory.GetLastWriteTimeUtc(Two);
        File.Delete(Path.Combine(Two, Name("Extra")));
        Directory.SetLastWriteTimeUtc(Two, time);
        Assert.Equal(Name("Easy"), MapsetApply.BaseOf(Two));
        time = Directory.GetLastWriteTimeUtc(Two);
        File.Delete(Path.Combine(Two, Name("Easy")));
        Directory.SetLastWriteTimeUtc(Two, time);
        Assert.Null(MapsetApply.BaseOf(Two));
    }

    [Fact]
    public void A_mapset_with_no_difficulty_at_all_says_so()
    {
        Directory.CreateDirectory(Three);
        File.Delete(Path.Combine(Three, Name("Hard")));
        var p = Made();
        Pick(p, Three); Preview(p);
        Assert.Equal("The mapset has no difficulty to take the timing from.", Assert.Throws<InvalidOperationException>(() => OsuEndpoints.DryRun(p, _plugins)).Message);
    }

    // ---- One after the other ------------------------------------------------------------------------------

    [Fact]
    public void An_export_to_another_mapset_leaves_the_firsts_numbers_files_and_backups_alone()
    {
        var p = Made();
        p.AddHits("hat", [2]);
        Pick(p, One); Tick(p, "Normal", "Insane"); Preview(p);
        // The kick and the hat are both the drum set's hitnormal: each has a number of its own, the first one's the lower.
        OsuEndpoints.SetSettings(p, Of(p) with { Slots = new() { ["hat"] = new(OsuSampleSet.Drum, OsuHitsound.Normal) } });
        p.DeleteHits(["hat"], 0, 1.2);
        Export(p);
        var one = Files(One);
        // In the second one the kick is off, so the hat has its number there.
        AudioFile.WriteWav(Path.Combine(Two, "soft-hitnormal.wav"), Burst(3000));
        Pick(p, Two); Preview(p);
        for (int round = 0; round < 3; round++) Export(p, without: "kick");
        Assert.Equal(one, Files(One));
        var two = Files(Two);

        // Back at the first: nothing is another than it was.
        Pick(p, One);
        var again = Export(p);
        Assert.Equal(one, Files(One));
        Assert.DoesNotContain(again.Plan.Files, f => f.Action is "new" or "remove");
        // And at the second.
        Pick(p, Two);
        Export(p, without: "kick");
        Assert.Equal(two, Files(Two));
        Assert.Equal(2, MapsetApply.Backups(OsuEndpoints.WorkFolder(p)).Count(b => b.Manifest.MapsetFolder == One));

        // Every write can be undone, one mapset at a time.
        foreach (var (folder, _) in MapsetApply.Backups(OsuEndpoints.WorkFolder(p)).Where(b => b.Manifest.MapsetFolder == Two)) OsuEndpoints.Restore(p, folder);
        Assert.Equal(["A - T (c) [Easy].osu", "A - T (c) [Extra].osu", "soft-hitnormal.wav"], Files(Two).Keys.Order(StringComparer.Ordinal));
        Assert.Equal(one, Files(One));
    }

    /// <summary>Up to 0.2.2 one file had the numbers of all mapsets, whichever was written last.</summary>
    [Fact]
    public void The_numbers_an_earlier_version_left_are_the_last_written_mapsets()
    {
        var p = Made();
        string work = OsuEndpoints.WorkFolder(p), schema = Path.Combine(work, "sample-schema.json");
        Snare(OsuHitsound.Clap);
        Pick(p, One); Tick(p, "Normal");
        Export(p);
        var one = Files(One);
        string of1 = File.ReadAllText(schema);
        Snare(OsuHitsound.Finish);
        Pick(p, Two); Tick(p, "Extra");
        Export(p);
        string of2 = File.ReadAllText(schema);
        Assert.NotEqual(of1, of2);
        Assert.Equal(of1, File.ReadAllText(PerMapset.PathOf(work, One, "sample-schema.json")));
        // An earlier version writes the first again: its backup and the one file say so, and the one put aside is old.
        Snare(OsuHitsound.Clap);
        Pick(p, One);
        Export(p);
        File.WriteAllText(PerMapset.PathOf(work, Two, "sample-schema.json"), of2);
        Directory.CreateDirectory(Path.GetDirectoryName(PerMapset.PathOf(work, One, "x"))!);
        File.WriteAllText(PerMapset.PathOf(work, One, "sample-schema.json"), "{}");
        Export(p);
        Assert.Equal(one, Files(One));
        Assert.Equal(of1, File.ReadAllText(schema));
        Assert.False(File.Exists(PerMapset.PathOf(work, One, "sample-schema.json")));
        // A copy of the project has no backups: each mapset still finds its own.
        Directory.Delete(Path.Combine(work, "backups"), recursive: true);
        Assert.DoesNotContain(OsuEndpoints.DryRun(p, _plugins).Plan.Files, f => f.Action == "new");
        Pick(p, Two);
        Snare(OsuHitsound.Finish);
        Assert.DoesNotContain(OsuEndpoints.DryRun(p, _plugins).Plan.Files, f => f.Action == "new");
        void Snare(OsuHitsound sound) => OsuEndpoints.SetSettings(p, Of(p) with { Slots = new() { ["snare"] = new(OsuSampleSet.Soft, sound) } });
    }

    // ---- A copy of the project -----------------------------------------------------------------------------

    /// <summary>The project under another name, as File > Save As makes it, or as it was made up to 0.2.3: the last mapset's numbers were any's.</summary>
    private ProjectSession Copied(ProjectSession p, bool before = false, string name = "copy")
    {
        string copy = Path.Combine(_root, name);
        if (before)
        {
            foreach (string file in Directory.GetFiles(Project, "*", SearchOption.AllDirectories).Where(f => !f.Contains(@"\osu\backups\", StringComparison.OrdinalIgnoreCase)))
            {
                string to = Path.Combine(copy, Path.GetRelativePath(Project, file));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(file, to);
            }
            return Open(folder: copy);
        }
        AudioFile.WriteWav(Path.Combine(_root, "song.wav"), new AudioBuffer(8000, [new float[8000], new float[8000]]));
        var state = new AppState(AHS.Core.Platform.AppPaths.ForRepository(_root) with { ProjectsDir = _root }, []) { Session = p };
        var job = ProjectFileEndpoints.SaveAs(state, name);
        Assert.True(SpinWait.SpinUntil(() => job.Finished, TimeSpan.FromSeconds(60)));
        return Open(folder: copy);
    }

    /// <summary>
    /// The first mapset is exported to: the drum set's hitnormal is the kick in one number, the hat in another. The second has sounds of its
    /// own under every number but the first, and its maps play them.
    /// </summary>
    private (ProjectSession Project, Dictionary<string, string> Own) TwoWithItsOwn(bool cut = false)
    {
        var p = Made();
        Pick(p, One); Tick(p, "Normal", "Insane"); Preview(p);
        OsuEndpoints.SetSettings(p, Of(p) with { Slots = new() { ["hat"] = new(OsuSampleSet.Drum, OsuHitsound.Normal) } });
        // A sound that is made for the export lies in the project's own folder.
        if (cut) OsuEndpoints.SetSettings(p, Of(p) with { Limits = new() { ["hat"] = 0.05 } });
        p.DeleteHits(["hat"], 0, 1.2);
        Export(p);
        var names = Files(One, "*.wav").Keys.Where(n => char.IsAsciiDigit(Path.GetFileNameWithoutExtension(n)[^1])).ToList();
        Assert.NotEmpty(names);
        foreach (string name in names) AudioFile.WriteWav(Path.Combine(Two, name), Burst(2000));
        var numbers = names.Select(n => string.Concat(Path.GetFileNameWithoutExtension(n).Where(char.IsAsciiDigit))).Distinct().ToList();
        Map(Two, "Extra", 20, string.Join('\n', numbers.Select((n, i) => i == 0 ? $"0,500,4,2,{n},100,1,0" : $"{i * 500},-100,4,2,{n},100,0,0")));
        return (p, Files(Two, "*.wav"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_copys_first_export_to_another_mapset_leaves_that_ones_own_sounds_alone(bool before)
    {
        var (p, own) = TwoWithItsOwn();
        var copy = Copied(p, before);
        Pick(copy, Two); Preview(copy);
        // The hat has the first number here; in the other mapset it has a later one.
        Export(copy, without: "kick");
        var two = Files(Two);
        Assert.All(own, f => Assert.Equal(f.Value, two[f.Key]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_copys_export_to_the_same_mapset_goes_on_with_its_numbers(bool before)
    {
        var (p, _) = TwoWithItsOwn(cut: !before);
        var one = Files(One);
        var copy = Copied(p, before);
        // Also after one to another mapset.
        if (!before) { Pick(copy, Two); Preview(copy); Export(copy, without: "kick"); Pick(copy, One); }
        Assert.DoesNotContain(Export(copy).Plan.Files, f => f.Action is "new" or "remove");
        Assert.Equal(one, Files(One));
    }

    /// <summary>The copy was exported to another mapset before it was copied itself.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_copy_of_a_copy_goes_on_with_the_numbers_too(bool exported)
    {
        var (p, _) = TwoWithItsOwn(cut: true);
        var one = Files(One);
        var copy = Copied(p);
        if (exported) { Pick(copy, Two); Preview(copy); Export(copy, without: "kick"); }
        var second = Copied(copy, name: "copy of the copy");
        string work = OsuEndpoints.WorkFolder(second);
        string? schema = MapsetApply.SchemaFor(work, One) is { } file ? File.ReadAllText(file) : null;
        Pick(second, One);
        Assert.DoesNotContain(Export(second).Plan.Files, f => f.Action is "new" or "remove");
        Assert.Equal(one, Files(One));
        // Nothing in it points into the project it was made from.
        Assert.NotNull(schema);
        Assert.DoesNotContain(@"\\" + Path.GetFileName(copy.OutDir) + @"\\", schema);
    }

    [Fact]
    public void A_copy_has_the_numbers_of_every_mapset_the_project_was_exported_to()
    {
        var p = Made();
        Pick(p, One); Tick(p, "Normal"); Export(p);
        Pick(p, Two); Preview(p); Export(p, without: "kick");
        // Written and undone: it has none.
        Pick(p, Three); Preview(p); OsuEndpoints.Restore(p, Export(p).Written.BackupFolder);
        string from = OsuEndpoints.WorkFolder(p);
        var was = new[] { One, Two, Three }.Select(m => MapsetApply.SchemaFor(from, m) is { } file ? File.ReadAllText(file) : null).ToList();
        Assert.Equal([true, true, false], was.Select(x => x is not null));
        string to = OsuEndpoints.WorkFolder(Copied(p));
        Assert.Equal(was, new[] { One, Two, Three }.Select(m => MapsetApply.SchemaFor(to, m) is { } file ? File.ReadAllText(file) : null));
        Assert.Null(MapsetApply.SchemaFor(to, Path.Combine(_root, "Songs", "4 Fourth")));
        // The project's own are as they were.
        Assert.Equal(was, new[] { One, Two, Three }.Select(m => MapsetApply.SchemaFor(from, m) is { } file ? File.ReadAllText(file) : null));
    }

    [Fact]
    public void What_the_last_dry_run_of_each_mapset_measured_is_still_known()
    {
        var p = Made();
        Pick(p, One); Tick(p, "Normal");
        var size = Export(p).Plan.Size;
        var savings = ExportSize.SavingsOf(p, Of(p), [0.05]);
        Assert.NotEmpty(savings);
        Pick(p, Two); Preview(p);
        Assert.Empty(ExportSize.SavingsOf(p, Of(p), [0.05]));
        OsuEndpoints.DryRun(p, _plugins);
        Pick(p, One);
        Assert.Equal(savings.Keys, ExportSize.SavingsOf(p, Of(p), [0.05]).Keys);
        Assert.Equal((ExportSize.Kind.Now, size!.Total), (ExportSize.Of(p, Of(p))!.Kind, ExportSize.Of(p, Of(p))!.Size.Total));
        Pick(p, Two);
        Assert.Equal(ExportSize.Kind.About, ExportSize.Of(p, Of(p))!.Kind);
    }

    /// <summary>A lane plays a sample of the first mapset: the write there replaces it, and the project has its copy for both.</summary>
    [Fact]
    public void A_sample_out_of_one_mapset_sounds_the_same_in_the_other()
    {
        string kick = Path.Combine(One, "drum-hitnormal.wav");
        var p = Made(kick);
        Pick(p, Two); Preview(p);
        Export(p);
        Assert.Equal([kick], p.LaneSamples("kick").Files);
        var two = Files(Two);
        Pick(p, One); Tick(p, "Normal");
        Export(p);
        var one = Files(One);
        Assert.StartsWith(Path.Combine(Project, "samples"), Assert.Single(p.LaneSamples("kick").Files));
        Pick(p, Two);
        Export(p);
        Assert.Equal(two.Where(f => f.Key.EndsWith(".wav", StringComparison.Ordinal)).Select(f => f.Value).Order(), Files(Two, "*.wav").Select(f => f.Value).Order());
        Pick(p, One);
        Export(p);
        Assert.Equal(one, Files(One));
    }
}
