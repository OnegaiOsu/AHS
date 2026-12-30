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

    // ---- What a crash leaves ------------------------------------------------------------------------

    /// <summary>A copy that ended in the middle, days ago.</summary>
    private string Unfinished(string? name = null, int days = 2)
    {
        string folder = Path.Combine(_projects, name ?? ProjectFileEndpoints.UnfinishedName());
        Directory.CreateDirectory(Path.Combine(folder, "samples"));
        File.WriteAllText(Path.Combine(folder, "samples", "kick.wav"), "kick");
        File.SetAttributes(Path.Combine(folder, "samples", "kick.wav"), FileAttributes.ReadOnly);
        Directory.SetCreationTimeUtc(folder, DateTime.UtcNow.AddDays(-days));
        return folder;
    }

    [Fact]
    public void A_copy_that_a_crash_cut_off_goes()
    {
        Unfinished();
        Unfinished();
        ProjectFileEndpoints.Tidy(_projects);
        Assert.Equal(["Song"], Folders());
        Assert.True(File.Exists(Path.Combine(_folder, "a", "first.txt")));
        ProjectFileEndpoints.Tidy(Path.Combine(_root, "no such folder"));
    }

    [Fact]
    public void One_still_being_made_in_another_window_stays()
    {
        string folder = Unfinished();
        using (new ProjectHold(folder)) ProjectFileEndpoints.Tidy(_projects);
        Assert.True(File.Exists(Path.Combine(folder, "samples", "kick.wav")));
        ProjectFileEndpoints.Tidy(_projects);
        Assert.False(Directory.Exists(folder));
    }

    /// <summary>Another computer may work in the same folder: its copies can't be asked about, but none takes a day.</summary>
    [Fact]
    public void So_do_a_new_one_a_whole_one_and_folders_that_only_look_alike()
    {
        string whole = Unfinished(), worked = Unfinished();
        Directory.CreateDirectory(Path.Combine(worked, ProjectFormat.BackupsFolder));
        File.Copy(Path.Combine(_folder, RefineFile.DefaultName), Path.Combine(whole, RefineFile.DefaultName));
        string id = Guid.NewGuid().ToString("N");
        string[] stay = [whole, worked, Unfinished(days: 0), Unfinished(days: -3), Unfinished($"{id}.tmp"), Unfinished($"AHS copy {id}"), Unfinished($"AHS copy {id}.tmp (2)"), Unfinished($"My AHS copy {id}.tmp"), Unfinished("AHS copy of Song.tmp"), Unfinished("Half a project")];
        ProjectFileEndpoints.Tidy(_projects);
        Assert.All(stay, folder => Assert.True(File.Exists(Path.Combine(folder, "samples", "kick.wav")), folder));
    }

    /// <summary>From before its folder is there until that has the project's name, a copy is known to be under way.</summary>
    [Fact]
    public void A_copy_under_way_is_never_taken_for_a_left_one()
    {
        for (int i = 0; i < 400; i++) File.WriteAllText(Path.Combine(_folder, "a", $"{i}.txt"), $"{i}");
        int seen = 0, loose = 0;
        bool over = false;
        var watch = new Thread(() =>
        {
            while (!Volatile.Read(ref over))
            {
                foreach (string folder in Directory.GetDirectories(_projects, "AHS copy *"))
                {
                    // Old enough to go, were it not for that.
                    try { Directory.SetCreationTimeUtc(folder, DateTime.UtcNow.AddDays(-2)); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                    seen++;
                    if (!ProjectHold.IsHeld(folder) && Directory.Exists(folder)) loose++;
                }
                ProjectFileEndpoints.Tidy(_projects);
            }
        });
        watch.Start();
        OpenJob job;
        try { job = ProjectFileEndpoints.SaveAs(_state, "Copy"); }
        finally { Volatile.Write(ref over, true); watch.Join(); }
        Assert.True(seen > 0, "it was never looked at in time");
        Assert.Equal(0, loose);
        Assert.Equal(401, Directory.GetFiles(Path.Combine(_projects, "Copy", "a")).Length);
        Assert.Equal(["Copy", "Song"], Folders());
        Assert.True(SpinWait.SpinUntil(() => job.Finished, TimeSpan.FromSeconds(60)));
    }

    [Fact]
    public void While_another_song_opens_nothing_is_copied()
    {
        typeof(AppState).GetProperty(nameof(AppState.Job))!.SetValue(_state, new OpenJob("other.wav"));
        Assert.Throws<InvalidOperationException>(() => ProjectFileEndpoints.SaveAs(_state, "Copy"));
        Assert.Equal(["Song"], Folders());
    }
}
