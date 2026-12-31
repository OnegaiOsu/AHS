using System.Text.Json.Nodes;
using AHS.Core.Audio;
using AHS.Core.Beats;
using AHS.Core.Pipeline;
using AHS.Core.Refinement;
using AHS.Server;
using AHS.Server.Playback;
using AHS.Tests.Audio;

namespace AHS.Tests.Server;

/// <summary>New projects start a song where osu! does. Those from before keep the start their hits were placed by, whatever is done with them.</summary>
public sealed class SongStartProjectsTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ahs-starts-" + Guid.NewGuid().ToString("N"))).FullName;
    private readonly string _projects, _song;
    private readonly byte[] _bare;
    private readonly AppState _state;
    private readonly DrumPipeline _pipeline = new(null!, new DrumPipelineOptions(new Dictionary<string, double>()));

    public SongStartProjectsTests()
    {
        _projects = Directory.CreateDirectory(Path.Combine(_root, "projects")).FullName;
        _song = Path.Combine(_root, "song.mp3");
        File.WriteAllBytes(_song, _bare = SongStartTests.Bare(Path.Combine(_root, "x.mp3")));
        _state = new(AHS.Core.Platform.AppPaths.ForRepository(_root) with { ProjectsDir = _projects }, []);
        Known(_song);
    }

    public void Dispose()
    {
        _pipeline.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    /// <summary>The song's grid is known, wherever it starts: no model runs.</summary>
    private void Known(string song)
    {
        foreach (string end in new[] { "", "-osu" })
            _state.Stems.SaveGrid(ProjectSession.HashOf(song) + end, new BeatGrid([0, 0.5, 1, 1.5, 2], 4, [new TempoSegment(0, 4, 0.5, true, 0)], 2));
    }

    private string Project(string name, bool isNew, int version = ProjectFormat.Current)
    {
        string folder = Directory.CreateDirectory(Path.Combine(_projects, name)).FullName, song = Path.Combine(folder, "song.mp3");
        File.Copy(_song, song);
        var refine = new RefineFile
        {
            SongPath = song, AudioHash = ProjectSession.HashOf(song), InstrumentLanes = [new() { Id = "kick", Type = "kick" }], PlacedOnly = version > 0, NoStems = true,
            FormatVersion = version, StartsAsOsu = isNew,
        };
        refine.Save(FileOf(folder));
        return folder;
    }

    private static string FileOf(string folder) => Path.Combine(folder, RefineFile.DefaultName);

    private ProjectSession Open(string folder) =>
        ProjectSession.Open(RefineFile.Load(FileOf(folder)).SongPath!, folder, _pipeline, new Progress<PipelineProgress>(), _state.Stems, CancellationToken.None);

    [Fact]
    public void A_project_made_now_has_the_note()
    {
        var job = _state.NewProject(_song);
        string folder = Assert.Single(Directory.GetDirectories(_projects));
        Assert.True(RefineFile.Load(FileOf(folder)).StartsAsOsu);
        Assert.True(SpinWait.SpinUntil(() => job.Finished, TimeSpan.FromSeconds(60)));
    }

    [Theory]
    [InlineData(0, 3), InlineData(1, 3), InlineData(2, 3), InlineData(3, 3), InlineData(4, 4)]
    public void One_from_before_starts_and_is_saved_as_ever(int version, int saved)
    {
        string folder = Project("Old", isNew: false, version);
        for (int i = 0; i < 2; i++)
        {
            var p = Open(folder);
            Assert.Equal(AudioFile.Read(_song).Channels, p.Mix.Channels);
            p.Flush();
            var file = JsonNode.Parse(File.ReadAllText(FileOf(folder)))!.AsObject();
            Assert.Equal(saved, (int)file["formatVersion"]!);
            Assert.False(file.ContainsKey("startsAsOsu"));
            Assert.Equal(ProjectSession.HashOf(_song), p.Hash);
        }
    }

    [Fact]
    public void A_new_one_starts_as_osu_and_only_then_needs_this_version()
    {
        string folder = Project("New", isNew: true);
        var p = Open(folder);
        Assert.Equal(529, SongStartTests.Later(p.Mix, AudioFile.Read(_song)));
        Assert.Equal((ProjectFormat.WithOsuStart, true), (RefineFile.Load(FileOf(folder)).FormatVersion, RefineFile.Load(FileOf(folder)).StartsAsOsu));
        ProjectFormat.RequireReadable(p.Refine);

        // This one starts at the same place either way: earlier versions can open it, and it shares its stems.
        File.WriteAllBytes(_song, SongStartTests.Noted(_bare, "LAME3.100", 576, 1000));
        Known(_song);
        string same = Project("Same", isNew: true);
        p = Open(same);
        Assert.Equal((ProjectFormat.Current, true), (RefineFile.Load(FileOf(same)).FormatVersion, RefineFile.Load(FileOf(same)).StartsAsOsu));
        Assert.Equal(ProjectSession.HashOf(_song), p.Hash);
        Assert.Equal(AudioFile.Read(_song).Channels, p.Mix.Channels);
    }

    [Fact]
    public void Old_and_new_projects_of_a_song_keep_what_is_made_from_it_apart()
    {
        // In turns: whichever comes first must not decide for the other.
        ProjectSession old = Open(Project("Old", isNew: false)), made = Open(Project("New", isNew: true)), other = Open(Project("Old 2", isNew: false));
        Assert.Equal(old.StemFolder, other.StemFolder);
        Assert.NotEqual(old.StemFolder, made.StemFolder);
        foreach (var p in new[] { old, made, other })
        {
            // What plays, what the MP3 export renders, and what is drawn.
            foreach (string name in new[] { "song", "nodrums" })
            {
                Assert.Equal(p.Mix.Channels, AudioFile.Read(LiveAudioCache.Song(p, name, p.Mix.SampleRate)).Channels);
                var (path, gain) = p.PlaybackAudio(name)!.Value;
                Assert.Equal(0, ByEar(FlacWriter.Read(path, gain), p.Mix));
            }
            Assert.StartsWith(p.StemFolder, StemPeaks.PathOf(p, "song"));
            StemPeaks.Get(p, "song");
        }
        Assert.NotEqual(File.ReadAllBytes(StemPeaks.PathOf(old, "song")), File.ReadAllBytes(StemPeaks.PathOf(made, "song")));
    }

    [Fact]
    public void Its_exports_start_where_it_plays()
    {
        ProjectSession old = Open(Project("Old", isNew: false)), made = Open(Project("New", isNew: true));
        AudioBuffer Aligned(ProjectSession p) { p.ExportMidi(); return AudioFile.Read(Path.Combine(p.OutDir, "song_aligned_to_midi.wav")); }
        Assert.Equal(529, ByEar(Aligned(made), Aligned(old)));
        AudioBuffer Mp3(ProjectSession p) => AudioFile.Read(p.ExportMp3(MixMode.Original, new MixLevels()).Path);
        Assert.Equal(529, ByEar(Mp3(made), Mp3(old)));
    }

    /// <summary>How many samples later the same sound comes, where it was coded again in between.</summary>
    private static int ByEar(AudioBuffer sound, AudioBuffer than) =>
        Enumerable.Range(-1500, 3001).MinBy(by => Enumerable.Range(30000, 2000).Sum(i => Math.Pow(sound.Channels[0][i + by] - than.Channels[0][i], 2)));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_start_stays_with_the_project(bool isNew)
    {
        int later = isNew ? 529 : 0;
        var plain = AudioFile.Read(_song);
        string folder = Project("One", isNew);
        var p = Open(folder);
        void Is(ProjectSession session)
        {
            Assert.Equal(later, SongStartTests.Later(session.Mix, plain));
            session.Flush();
            Assert.Equal((isNew, isNew ? 5 : 3), (RefineFile.Load(FileOf(session.OutDir)).StartsAsOsu, RefineFile.Load(FileOf(session.OutDir)).FormatVersion));
        }

        // An undo, even of a file that says otherwise.
        var other = RefineFile.Load(FileOf(folder));
        (other.StartsAsOsu, other.FormatVersion) = (!isNew, ProjectFormat.Current);
        other.Save(FileOf(folder));
        p.ReloadFromDisk();
        Is(p);
        Is(Open(folder));

        // Save As.
        _state.Session = p;
        var job = ProjectFileEndpoints.SaveAs(_state, "Copy");
        Assert.True(SpinWait.SpinUntil(() => job.Finished, TimeSpan.FromSeconds(60)));
        Is(Open(Path.Combine(_projects, "Copy")));

        // A backup put back.
        string backup = ProjectFormat.Backup(folder, 3)!;
        File.WriteAllText(FileOf(folder), "");
        ProjectRepair.Restore(folder, new ProjectBackup(backup, DateTime.Now));
        Is(Open(folder));

        // Another song: read by the same rule as the one before.
        string lame = Path.Combine(_root, "lame.mp3");
        File.WriteAllBytes(lame, SongStartTests.Noted(_bare, "", 0, 0));
        Known(lame);
        plain = AudioFile.Read(lame);
        ProjectRepair.UseSong(folder, lame);
        Is(Open(folder));
    }
}
