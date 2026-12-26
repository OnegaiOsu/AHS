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
        var newer = new RefineFile { FormatVersion = ProjectFormat.Current + 1 };
        var e = Assert.Throws<ProjectFormat.NewerFormatException>(() => ProjectFormat.Prepare(_folder, newer));
        Assert.Equal("Saved by a newer AHS. Update AHS to open it.", e.Message);
        Assert.False(Directory.Exists(Path.Combine(_folder, ProjectFormat.BackupsFolder)));       // nothing was touched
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
        Assert.Contains("2 of 3 samples are missing", ProjectFormat.MissingSamples(refine));
        refine.LaneSamples.Remove("kick");
        Assert.Equal(@"A sample is missing: Z:\gone\snare.wav. Its lane is silent until you pick another.", ProjectFormat.MissingSamples(refine));
        Assert.Null(ProjectFormat.MissingSamples(new RefineFile()));
        HSAssist.Plugins.ChainDevice Gone(string id, string name = "Pro-L 2") => new(id, $@"Z:\gone\{id}.vst3", id, name, "FabFilter", "");
        Assert.Equal("Not installed: Pro-L 2. Its devices are skipped.", ProjectFormat.MissingPlugins([Gone("a"), Gone("b")]));
        Assert.Equal("Not installed: Pro-L 2, Pro-Q 3. Their devices are skipped.", ProjectFormat.MissingPlugins([Gone("a"), Gone("b", "Pro-Q 3")]));
        Assert.Null(ProjectFormat.MissingPlugins([]));
    }
}
