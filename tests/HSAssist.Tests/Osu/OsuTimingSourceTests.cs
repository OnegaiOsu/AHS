using HSAssist.Core.Beats;
using HSAssist.Osu;

namespace HSAssist.Tests.Osu;

public sealed class OsuTimingSourceTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "hsassist-timing-" + Guid.NewGuid().ToString("N"));

    public OsuTimingSourceTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private void Write(string name, string audio, string version, int objects, string timing) =>
        File.WriteAllText(Path.Combine(_folder, name), $"""
            osu file format v14

            [General]
            AudioFilename: {audio}
            AudioLeadIn: 1500
            Mode: 0

            [Metadata]
            Version:{version}

            [TimingPoints]
            {timing}

            [HitObjects]
            {string.Join("\n", Enumerable.Range(0, objects).Select(i => $"256,192,{1000 + 250 * i},1,0,0:0:0:0:"))}
            """);

    [Fact]
    public void Finds_difficulties_that_play_the_song_most_objects_first()
    {
        File.WriteAllBytes(Path.Combine(_folder, "audio.mp3"), [0]);
        Write("a [Easy].osu", "audio.mp3", "Easy", 10, "1000,500,4,2,0,60,1,0");
        Write("b [Hard].osu", "audio.mp3", "Hard", 40, "1000,500,4,2,0,60,1,0\n1500,-100,4,2,0,60,0,0\n9000,400,3,2,0,60,1,0");
        Write("c [Other].osu", "other.mp3", "Other", 99, "0,300,4,2,0,60,1,0");

        var found = OsuTimingSource.Find(Path.Combine(_folder, "audio.mp3"));
        Assert.Equal(["Hard", "Easy"], found.Select(c => c.Version));
        Assert.Equal(2, found[0].RedLines);               // the green line is not a red line
        Assert.Equal(120, found[0].Bpm, 6);
        Assert.Equal(1500, found[0].AudioLeadInMs);

        var map = OsuTimingSource.Lift(found[0].Path);
        Assert.Equal(TimingSources.Osu, map.Source);
        Assert.Equal([1000.0, 9000.0], map.RedLines.Select(l => l.OffsetMs));
        Assert.Equal(3, map.RedLines[1].Meter);
        Assert.Equal(40, OsuTimingSource.ObjectTimes(found[0].Path).Count);
    }

    [Fact]
    public async Task A_tempo_no_song_has_ends_all_the_same()
    {
        // As in a map that is out there: 1E-298 ms per beat for an effect.
        Write("a [Hard].osu", "audio.mp3", "Hard", 10, "1000,500,4,2,0,60,1,0\n61686,1E-298,4,2,0,60,1,0\n61878,1E+300,4,2,0,60,1,0\n63000,500,4,2,0,60,1,0");
        var timing = OsuTimingSource.Lift(Path.Combine(_folder, "a [Hard].osu"));
        var grid = await Task.Run(() => timing.ToBeatGrid(200)).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.InRange(grid.BeatTimes.Count, 100, 1000);
        Assert.Equal(63.5, grid.TimeAt(Math.Round(grid.BeatPosition(63.5))), 6);
    }

    [Theory]
    [InlineData("[Editor]\nBookmarks: 100,2000,30000", new[] { 100.0, 2000, 30000 })]
    [InlineData("[Editor]\nDistanceSpacing: 1.2\nBookmarks:100, 2000,,x,\n", new[] { 100.0, 2000 })]
    [InlineData("[Editor]\nBookmarks:", new double[0])]
    [InlineData("[Metadata]\nTags:Bookmarks: 5\nBookmarks: 6", new double[0])]
    [InlineData("", new double[0])]
    public void Reads_the_editors_bookmarks(string editor, double[] expected)
    {
        string map = Path.Combine(_folder, "a [Hard].osu");
        File.WriteAllText(map, $"osu file format v14\n\n{editor}\n\n[TimingPoints]\n1000,500,4,2,0,60,1,0\n");
        Assert.Equal(expected, OsuTimingSource.Bookmarks(map));
    }
}
