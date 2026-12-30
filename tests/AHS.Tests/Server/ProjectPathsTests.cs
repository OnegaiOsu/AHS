using HSAssist.Core.Audio;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.IO;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Refinement;
using HSAssist.Core.Separation;
using HSAssist.Osu;
using HSAssist.Server;

namespace HSAssist.Tests.Server;

/// <summary>
/// Paths in a project's files that lead where AHS does not look (<see cref="PathRule"/>). The files here are really there, so whatever
/// looked at one all the same would find it: each of these has to be missing.
/// </summary>
public sealed class ProjectPathsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hsassist-paths-" + Guid.NewGuid().ToString("N"));
    private readonly string _projects, _away, _folder;

    public ProjectPathsTests()
    {
        _projects = Directory.CreateDirectory(Path.Combine(_root, "projects")).FullName;
        _away = Directory.CreateDirectory(Path.Combine(_root, "Artist - Title")).FullName;
        _folder = Directory.CreateDirectory(Path.Combine(_projects, "Song")).FullName;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>A file of the folder beside the projects, by a path that Windows (or this system) follows and the rule does not allow.</summary>
    private string Away(string name) => (OperatingSystem.IsWindows() ? @"\\.\" : "/") + Path.Combine(_away, name);

    private static AudioBuffer Sound(int seconds) => new(8000, [new float[8000 * seconds], new float[8000 * seconds]]);
    private string Put(string name, int seconds = 1) { AudioFile.WriteWav(Path.Combine(_away, name), Sound(seconds)); return Away(name); }

    private const string Map = "Artist - Title (Mapper) [Hard].osu";
    private string PutMap()
    {
        File.WriteAllText(Path.Combine(_away, Map), "osu file format v14\n\n[General]\nAudioFilename: song.wav\nMode: 0\n\n[Metadata]\nTitle:Title\nArtist:Artist\nCreator:Mapper\nVersion:Hard\n\n[TimingPoints]\n0,500,4,2,1,60,1,0\n\n[HitObjects]\n256,192,1000,1,0,0:0:0:0:\n");
        return Away(Map);
    }

    private void Save(RefineFile refine) => refine.Save(Path.Combine(_folder, RefineFile.DefaultName));
    private AppState State() => new(HSAssist.Core.Platform.AppPaths.ForRepository(_root) with { ProjectsDir = _projects }, []);

    private ProjectSession Open()
    {
        var grid = new BeatGrid([.. Enumerable.Range(0, 33).Select(i => i * 0.5)], 4, [new TempoSegment(0, 32, 0.5, true, 0)], 16);
        var result = new DrumPipelineResult
        {
            Mix = Sound(16), Beats = null!, MemberDrumStems = new Dictionary<string, AudioBuffer>(), DrumStem = Sound(16),
            Kit = new StemSet([new("kick", Sound(16))]), Alignment = new GridAlignment(grid, 0, 0, "test"), TranscribedHits = [], Timings = [],
        };
        return ProjectSession.FromResult(Path.Combine(_folder, "song.wav"), _folder, result, RefineFile.Load(Path.Combine(_folder, RefineFile.DefaultName)), new StemCache(Path.Combine(_root, "stems")));
    }

    private static RefineFile New() => new() { InstrumentLanes = [new() { Id = "kick", Type = "kick" }, new() { Id = "snare", Type = "snare" }], PlacedOnly = true, AudioHash = "test", FormatVersion = ProjectFormat.Current };

    [Fact]
    public void The_files_these_tests_put_away_can_be_found_by_who_looks() => Assert.True(File.Exists(Put("song.wav")) && File.Exists(PutMap()) && Directory.Exists(Away("")));

    [Fact]
    public void The_list_shows_the_project_and_its_song_is_missing_until_it_is_picked()
    {
        string song = Put("song.wav");
        PutMap();
        var refine = New();
        (refine.SongPath, refine.SourcePath) = (song, song);
        Save(refine);

        var state = State();
        Assert.Equal("Song", state.ListProjects().Single().Name);
        var listed = state.SavedProjects().Single();
        // Not "Artist - Title - Mapper": that stands in the map beside the song.
        Assert.Equal(("song", new ProjectTrouble($"Its song is missing: {song}", NeedsSong: true)), (listed.Name, listed.Trouble));
        Assert.Equal($"\"Song\" can't be opened. Its song is missing: {song}", Assert.Throws<InvalidOperationException>(() => state.OpenProject(_folder)).Message);

        // Picked by hand it is copied into the project.
        ProjectRepair.UseSong(_folder, Path.Combine(_away, "song.wav"));
        Assert.Null(State().SavedProjects().Single().Trouble);
        Assert.Equal(Path.Combine(_folder, "song.wav"), RefineFile.Load(Path.Combine(_folder, RefineFile.DefaultName)).SongPath);
    }

    [Fact]
    public void A_song_beside_the_project_file_is_found_by_its_name()
    {
        var refine = New();
        refine.SongPath = Put("song.wav");
        Save(refine);
        AudioFile.WriteWav(Path.Combine(_folder, "song.wav"), Sound(2));
        var listed = State().SavedProjects().Single();
        Assert.Equal((Path.Combine(_folder, "song.wav"), (ProjectTrouble?)null), (listed.Song, listed.Trouble));
    }

    [Fact]
    public void Samples_are_missing_until_one_of_that_name_is_in_the_project()
    {
        var refine = New();
        refine.LaneSamples["kick"] = [Put("kick.wav")];
        refine.AutoSamples["snare"] = Put("snare.wav");
        Save(refine);
        Assert.StartsWith("A sample is missing: ", ProjectFormat.MissingSamples(_folder, refine));
        var p = Open();
        var state = State();
        state.Session = p;
        string here = Path.Combine(_folder, "kick.wav");
        Assert.Equal([here], p.LaneSamples("kick").Files);
        Assert.Empty(p.LaneSamples("snare").Files);
        Assert.Empty(p.SamplePaths());
        Assert.Empty(state.ExtraSampleFolders());
        Assert.False(File.Exists(p.LaneSamples("kick").Files[0]));
        // What the project's file says stays as it is.
        Assert.Equal([Away("kick.wav")], RefineFile.Load(p.RefinePath).LaneSamples["kick"]);

        // One the user picks there is theirs: the project gets a copy, and plays it the next time too.
        p.SetLaneSamples("snare", [Away("snare.wav")]);
        string copy = Path.Combine(_folder, KeptSamples.Folder, "snare.wav");
        Assert.Equal([copy], Open().LaneSamples("snare").Files);
        Assert.True(File.Exists(copy));
    }

    [Fact]
    public void The_export_window_starts_without_the_mapset_and_without_names_that_are_paths()
    {
        PutMap();
        Put("song.wav");
        Put("hit.wav");
        var refine = New();
        refine.SourcePath = Away("song.wav");
        Save(refine);
        string settings = Path.Combine(_folder, "osu", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        string Json(string path) => System.Text.Json.JsonSerializer.Serialize(path);
        File.WriteAllText(settings, $$"""{ "mapsetFolder": {{Json(Away(""))}}, "songsFolder": {{Json(Away(""))}}, "difficulties": [{{Json(Away(Map))}}, "x.osu"], "baseDifficulty": {{Json(Away(Map))}}, "hitnormal": { "sample": {{Json(Away("hit.wav"))}} } }""");
        var p = Open();
        var s = OsuEndpoints.SettingsOf(p);
        Assert.Equal((null, null, null), (s.MapsetFolder, s.SongsFolder, s.BaseDifficulty));
        Assert.Equal(["x.osu"], s.Difficulties);
        Assert.Null(OsuEndpoints.BaseMapOf(p));
        Assert.Null(OsuEndpoints.SuggestedMapsetOf(p));
        Assert.Equal(Path.Combine(_folder, "hit.wav"), OsuEndpoints.HitnormalFile(p, s));

        // Nor does the project know it as one of its mapsets.
        File.WriteAllText(Path.Combine(_folder, "osu", "mapsets.json"), $$"""{ {{Json(Away("").TrimEnd('/', '\\'))}}: { "difficulties": [{{Json(Map)}}] }, {{Json(_away)}}: { "difficulties": [{{Json(Away(Map))}}, {{Json(Map)}}] } }""");
        Assert.Equal([_away], MapsetChoices.Of(p).Select(m => m.Folder));
        Assert.Equal([Map], MapsetChoices.Pick(p, s, _away).Difficulties);
        Assert.Empty(p.OsuTimingCandidates());
        var state = State();
        state.Session = p;
        Assert.Empty(state.MapsetFolders());
    }

    [Fact]
    public void The_map_its_timing_came_from_is_not_read()
    {
        PutMap();
        Save(New());
        File.WriteAllText(Path.Combine(_folder, "timing.json"), $$"""{ "redLines": [{ "offsetMs": 0, "msPerBeat": 400, "meter": 4 }], "audioOffsetMs": 0, "source": "osu", "osuFile": {{System.Text.Json.JsonSerializer.Serialize(Away(Map))}} }""");
        var p = Open();
        Assert.Equal(Path.Combine(_folder, Map), p.Timing!.OsuFile);
        Assert.Equal(400, p.Timing.RedLines[0].MsPerBeat);
        Assert.Equal(TimingState.Same, TimingUpdate.Check(p).State);         // it has another tempo, which was not seen
    }

    [Fact]
    public void A_backup_is_not_put_back_there()
    {
        PutMap();
        string backup = Path.Combine(_folder, "osu", "backups", "20261224-180312");
        Directory.CreateDirectory(Path.Combine(backup, "files"));
        File.WriteAllText(Path.Combine(backup, "files", Map), "from the backup");
        File.WriteAllText(Path.Combine(backup, "manifest.json"), $$"""{ "time": "2026-12-24T18:03:12Z", "mapsetFolder": {{System.Text.Json.JsonSerializer.Serialize(Away(""))}}, "created": [], "replaced": [{{System.Text.Json.JsonSerializer.Serialize(Map)}}], "removed": [] }""");
        Assert.StartsWith("The mapset folder is missing", Assert.Throws<DirectoryNotFoundException>(() => MapsetApply.Restore(backup)).Message);
        Assert.StartsWith("osu file format", File.ReadAllText(Path.Combine(_away, Map)));
    }

    /// <summary>Its hash names the song's folder in the app's cache, a track's number its frozen file: neither leads out of there.</summary>
    [Fact]
    public void Ids_that_are_paths_stay_names()
    {
        string stems = Path.Combine(_root, "stems");
        foreach (string id in new[] { Away("x"), @"\\server\share\x", @"..\..\x", "../../x", @"C:\x" })
        {
            Assert.Equal(Path.Combine(stems, "x"), new StemCache(stems).Folder(id));
            Save(New());
            Assert.Equal(Path.Combine(_folder, "frozen", "x.v2.wav"), MidiTracks.FrozenPath(Open(), id));
        }
    }

    [Fact]
    public void Sounds_an_export_before_was_made_of_are_not_looked_for()
    {
        string schema = Path.Combine(_folder, "osu", "sample-schema.json");
        Directory.CreateDirectory(Path.GetDirectoryName(schema)!);
        File.WriteAllText(schema, $$"""{ "soft-hitnormal5": [{ "path": {{System.Text.Json.JsonSerializer.Serialize(Put("kick.wav"))}}, "level": 1 }], "soft-hitclap5": [{ "path": "hsassist:skin-hitnormal" }], "soft-hitfinish5": [{ "path": "" }] }""");
        var read = SchemaFile.Read(schema);
        Assert.Equal(Path.Combine(_folder, "osu", "kick.wav"), read["soft-hitnormal5"][0].Path);
        // The two that stand for no file stay what they are.
        Assert.True(SchemaFile.IsSkin(read["soft-hitclap5"]));
        Assert.Equal("", read["soft-hitfinish5"][0].Path);
    }

    /// <summary>The record of copied samples names files of the mapset, and copies by their names in the project.</summary>
    [Fact]
    public void Copies_that_a_record_names_elsewhere_are_not_taken()
    {
        string sample = Put("kick.wav");
        var refine = New();
        refine.LaneSamples["kick"] = [Path.Combine(_away, "gone.wav")];
        string Json(string path) => System.Text.Json.JsonSerializer.Serialize(path);
        Directory.CreateDirectory(Path.Combine(_folder, "osu"));
        File.WriteAllText(Path.Combine(_folder, "osu", "kept-samples.json"), $$"""{ "project": {{Json(_folder)}}, "files": { {{Json(Path.Combine(_away, "gone.wav"))}}: { "copy": {{Json(sample)}}, "written": {} } } }""");
        KeptSamples.Mend(_folder, refine);
        Assert.Equal([Path.Combine(_away, "gone.wav")], refine.LaneSamples["kick"]);
    }
}
