using HSAssist.Core.Audio;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Refinement;
using HSAssist.Core.Separation;
using HSAssist.Server;

namespace HSAssist.Tests.Server;

/// <summary>Save as: a whole copy under a name a project can have, or none at all.</summary>
public sealed class SaveAsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hsassist-saveas-" + Guid.NewGuid().ToString("N"));
    private readonly string _projects, _folder;
    private readonly AppState _state;

    public SaveAsTests()
    {
        (_projects, _folder) = (Path.Combine(_root, "projects"), Path.Combine(_root, "projects", "Song"));
        foreach (string folder in new[] { "a", "z", "backups", Path.Combine("osu", "bounce") }) Directory.CreateDirectory(Path.Combine(_folder, folder));
        const int rate = 8000;
        var sound = new AudioBuffer(rate, [new float[rate * 16], new float[rate * 16]]);
        AudioFile.WriteWav(Path.Combine(_folder, "song.wav"), sound);
        File.WriteAllText(Path.Combine(_folder, "a", "first.txt"), "first");
        File.WriteAllText(Path.Combine(_folder, "z", "last.txt"), "last");
        File.WriteAllText(Path.Combine(_folder, "osu", "bounce", "old.wav"), "");
        var refine = new RefineFile { SongPath = Path.Combine(_folder, "song.wav"), InstrumentLanes = [new() { Id = "kick", Type = "kick" }], PlacedOnly = true, AudioHash = "test", FormatVersion = ProjectFormat.Current };
        refine.Save(Path.Combine(_folder, RefineFile.DefaultName));
        var grid = new BeatGrid([.. Enumerable.Range(0, 33).Select(i => i * 0.5)], 4, [new TempoSegment(0, 32, 0.5, true, 0)], 16);
        var result = new DrumPipelineResult
        {
            Mix = sound, Beats = null!, MemberDrumStems = new Dictionary<string, AudioBuffer>(), DrumStem = sound,
            Kit = new StemSet([new("kick", sound)]), Alignment = new GridAlignment(grid, 0, 0, "test"), TranscribedHits = [], Timings = [],
        };
        _state = new(HSAssist.Core.Platform.AppPaths.ForRepository(_root) with { ProjectsDir = _projects }, []);
        _state.Session = ProjectSession.FromResult(Path.Combine(_folder, "song.wav"), _folder, result, refine, new StemCache(Path.Combine(_root, "stems")));
    }

    public void Dispose()
    {
        foreach (string file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    private string[] Folders() => [.. Directory.GetDirectories(_projects).Select(d => Path.GetFileName(d)!).Order(StringComparer.Ordinal)];

    [Fact]
    public void The_copy_is_whole_and_has_its_own_song()
    {
        var job = ProjectFileEndpoints.SaveAs(_state, " Copy ");
        string copy = Path.Combine(_projects, "Copy");
        Assert.Equal(Path.Combine(copy, "song.wav"), RefineFile.Load(Path.Combine(copy, RefineFile.DefaultName)).SongPath);
        Assert.Equal(("first", "last"), (File.ReadAllText(Path.Combine(copy, "a", "first.txt")), File.ReadAllText(Path.Combine(copy, "z", "last.txt"))));
        Assert.False(File.Exists(Path.Combine(copy, "osu", "bounce", "old.wav")));
        Assert.Equal(["Copy", "Song"], Folders());
        Assert.True(SpinWait.SpinUntil(() => job.Finished, TimeSpan.FromSeconds(60)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("a/b")]
    [InlineData("what?")]
    [InlineData("end.")]
    [InlineData("nul")]
    [InlineData("COM1.old")]
    [InlineData("SONG")]
    [InlineData("file")]
    [InlineData("A name that is much too long. A name that is much too long. A name that is much too long. A name that is much too long. A name")]
    public void A_name_that_renaming_refuses_is_refused_here_too(string name)
    {
        File.WriteAllText(Path.Combine(_projects, "file"), "");
        if (name != "SONG") Assert.Throws<ArgumentException>(() => ProjectFolders.Rename(_folder, name));
        Assert.Throws<ArgumentException>(() => ProjectFileEndpoints.SaveAs(_state, name));
        Assert.Equal(["Song"], Folders());
        Assert.Null(_state.Job);
    }

    [Fact]
    public void A_copy_that_fails_halfway_leaves_nothing()
    {
        // Copied first; a copy of it is read-only too.
        File.SetAttributes(Path.Combine(_folder, "a", "first.txt"), FileAttributes.ReadOnly);
        using (File.Open(Path.Combine(_folder, "z", "last.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<IOException>(() => ProjectFileEndpoints.SaveAs(_state, "Copy"));
        Assert.Equal(["Song"], Folders());
    }

    [Fact]
    public void Nor_does_one_whose_song_is_missing()
    {
        File.Delete(Path.Combine(_folder, "song.wav"));
        Assert.Throws<FileNotFoundException>(() => ProjectFileEndpoints.SaveAs(_state, "Copy"));
        Assert.Equal(["Song"], Folders());
    }

    [Fact]
    public void While_another_song_opens_nothing_is_copied()
    {
        typeof(AppState).GetProperty(nameof(AppState.Job))!.SetValue(_state, new OpenJob("other.wav"));
        Assert.Throws<InvalidOperationException>(() => ProjectFileEndpoints.SaveAs(_state, "Copy"));
        Assert.Equal(["Song"], Folders());
    }
}
