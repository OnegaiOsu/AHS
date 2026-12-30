using HSAssist.Core.Audio;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Refinement;
using HSAssist.Core.Separation;
using HSAssist.Server;

namespace HSAssist.Tests.Server;

/// <summary>A new project's sections come from the bookmarks of the map its timing comes from, and from nothing else.</summary>
public sealed class MapSectionsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hsassist-sections-" + Guid.NewGuid().ToString("N"));
    private string Mapset => Path.Combine(_root, "mapset");
    private string Song => Path.Combine(Mapset, "audio.mp3");

    public MapSectionsTests()
    {
        Directory.CreateDirectory(Mapset);
        File.WriteAllText(Song, "not really a song");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>120 BPM from 33 ms on: a bar every 2 s.</summary>
    private void Map(string name, int objects, string? bookmarks) => File.WriteAllText(Path.Combine(Mapset, $"a - b (c) [{name}].osu"), string.Join("\r\n",
        ["osu file format v14", "", "[General]", "AudioFilename: audio.mp3", "Mode: 0", "", "[Editor]", .. bookmarks is null ? Array.Empty<string>() : [$"Bookmarks: {bookmarks}"], "DistanceSpacing: 1", "",
         "[Metadata]", $"Version:{name}", "", "[TimingPoints]", "33,500,4,2,1,60,1,0", "", "[HitObjects]", .. Enumerable.Range(0, objects).Select(i => $"256,192,{33 + i * 500},1,0,0:0:0:0:"), ""]));

    private ProjectSession Open(RefineFile refine)
    {
        const int rate = 1000;
        var silence = new AudioBuffer(rate, [new float[rate * 64], new float[rate * 64]]);
        var grid = new BeatGrid([.. Enumerable.Range(0, 129).Select(i => i * 0.5)], 4, [new TempoSegment(0, 128, 0.5, true, 0)], 64);
        var result = new DrumPipelineResult
        {
            Mix = silence, Beats = null!, MemberDrumStems = new Dictionary<string, AudioBuffer>(), DrumStem = silence,
            Kit = new StemSet([new("kick", silence)]), Alignment = new GridAlignment(grid, 0, 0, "test"), TranscribedHits = [], Timings = [],
        };
        string folder = Path.Combine(_root, "project");
        Directory.CreateDirectory(folder);
        return ProjectSession.FromResult(Path.Combine(_root, "audio.mp3"), folder, result, refine, new StemCache(Path.Combine(_root, "stems")));
    }

    private ProjectSession New(string? song) => Open(new() { InstrumentLanes = [], PlacedOnly = true, AudioHash = "test", SourcePath = song });

    /// <summary>Its sections, each at the osu! time of its first bar line, rounded.</summary>
    private static (string Name, int At)[] Sections(ProjectSession p)
    {
        var sections = p.Refine.Sections!;
        Assert.Equal((1, (int)Math.Ceiling(p.Grid.BeatPosition(64) / 4)), (sections[0].FirstBar, sections[^1].LastBar));
        Assert.All(sections.Zip(sections.Skip(1)), s => Assert.Equal(s.First.LastBar + 1, s.Second.FirstBar));
        return [.. sections.Select(s => (s.Name, s.FirstBar == 1 ? 0 : (int)Math.Round(p.Timing!.ToOsuMs(p.Grid.TimeAt((s.FirstBar - 1) * 4)))))];
    }

    [Fact]
    public void Each_bookmark_starts_a_section_at_the_bar_line_closest_to_it()
    {
        // On bar lines, in between, two at one line, and one before and one after the song.
        Map("Hard", 40, "-500,16033,16120,29200,40000,99999");
        Assert.Equal([("Section 1", 0), ("Section 2", 16033), ("Section 3", 30033), ("Section 4", 40033)], Sections(New(Song)));
    }

    [Fact]
    public void They_are_the_bookmarks_of_the_difficulty_the_timing_comes_from()
    {
        Map("Easy", 10, "8033");
        Map("Hard", 40, "16033,32033");
        var p = New(Song);
        Assert.EndsWith("[Hard].osu", p.Timing!.OsuFile);
        Assert.Equal([0, 16033, 32033], Sections(p).Select(s => s.At));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0,20,99999")]
    public void Without_bookmarks_inside_the_song_it_is_one_section(string? bookmarks)
    {
        Map("Easy", 10, "8033");
        Map("Hard", 40, bookmarks);
        Assert.Equal([("Song", 0)], Sections(New(Song)));
    }

    [Fact]
    public void So_is_a_song_that_is_from_no_map() =>
        Assert.Equal([("Song", 0)], Sections(New(null)));

    [Fact]
    public void A_project_that_has_sections_keeps_them()
    {
        Map("Hard", 40, "16033");
        var p = Open(new()
        {
            InstrumentLanes = [], PlacedOnly = true, AudioHash = "test", SourcePath = Song,
            Sections = [new() { Name = "Intro", FirstBar = 1, LastBar = 4 }, new() { Name = "Drop", FirstBar = 5, LastBar = 33 }],
        });
        Assert.Equal([("Intro", 1, 4), ("Drop", 5, 33)], p.Refine.Sections!.Select(s => (s.Name, s.FirstBar, s.LastBar)));

        // Nor do bookmarks set later change a project.
        p = New(Song);
        Map("Hard", 40, "24033,48033");
        p = Open(RefineFile.Load(p.RefinePath));
        Assert.Equal([0, 16033], Sections(p).Select(s => s.At));
    }

    [Fact]
    public void Hundreds_of_bookmarks_still_cover_every_bar_once()
    {
        Map("Hard", 40, string.Join(',', Enumerable.Range(0, 700).Select(i => i * 97)));
        var sections = Sections(New(Song));
        Assert.Equal(sections.Length, sections.Select(s => s.At).Distinct().Count());
        Assert.InRange(sections.Length, 31, 33);
    }
}
