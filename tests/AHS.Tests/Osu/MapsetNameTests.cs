using System.Text.Json.Nodes;
using HSAssist.Core.Audio;
using HSAssist.Osu;
using Mapping_Tools.Core.HitsoundStuff;

namespace HSAssist.Tests.Osu;

/// <summary>The lists a project keeps of its samples and backups give names to files, plain ones only, and are never left half written.</summary>
public sealed class MapsetNameTests : IDisposable
{
    private const string Normal = "A - T (c) [Normal].osu";
    private readonly string _root = Directory.CreateTempSubdirectory("hsassist-names-").FullName;
    private string Mapset => Path.Combine(_root, "Songs", "1 Made up");
    private string Work => Path.Combine(_root, "project", "osu");
    private string Schema => Path.Combine(Work, "sample-schema.json");
    public void Dispose() => Directory.Delete(_root, recursive: true);

    public MapsetNameTests()
    {
        Directory.CreateDirectory(Mapset);
        File.WriteAllText(Path.Combine(Mapset, Normal), """
            osu file format v14

            [General]
            AudioFilename: audio.mp3
            SampleSet: Drum
            Mode: 0

            [Metadata]
            Title:T
            Artist:A
            Creator:c
            Version:Normal

            [Difficulty]
            HPDrainRate:5
            CircleSize:4
            OverallDifficulty:8
            ApproachRate:9
            SliderMultiplier:1.4
            SliderTickRate:1

            [Events]

            [TimingPoints]
            0,500,4,3,0,100,1,0

            [HitObjects]
            256,192,1000,1,0,0:0:0:0:
            256,192,2000,1,0,0:0:0:0:
            """.ReplaceLineEndings("\r\n"));
    }

    private ApplyPlan Plan()
    {
        string sample = Path.Combine(_root, "kick.wav");
        float[] x = [.. Enumerable.Range(0, 4410).Select(i => (float)(0.7 * Math.Cos(i * 0.01) * Math.Exp(-i / 800.0)))];
        AudioFile.WriteWav(sample, new AudioBuffer(44100, [x, x]));
        return MapsetApply.Plan([new("kick", OsuSampleSet.Drum, OsuHitsound.Normal, sample, [1000])], new ApplyOptions { MapsetFolder = Mapset, Difficulties = [Normal], WorkFolder = Work });
    }

    private Dictionary<string, string> Files() => Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Where(f => !f.StartsWith(Work, StringComparison.Ordinal)).ToDictionary(f => f, f => Convert.ToHexString(File.ReadAllBytes(f)));

    /// <summary>Puts a name into a list of the backup's.</summary>
    private static void Add(string backup, string list, string name)
    {
        string file = Path.Combine(backup, "manifest.json");
        var json = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        if (list == "known") json[list]![name] = "00"; else json[list]!.AsArray().Add(name);
        File.WriteAllText(file, json.ToJsonString());
    }

    [Theory]
    [InlineData("soft-hitclap2.wav", true), InlineData("A - T (c) [It's 100% .. done].osu", true), InlineData("..wav", true)]
    [InlineData("", false), InlineData(".", false), InlineData("..", false), InlineData("a/b.wav", false), InlineData(@"..\b.wav", false), InlineData(@"C:\b.wav", false)]
    [InlineData("C:b.wav", false), InlineData("b.wav:stream.wav", false), InlineData("a\nb.wav", false), InlineData("start.bat", false), InlineData("no kind", false)]
    public void Only_a_plain_name_of_a_difficulty_or_a_sound_is_one_of_a_mapsets(string name, bool ours) => Assert.Equal(ours, MapsetName.IsOurs(name));

    [Theory]
    [InlineData("created", "../../kick.wav"), InlineData("created", @"..\..\kick.wav"), InlineData("replaced", "../../kick.wav"), InlineData("removed", "start.bat")]
    [InlineData("made", "../../kick.wav"), InlineData("ours", "../../kick.wav"), InlineData("known", "../../kick.wav")]
    public void A_backup_that_names_other_files_is_not_restored_and_nothing_changes(string list, string name)
    {
        string backup = MapsetApply.Write(Plan()).BackupFolder;
        Directory.CreateDirectory(Path.Combine(backup, "files"));
        File.WriteAllText(Path.Combine(backup, "files", "start.bat"), "not from a mapset");
        Add(backup, list, name);
        var before = Files();
        var e = Assert.Throws<InvalidDataException>(() => MapsetApply.Restore(backup));
        Assert.Contains(name, e.Message);
        Assert.Equal(before, Files());
        Assert.Empty(MapsetApply.Backups(Work, out var unreadable));
        Assert.Equal([backup], unreadable);
    }

    [Fact]
    public void A_backup_with_a_copy_missing_is_not_restored_halfway()
    {
        string backup = MapsetApply.Write(Plan()).BackupFolder;
        File.Delete(Path.Combine(backup, "files", Normal));
        var before = Files();
        Assert.Contains(Normal, Assert.Throws<FileNotFoundException>(() => MapsetApply.Restore(backup)).Message);
        Assert.Equal(before, Files());
    }

    [Theory, InlineData("../../../../drum-hitnormal7"), InlineData(@"..\..\..\..\drum-hitnormal7"), InlineData("C:/drum-hitnormal7")]
    public void A_sample_list_entry_with_a_folder_in_its_name_writes_nothing_there(string name)
    {
        MapsetApply.Write(Plan());
        var json = JsonNode.Parse(File.ReadAllText(Schema))!.AsObject();
        string own = json.Select(entry => entry.Key).First();
        json[name] = json[own]!.DeepClone();
        File.WriteAllText(Schema, json.ToJsonString());
        Assert.DoesNotContain(name, SchemaFile.Read(Schema).Keys);
        Assert.Contains(own, SchemaFile.Read(Schema).Keys);
        var before = Files();
        var plan = Plan();
        Assert.Equal(before, Files());
        Assert.All(plan.Files, f => Assert.True(MapsetName.IsOurs(f.Name)));
        // Nor would the one that writes them.
        var schema = new SampleSchema { [name] = [new SampleGeneratingArgs(Path.Combine(_root, "kick.wav"))] };
        Assert.Throws<InvalidDataException>(() => SampleWriter.WriteSchema(schema, Path.Combine(Work, "a", "b"), new SampleGeneratingArgsComparer(), []));
    }

    [Fact]
    public void A_write_that_cannot_back_up_leaves_no_backup_without_a_list()
    {
        var plan = Plan();
        // Another program has it open: it cannot be read.
        using (new FileStream(Path.Combine(Mapset, Normal), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.ThrowsAny<IOException>(() => MapsetApply.Write(plan));
        Assert.Empty(MapsetApply.Backups(Work, out var unreadable));
        Assert.Empty(unreadable);
        MapsetApply.Write(plan);
        Assert.Single(MapsetApply.Backups(Work));
    }

    [Fact]
    public void The_lists_are_replaced_whole()
    {
        string backup = MapsetApply.Write(Plan()).BackupFolder;
        Assert.True(HSAssist.Core.IO.AtomicFile.Version(Path.Combine(backup, "manifest.json")) >= 2);       // before and after the files are copied
        Assert.True(HSAssist.Core.IO.AtomicFile.Version(Schema) >= 1);
        Assert.Empty(Directory.GetFiles(Work, "*.tmp", SearchOption.AllDirectories));
    }
}
