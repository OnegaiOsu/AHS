using HSAssist.Core.Refinement;
using HSAssist.Server;

namespace HSAssist.Tests.Server;

public sealed class ProjectFormatTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "hsassist-format-" + Guid.NewGuid().ToString("N"));

    public ProjectFormatTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void A_project_without_a_version_reads_as_0_and_the_version_is_written_back()
    {
        var read = RefineFile.Parse("{ \"placedOnly\": true }");
        Assert.Equal(0, read.FormatVersion);
        var saved = RefineFile.Parse(new RefineFile { FormatVersion = ProjectFormat.Current }.ToJson());
        Assert.Equal(ProjectFormat.Current, saved.FormatVersion);
    }

    [Fact]
    public void A_newer_project_is_refused_with_a_message_that_says_why()
    {
        var newer = new RefineFile { FormatVersion = ProjectFormat.Newest + 1 };
        var e = Assert.Throws<ProjectFormat.NewerFormatException>(() => ProjectFormat.Prepare(_folder, newer));
        Assert.Equal("Saved by a newer AHS. Update AHS to open it.", e.Message);
        Assert.False(Directory.Exists(Path.Combine(_folder, ProjectFormat.BackupsFolder)));       // nothing was touched
    }

    private ProjectSession Open()
    {
        const int rate = 8000;
        var silence = new HSAssist.Core.Audio.AudioBuffer(rate, [new float[rate * 4], new float[rate * 4]]);
        var grid = new HSAssist.Core.Beats.BeatGrid([.. Enumerable.Range(0, 9).Select(i => i * 0.5)], 4, [new HSAssist.Core.Beats.TempoSegment(0, 8, 0.5, true, 0)], 4);
        var result = new HSAssist.Core.Pipeline.DrumPipelineResult
        {
            Mix = silence, Beats = null!, MemberDrumStems = new Dictionary<string, HSAssist.Core.Audio.AudioBuffer>(), DrumStem = silence,
            Kit = new HSAssist.Core.Separation.StemSet([new("kick", silence)]), Alignment = new HSAssist.Core.Drums.GridAlignment(grid, 0, 0, "test"),
            TranscribedHits = [], Timings = [],
        };
        var refine = new RefineFile { InstrumentLanes = [new() { Id = "kick", Type = "kick" }], PlacedOnly = true, AudioHash = "test", FormatVersion = ProjectFormat.Current };
        return ProjectSession.FromResult(Path.Combine(_folder, "song.wav"), _folder, result, refine, new StemCache(Path.Combine(_folder, "stems")));
    }

    private int Saved => RefineFile.Load(Path.Combine(_folder, RefineFile.DefaultName)).FormatVersion;

    [Fact]
    public async Task Only_a_project_with_a_built_in_effect_asks_for_a_version_that_knows_them()
    {
        var p = Open();
        p.Flush();
        await Chains.AddDevice(p, null!, "kick", HSAssist.Osu.Effects.NativeDevices.UtilityPath, "", null);
        await Chains.AddDevice(p, null!, "main", HSAssist.Osu.Effects.NativeDevices.LimiterPath, "", null);
        Assert.Equal(3, Saved);             // 0.2.1 reads up to 3
        await Chains.AddDevice(p, null!, "kick", "native:reverb", "", 0);
        Assert.Equal((4, 4), (Saved, p.Refine.FormatVersion));
        Assert.Equal(["Short reverb", "Utility"], Chains.Read(p).Of("kick").Devices.Select(d => d.Name));
        // Every later save keeps it, and this version opens it as it is.
        p.Flush();
        Assert.Equal(4, Saved);
        Assert.Null(ProjectFormat.Prepare(_folder, RefineFile.Load(Path.Combine(_folder, RefineFile.DefaultName))));
        p.ReloadFromDisk();
        Assert.Equal(4, p.Refine.FormatVersion);
    }

    [Fact]
    public async Task An_undo_that_takes_the_effect_out_takes_the_version_back_too()
    {
        var p = Open();
        p.Flush();
        string refine = File.ReadAllText(Path.Combine(_folder, RefineFile.DefaultName));
        await Chains.AddDevice(p, null!, "kick", "native:eq", "", null);
        Assert.Equal(4, Saved);
        // As the history does it: the files as they were.
        File.Delete(ChainEndpoints.PathOf(p));
        File.WriteAllText(Path.Combine(_folder, RefineFile.DefaultName), refine);
        p.ReloadFromDisk();
        Assert.Equal((3, 3), (Saved, p.Refine.FormatVersion));
    }

    [Fact]
    public void An_older_project_gets_its_json_files_copied_before_anything_is_rewritten()
    {
        File.WriteAllText(Path.Combine(_folder, "refine.json"), "{\"placedOnly\":true}");
        File.WriteAllText(Path.Combine(_folder, "midi.json"), "{\"tracks\":[]}");
        File.WriteAllBytes(Path.Combine(_folder, "audio.mp3"), [1, 2, 3]);
        string? backup = ProjectFormat.Prepare(_folder, new RefineFile { FormatVersion = 0 });
        Assert.NotNull(backup);
        Assert.Equal(["midi.json", "refine.json"], Directory.GetFiles(backup!).Select(Path.GetFileName).Order().ToArray());
        Assert.Equal("{\"placedOnly\":true}", File.ReadAllText(Path.Combine(backup!, "refine.json")));
        Assert.StartsWith("v0-", Path.GetFileName(backup!));
    }

    [Fact]
    public void A_current_project_is_not_backed_up()
    {
        File.WriteAllText(Path.Combine(_folder, "refine.json"), "{}");
        Assert.Null(ProjectFormat.Prepare(_folder, new RefineFile { FormatVersion = ProjectFormat.Current }));
        Assert.False(Directory.Exists(Path.Combine(_folder, ProjectFormat.BackupsFolder)));
    }

    [Fact]
    public void Two_backups_in_the_same_second_do_not_overwrite_each_other()
    {
        File.WriteAllText(Path.Combine(_folder, "refine.json"), "{}");
        var now = new DateTime(2026, 12, 18, 1, 2, 3);
        string? a = ProjectFormat.Backup(_folder, 0, now), b = ProjectFormat.Backup(_folder, 0, now);
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void Missing_samples_and_plug_ins_are_listed_by_name()
    {
        string sample = Path.Combine(_folder, "there.wav");
        File.WriteAllBytes(sample, [0]);
        var refine = new RefineFile { LaneSamples = new() { ["kick"] = [sample, @"Z:\gone\kick.wav"], ["snare"] = [@"Z:\gone\snare.wav"] } };
        Assert.Contains("2 of 3 samples are missing", ProjectFormat.MissingSamples(_folder, refine));
        refine.LaneSamples.Remove("kick");
        Assert.Equal(@"A sample is missing: Z:\gone\snare.wav. Its lane is silent until you pick another.", ProjectFormat.MissingSamples(_folder, refine));
        Assert.Null(ProjectFormat.MissingSamples(_folder, new RefineFile()));
        HSAssist.Plugins.ChainDevice Gone(string id, string name = "Pro-L 2") => new(id, $@"Z:\gone\{id}.vst3", id, name, "FabFilter", "");
        Assert.Equal("Not installed: Pro-L 2. Its devices are skipped.", ProjectFormat.MissingPlugins([Gone("a"), Gone("b")]));
        Assert.Equal("Not installed: Pro-L 2, Pro-Q 3. Their devices are skipped.", ProjectFormat.MissingPlugins([Gone("a"), Gone("b", "Pro-Q 3")]));
        Assert.Null(ProjectFormat.MissingPlugins([]));
    }
}
