using System.Text.Json;
using HSAssist.Core.Refinement;
using HSAssist.Plugins;
using HSAssist.Server;

namespace HSAssist.Tests.Server;

public sealed class ProjectFoldersTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hsassist-folders-" + Guid.NewGuid().ToString("N"));

    public ProjectFoldersTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Project(string name)
    {
        string folder = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(folder, "samples"));
        File.WriteAllText(Path.Combine(folder, "song.mp3"), "song");
        File.WriteAllText(Path.Combine(folder, "samples", "kick.wav"), "kick");
        var refine = new RefineFile { SongPath = Path.Combine(folder, "song.mp3"), SourcePath = @"D:\Songs\it's.mp3", InstrumentLanes = [new() { Id = "kick", Type = "kick" }] };
        refine.LaneSamples["kick"] = [Path.Combine(folder, "samples", "kick.wav"), @"D:\library\kick.wav"];
        refine.Save(Path.Combine(folder, RefineFile.DefaultName));
        return folder;
    }

    private static RefineFile Read(string folder) => RefineFile.Parse(File.ReadAllText(Path.Combine(folder, RefineFile.DefaultName)));

    [Fact]
    public void A_renamed_project_finds_its_song_and_samples_and_keeps_its_date()
    {
        string old = Project("Öld & 'odd'");
        string file = Path.Combine(old, RefineFile.DefaultName);
        var time = new DateTime(2025, 3, 4, 5, 6, 8, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(file, time);
        Directory.CreateDirectory(Path.Combine(old, "osu"));
        File.WriteAllText(Path.Combine(old, "osu", "plan.json"), JsonSerializer.Serialize(new Dictionary<string, object> { [Path.Combine(old, "osu", "a.wav")] = new[] { Path.Combine(old, "osu", "b.wav"), "x" } }));
        File.WriteAllText(Path.Combine(old, "broken.json"), "{ not json");

        string now = ProjectFolders.Rename(old, " New name ");

        Assert.Equal(Path.Combine(_root, "New name"), now);
        Assert.False(Directory.Exists(old));
        var refine = Read(now);
        Assert.Equal(Path.Combine(now, "song.mp3"), refine.SongPath);
        Assert.Equal(@"D:\Songs\it's.mp3", refine.SourcePath);
        Assert.Equal([Path.Combine(now, "samples", "kick.wav"), @"D:\library\kick.wav"], refine.LaneSamples["kick"]);
        Assert.Equal(time, File.GetLastWriteTimeUtc(Path.Combine(now, RefineFile.DefaultName)));
        var plan = JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(Path.Combine(now, "osu", "plan.json")))!;
        Assert.Equal([Path.Combine(now, "osu", "b.wav"), "x"], plan[Path.Combine(now, "osu", "a.wav")]);
        Assert.Equal("{ not json", File.ReadAllText(Path.Combine(now, "broken.json")));
    }

    /// <summary>With a synth's samples in it the file is too large to be taken apart as text.</summary>
    [Fact]
    public void Very_large_settings_stay_whole_and_a_plugin_in_the_folder_is_found()
    {
        string old = Project("synth");
        byte[] all = new byte[StateStore.Large];
        new Random(95).NextBytes(all);
        string state = StateStore.Keep(all), plugin = Path.Combine(old, "own.vst3");
        var chains = ChainFile.Empty();
        chains.Lanes["kick"] = new([new ChainDevice("d1", @"C:\VST3\synth.vst3", "c", "Synth", "", state)]) { Instrument = new("instrument", plugin, "c", "Own", "", state), Note = 41 };
        ChainSaves.Save(Path.Combine(old, ChainFile.DefaultName), chains);
        ChainEndpoints.Written(old);
        string now = ProjectFolders.Rename(old, "renamed");
        var chain = ChainFile.Load(Path.Combine(now, ChainFile.DefaultName)).Of("kick");
        Assert.Equal((@"C:\VST3\synth.vst3", state, Path.Combine(now, "own.vst3"), state, 41), (chain.Devices[0].Path, chain.Devices[0].State, chain.Instrument!.Path, chain.Instrument.State, chain.Note));
    }

    [Fact]
    public void What_this_version_does_not_know_stays_in_the_file()
    {
        string old = Project("a"), file = Path.Combine(old, RefineFile.DefaultName);
        File.WriteAllText(file, File.ReadAllText(file).Insert(1, "\"fromLater\": {\"n\": 1.50, \"big\": 12345678901234567890},"));
        string text = File.ReadAllText(Path.Combine(ProjectFolders.Rename(old, "b"), RefineFile.DefaultName));
        Assert.Contains("1.50", text);
        Assert.Contains("12345678901234567890", text);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("a/b")]
    [InlineData("what?")]
    [InlineData("..")]
    [InlineData("end.")]
    [InlineData("nul")]
    [InlineData("COM1.old")]
    [InlineData("TAKEN")]
    public void A_name_that_cannot_be_is_refused_and_nothing_moves(string name)
    {
        string folder = Project("mine");
        Project("taken");
        Assert.NotNull(ProjectFolders.Problem(folder, name));
        Assert.Throws<ArgumentException>(() => ProjectFolders.Rename(folder, name));
        Assert.True(File.Exists(Path.Combine(folder, "song.mp3")));
    }

    [Fact]
    public void Its_own_name_in_other_capitals_is_fine()
    {
        string now = ProjectFolders.Rename(Project("mine"), "Mine");
        Assert.Equal("Mine", Path.GetFileName(Directory.GetDirectories(_root).Single()));
        Assert.Equal(Path.Combine(now, "song.mp3"), Read(now).SongPath);
    }

    [Fact]
    public void A_project_open_elsewhere_or_with_a_file_in_use_stays()
    {
        string folder = Project("busy");
        using (new ProjectHold(folder.ToUpperInvariant()))
        {
            Assert.True(ProjectHold.IsHeld(folder));
            Assert.Throws<InvalidOperationException>(() => ProjectFolders.Rename(folder, "x"));
            Assert.Throws<InvalidOperationException>(() => ProjectFolders.Delete(folder, _ => throw new InvalidOperationException("asked the bin")));
        }
        Assert.False(ProjectHold.IsHeld(folder));
        using (File.Open(Path.Combine(folder, "song.mp3"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Throws<IOException>(() => ProjectFolders.Rename(folder, "x"));
        Assert.True(File.Exists(Path.Combine(folder, "samples", "kick.wav")));
        ProjectFolders.Rename(folder, "x");
    }

    [Fact]
    public void Without_a_bin_the_project_is_not_deleted()
    {
        string folder = Project("keep");
        var said = Assert.Throws<IOException>(() => ProjectFolders.Delete(folder, _ => "no bin."));
        Assert.Contains("was not deleted", said.Message);
        Assert.True(File.Exists(Path.Combine(folder, "song.mp3")));
        // A folder that is no project is never handed to the bin.
        Assert.Throws<InvalidOperationException>(() => ProjectFolders.Delete(_root, _ => null));
        Assert.NotNull(RecycleBin.Move(@"\\nowhere\share\project"));
    }
}
