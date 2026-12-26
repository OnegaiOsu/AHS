using System.Text.Json.Nodes;
using HSAssist.Core.Audio;
using HSAssist.Osu;

namespace HSAssist.Tests.Osu;

/// <summary>What exports may take away again: only what the app made itself, only when nothing plays it, and nothing when in doubt.</summary>
public sealed class ExportCleanUpTests : IDisposable
{
    private const string Normal = "A - T (c) [Normal].osu", Other = "A - T (c) [Other].osu";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hsassist-clean-" + Guid.NewGuid().ToString("N"));
    private string Mapset => Path.Combine(_root, "Songs", "1 Made up");
    private string Work => Path.Combine(_root, "project", "osu");
    private string In(string name) => Path.Combine(Mapset, name);

    private static string Map(string version, string line = "0,500,4,3,0,100,1,0", string objects = "", string events = "") => $"""
        osu file format v14

        [General]
        AudioFilename: audio.mp3
        SampleSet: Drum
        Mode: 0

        [Metadata]
        Title:T
        Artist:A
        Creator:c
        Version:{version}

        [Difficulty]
        HPDrainRate:5
        CircleSize:4
        OverallDifficulty:8
        ApproachRate:9
        SliderMultiplier:1.4
        SliderTickRate:1

        [Events]
        {events}

        [TimingPoints]
        {line}

        [HitObjects]
        256,192,1000,1,0,0:0:0:0:
        256,192,2000,1,0,0:0:0:0:
        {objects}
        """.ReplaceLineEndings("\r\n");

    public ExportCleanUpTests() { Directory.CreateDirectory(Mapset); File.WriteAllText(In(Normal), Map("Normal")); }
    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>A dry run whose two sounds are new ones, so it gets other numbers than the export before it.</summary>
    private ApplyPlan Plan(int round)
    {
        string Sample(double hz)
        {
            string file = Path.Combine(_root, "samples", $"{hz}.wav");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var x = Enumerable.Range(0, 4410).Select(i => (float)(0.7 * Math.Cos(2 * Math.PI * hz * i / 44100) * Math.Exp(-i / 800.0))).ToArray();
            AudioFile.WriteWav(file, new AudioBuffer(44100, [x, (float[])x.Clone()]));
            return file;
        }
        OsuLayer[] layers =
        [
            new("kick", OsuSampleSet.Drum, OsuHitsound.Normal, Sample(60 + round), [1000]),
            new("second", OsuSampleSet.Drum, OsuHitsound.Normal, Sample(400 + round), [2000]),
        ];
        return MapsetApply.Plan(layers, new ApplyOptions { MapsetFolder = Mapset, Difficulties = [Normal], WorkFolder = Work });
    }

    private ApplyPlan Export(int round) { var plan = Plan(round); MapsetApply.Write(plan); return plan; }
    private static List<string> Old(ApplyPlan plan) => [.. plan.Files.Where(f => f.Kind == "old sample").Select(f => f.Name)];
    private HashSet<string> Samples() => [.. Directory.GetFiles(Mapset, "*.wav").Select(f => Path.GetFileName(f)!)];
    private List<string> Folders() => [.. MapsetApply.Backups(Work).Select(b => b.Folder).Reverse()];

    [Fact]
    public void Samples_of_earlier_exports_go_once_nothing_plays_them_and_a_restore_brings_them_back()
    {
        File.WriteAllText(In("soft-hitclap9.wav"), "the user's own, and nothing plays it");
        var first = Export(0);
        Assert.Empty(Old(first));
        var second = Plan(1);
        Assert.Equal(first.Export.SampleFiles.Order(), Old(second));
        Assert.All(Old(second), n => Assert.True(File.Exists(In(n))));           // a dry run removes nothing
        var before = Directory.GetFiles(Mapset).ToDictionary(f => f, File.ReadAllBytes);
        var written = MapsetApply.Write(second);
        Assert.Equal([.. second.Export.SampleFiles, "soft-hitclap9.wav"], Samples());
        MapsetApply.Restore(written.BackupFolder);
        Assert.Equal(before.Keys.Order(), Directory.GetFiles(Mapset).Order());
        Assert.All(before, f => Assert.Equal(f.Value, File.ReadAllBytes(f.Key)));
    }

    [Fact]
    public void A_sample_the_user_put_in_its_place_stays_also_when_it_came_after_the_dry_run()
    {
        var names = Export(0).Export.SampleFiles;
        File.WriteAllText(In(names[0]), "the user's");
        var plan = Plan(1);
        Assert.Equal([names[1]], Old(plan));
        File.WriteAllText(In(names[1]), "the user's too");
        MapsetApply.Write(plan);
        Assert.Equal("the user's", File.ReadAllText(In(names[0])));
        Assert.Equal("the user's too", File.ReadAllText(In(names[1])));
    }

    [Fact]
    public void A_file_of_the_users_that_an_export_replaced_is_never_taken_for_the_apps()
    {
        string name = Plan(0).Export.SampleFiles[0];
        File.WriteAllText(In(name), "there before the first export");
        Export(0);
        Assert.DoesNotContain(name, Old(Export(1)));
        Assert.True(File.Exists(In(name)));
        Assert.Equal("there before the first export", File.ReadAllText(Path.Combine(Folders()[0], "files", name)));
    }

    [Theory]
    [InlineData("line")]            // a timing line of another difficulty has its number
    [InlineData("object")]          // an object has it
    [InlineData("file")]            // an object names the file
    [InlineData("storyboard")]      // a storyboard sound in a difficulty
    [InlineData("osb")]             // one in the mapset's storyboard
    [InlineData("variable")]        // one whose name is put together from a variable
    public void A_sample_something_in_the_mapset_plays_stays(string how)
    {
        var names = Export(0).Export.SampleFiles;
        string name = names.First(n => SchemaFile.IndexOf(Path.GetFileNameWithoutExtension(n)) > 1);
        int index = SchemaFile.IndexOf(Path.GetFileNameWithoutExtension(name));
        const string nothing = "0,500,4,3,0,100,1,0";
        if (how is "osb" or "variable")
            File.WriteAllText(In("A - T (c).osb"), how == "osb" ? $"[Events]\r\nSample,500,0,\"{name}\",80\r\n" : $"[Variables]\r\n$drum=drum-hitn\r\n[Events]\r\nSample,500,0,\"{name.Replace("drum-hitn", "$drum")}\",80\r\n");
        else
            File.WriteAllText(In(Other), Map("Other", how == "line" ? $"0,500,4,3,{index},100,1,0" : nothing,
                how == "object" ? $"256,192,3000,1,0,0:0:{index}:0:" : how == "file" ? $"256,192,3000,1,0,0:0:0:70:{name}" : "", how == "storyboard" ? $"Sample,500,0,\"{name}\",80" : ""));
        Assert.DoesNotContain(name, Old(Export(1)));
        Assert.True(File.Exists(In(name)));
    }

    [Fact]
    public void A_sample_without_a_number_stays_while_a_difficulty_asks_for_number_one()
    {
        string name = Export(0).Export.SampleFiles.Single(n => !char.IsDigit(Path.GetFileNameWithoutExtension(n)[^1]));
        File.WriteAllText(In(Other), Map("Other", "0,500,4,3,1,100,1,0"));
        Assert.DoesNotContain(name, Old(Export(1)));
        File.WriteAllText(In(Other), Map("Other"));
        Assert.Contains(Plan(2).Files, f => f.Name == name);        // free again: removed, or used for a new sound
    }

    [Fact]
    public void Exports_from_before_hashes_were_kept_are_left_alone_until_they_are_written_again()
    {
        var names = Export(0).Export.SampleFiles;
        string manifest = Path.Combine(Folders()[0], "manifest.json");
        var json = JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
        foreach (string added in new[] { "known", "made", "ours" }) json.Remove(added);
        File.WriteAllText(manifest, json.ToJsonString());
        Assert.Empty(Old(Plan(1)));
        Export(0);                                   // the same sounds again, now with their hashes
        Assert.Equal(names.Order(), Old(Plan(1)));
    }

    [Fact]
    public void After_a_restore_its_files_are_not_taken_for_the_apps()
    {
        Export(0);
        var second = Export(1);
        MapsetApply.Restore(Folders()[1]);
        Assert.DoesNotContain(Old(Plan(2)), second.Export.SampleFiles.Contains);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData(null)]              // no list at all
    public void With_a_backup_that_cannot_be_read_everything_stays(string? text)
    {
        for (int round = 0; round < 5; round++) Export(round);
        string manifest = Path.Combine(Folders()[1], "manifest.json");
        if (text is null) File.Delete(manifest); else File.WriteAllText(manifest, text);
        Assert.Empty(Old(Plan(5)));
        Export(5);
        Assert.Equal(0, MapsetApply.CleanUp(Work, Mapset, []).Backups);
        Assert.Equal(6, Directory.GetDirectories(Path.Combine(Work, "backups")).Length);
        Assert.Equal(5, Folders().Count);            // the others can still be restored
    }

    [Fact]
    public void The_first_backup_and_the_last_two_stay()
    {
        string untouched = File.ReadAllText(In(Normal));
        for (int round = 0; round < 6; round++)
        {
            Export(round);
            MapsetApply.CleanUp(Work, Mapset, []);
            Assert.Equal(Math.Min(3, round + 1), Folders().Count);
            Assert.False(Directory.Exists(Path.Combine(Work, "staging")));
        }
        Assert.Equal(untouched, File.ReadAllText(Path.Combine(Folders()[0], "files", Normal)));
        Assert.Equal(3, Directory.GetDirectories(Path.Combine(Work, "backups")).Length);
        // Another mapset's backups are its own.
        Assert.Equal(0, MapsetApply.CleanUp(Work, Path.Combine(_root, "Songs", "2 Another"), []).Backups);
    }

    [Fact]
    public void A_backup_with_the_last_copy_of_the_users_file_stays()
    {
        Export(0);
        string name = Plan(1).Export.SampleFiles[0];
        File.WriteAllText(In(name), "the only one there is");
        Export(1);                                   // replaces it: the second backup has the only copy
        string holds = Folders()[1];
        for (int round = 2; round < 6; round++) { Export(round); MapsetApply.CleanUp(Work, Mapset, []); }
        Assert.Contains(holds, Folders());
        Assert.Equal(4, Folders().Count);
        Assert.Equal("the only one there is", File.ReadAllText(Path.Combine(holds, "files", name)));
        // With the same file in a backup that stays anyway, it may go.
        File.WriteAllText(Path.Combine(Folders()[0], "files", "copy.wav"), "the only one there is");
        Assert.Equal(1, MapsetApply.CleanUp(Work, Mapset, []).Backups);
        Assert.DoesNotContain(holds, Folders());
    }

    [Fact]
    public void A_backup_of_a_map_edited_between_two_exports_stays()
    {
        Export(0);
        File.AppendAllText(In(Normal), "256,192,3000,1,0,0:0:0:0:\r\n");
        Export(1);
        string edited = Folders()[1];
        for (int round = 2; round < 5; round++) { Export(round); MapsetApply.CleanUp(Work, Mapset, []); }
        Assert.Contains(edited, Folders());
    }

    [Fact]
    public void A_backup_a_lane_plays_from_stays_and_so_does_one_that_is_in_use()
    {
        for (int round = 0; round < 5; round++) Export(round);
        var all = Folders();
        string played = Directory.GetFiles(Path.Combine(all[1], "files"))[0], busy = Directory.GetFiles(Path.Combine(all[2], "files"))[0];
        using (File.Open(busy, FileMode.Open, FileAccess.Read, FileShare.Read)) Assert.Equal(0, MapsetApply.CleanUp(Work, Mapset, [played]).Backups);
        Assert.Equal(all, Folders());
        Assert.True(File.Exists(busy));
        Assert.Equal(1, MapsetApply.CleanUp(Work, Mapset, [played]).Backups);
        Assert.Equal([all[0], all[1], all[3], all[4]], Folders());
    }

    [Fact]
    public void A_write_that_fails_cleans_up_nothing_and_its_backup_stays()
    {
        for (int round = 0; round < 3; round++) Export(round);
        var before = Folders();
        var plan = Plan(3);
        Assert.NotEmpty(Old(plan));
        string blocked = plan.Files.Last(f => f.Kind == "sample").Name;
        File.WriteAllText(In(blocked), "in use");
        using (File.Open(In(blocked), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.ThrowsAny<IOException>(() => MapsetApply.Write(plan));
        Assert.All(Old(plan), n => Assert.True(File.Exists(In(n))));             // the samples go last
        Assert.True(Directory.Exists(Path.Combine(Work, "staging")));
        Assert.Equal(4, Folders().Count);
        string failed = Folders()[^1];
        Assert.False(MapsetApply.Backups(Work)[0].Manifest.Complete);
        for (int round = 4; round < 8; round++) { Export(round); MapsetApply.CleanUp(Work, Mapset, []); }
        Assert.Contains(failed, Folders());
        Assert.Contains(before[0], Folders());
    }

    [Fact]
    public void Rendered_sounds_nobody_asks_for_go_and_the_rest_stays()
    {
        string folder = Path.Combine(Work, SampleBouncer.Folder), notes = Path.Combine(folder, "notes");
        Directory.CreateDirectory(notes); Directory.CreateDirectory(Path.Combine(folder, "tmp"));
        string File_(string path) { File.WriteAllText(path, "x"); File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-1)); return path; }
        string used = File_(Path.Combine(folder, "a.wav")), old = File_(Path.Combine(folder, "b.wav")), note = File_(Path.Combine(notes, "c.wav")), oldNote = File_(Path.Combine(notes, "d.wav"));
        string same = File_(Path.Combine(notes, "e.wav.same")), oldSame = File_(Path.Combine(notes, "f.wav.same")), answer = File_(Path.Combine(folder, "bus-1.txt")), temp = File_(Path.Combine(folder, "tmp", "g.wav"));
        string packed = File_(Path.Combine(folder, "i.wav.flac")), oldPacked = File_(Path.Combine(folder, "j.wav.flac")), other = File_(Path.Combine(folder, "k.flac"));
        string half = File_(Path.Combine(folder, "l.wav.flac.1.tmp")), oldHalf = File_(Path.Combine(folder, "m.wav.flac.2.tmp")); File.SetLastWriteTimeUtc(oldHalf, DateTime.UtcNow.AddDays(-2));
        string fresh = Path.Combine(folder, "h.wav"); File.WriteAllText(fresh, "x");
        var asked = RenderCache.AskedBy(() => { RenderCache.Ask(used); RenderCache.Ask(note); RenderCache.Ask(Path.Combine(notes, "e.wav")); RenderCache.Ask(Path.Combine(folder, "i.wav")); });
        Assert.Equal((3, 4L), RenderCache.RemoveUnused(folder, asked, DateTime.UtcNow.AddMinutes(-1)));
        Assert.All(new[] { used, note, same, answer, temp, fresh, packed, other, half }, f => Assert.True(File.Exists(f), f));
        Assert.All(new[] { old, oldNote, oldSame, oldPacked, oldHalf }, f => Assert.False(File.Exists(f), f));
    }
}
