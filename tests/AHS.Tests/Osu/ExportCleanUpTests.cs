using System.Text.Json.Nodes;
using AHS.Core.Audio;
using AHS.Core.IO;
using AHS.Osu;

namespace AHS.Tests.Osu;

/// <summary>What exports may take away again: only what the app made itself, only when nothing plays it, and nothing when in doubt.</summary>
public sealed class ExportCleanUpTests : IDisposable
{
    private const string Normal = "A - T (c) [Normal].osu", Other = "A - T (c) [Other].osu";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ahs-clean-" + Guid.NewGuid().ToString("N"));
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
    public void Dispose()
    {
        foreach (string file in Directory.GetFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    /// <summary>A dry run whose two sounds are new ones, so it gets other numbers than the export before it.</summary>
    private ApplyPlan Plan(int round, string? mapset = null, Func<OsuLayer[], OsuLayer[]>? some = null)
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
        return MapsetApply.Plan(some?.Invoke(layers) ?? layers, new ApplyOptions { MapsetFolder = mapset ?? Mapset, Difficulties = [Normal], WorkFolder = Work });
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

    // ---- Exports that did not finish --------------------------------------------------------------

    private string Schema => Path.Combine(Work, "sample-schema.json");
    private static Dictionary<string, string> All(string folder) => Directory.GetFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(folder, f), f => Convert.ToHexString(File.ReadAllBytes(f)));

    [Fact]
    public void A_write_that_fails_puts_everything_back()
    {
        for (int round = 0; round < 3; round++) Export(round);
        var backups = Folders();
        var plan = Plan(3);
        Assert.NotEmpty(Old(plan));
        string blocked = plan.Files.Last(f => f.Kind == "sample").Name;
        File.WriteAllText(In(blocked), "in use");
        var before = All(Mapset);
        string numbers = File.ReadAllText(Schema);
        using (File.Open(In(blocked), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.StartsWith($"{blocked} can't be changed. ", Assert.Throws<IOException>(() => MapsetApply.Write(plan)).Message);
        Assert.Equal(before, All(Mapset));
        Assert.Equal(numbers, File.ReadAllText(Schema));
        Assert.Equal(backups, Folders());
        Assert.Equal(3, Directory.GetDirectories(Path.Combine(Work, "backups")).Length);
        Assert.True(Directory.Exists(Path.Combine(Work, "staging")));
        // The app still knows its own files: the next export takes away what this one would have.
        Assert.Equal(Old(plan), Old(Plan(3)));
        for (int round = 4; round < 8; round++) { Export(round); MapsetApply.CleanUp(Work, Mapset, []); }
        Assert.Contains(backups[0], Folders());
        Assert.Equal("in use", File.ReadAllText(Folders().Select(f => Path.Combine(f, "files", blocked)).First(File.Exists)));
    }

    /// <summary>Wherever it stops: at a difficulty, or when all files are written and only the numbers are left.</summary>
    [Theory]
    [InlineData("difficulty")]
    [InlineData("numbers")]
    public void A_write_that_meets_a_read_only_file_puts_everything_back(string at)
    {
        Export(0);
        var plan = Plan(1);
        string file = at == "numbers" ? Schema : In(plan.Files.Last(f => f.Kind == at).Name);
        var (before, work, backups) = (All(Mapset), File.ReadAllText(Schema), Folders());
        File.SetAttributes(file, FileAttributes.ReadOnly);
        try { Assert.True(Record.Exception(() => MapsetApply.Write(plan)) is IOException or UnauthorizedAccessException); }
        finally { File.SetAttributes(file, FileAttributes.Normal); }
        Assert.Equal(before, All(Mapset));
        Assert.Equal(work, File.ReadAllText(Schema));
        Assert.Equal(backups, Folders());
        Assert.Single(Directory.GetDirectories(Path.Combine(Work, "backups")));
        Assert.Equal(Old(plan), Old(Plan(1)));
    }

    [Fact]
    public void What_a_failed_write_could_not_put_back_a_restore_does()
    {
        Export(0);
        var plan = Plan(1);
        var before = All(Mapset);
        string numbers = File.ReadAllText(Schema);
        string stuck = In(plan.Files.First(f => f.Kind == "sample").Name), last = In(Old(plan)[^1]);
        // Written already, and then it cannot be deleted again; and the last file is in use.
        FileStream? held = null;
        var seen = new SeenProgress(now =>
        {
            if (now is not { Stage: ExportStage.Writing, Left: 1 } || held is not null) return;
            File.SetAttributes(stuck, FileAttributes.ReadOnly);
            held = File.Open(last, FileMode.Open, FileAccess.Read, FileShare.Read);
        });
        var error = Assert.ThrowsAny<IOException>(() => MapsetApply.Write(plan, seen.Progress));
        held!.Dispose();
        Assert.EndsWith("Restore the newest backup to undo it.", error.Message);
        File.SetAttributes(stuck, FileAttributes.Normal);
        var (folder, list) = MapsetApply.Backups(Work)[0];
        Assert.False(list.Complete);
        // Only the file that is stuck there is another than before.
        Assert.Equal([Path.GetFileName(stuck)], All(Mapset).Keys.Except(before.Keys));
        Assert.Equal(numbers, File.ReadAllText(Schema));
        MapsetApply.Restore(folder);
        Assert.Equal(before, All(Mapset));
        Assert.Equal(numbers, File.ReadAllText(Schema));
    }

    /// <summary>
    /// Versions up to 0.2.3 left the mapset half written when a file was in use, with a list of all they meant to do: the files that were
    /// not reached are what they were before, those that were are the app's.
    /// </summary>
    [Theory]
    [InlineData("removed")]
    [InlineData("replaced")]
    public void An_unfinished_backup_of_an_earlier_version_is_not_read_as_finished(string how)
    {
        var first = Export(0).Export.SampleFiles;
        var second = Plan(1);
        var made = second.Export.SampleFiles;
        Assert.Empty(first.Intersect(made));
        string numbers = File.ReadAllText(Schema);
        string folder = MapsetApply.Write(second).BackupFolder, manifest = Path.Combine(folder, "manifest.json");
        // It stopped between its two samples: one is written and one is not, one old one is gone and one is not. The numbers came last.
        File.WriteAllText(Schema, numbers);
        File.Delete(In(made[1]));
        File.Copy(Path.Combine(folder, "files", first[1]), In(first[1]));
        var json = JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
        json["complete"] = false;
        json.Remove("schema");
        File.Delete(Path.Combine(folder, "sample-schema.json"));
        if (how == "replaced")
        {
            var removed = json["removed"]!.AsArray();
            removed.Remove(removed.Single(n => (string?)n == first[1]));
            json["replaced"]!.AsArray().Add(first[1]);
            json["made"]!.AsArray().Add(first[1]);
            json["known"]!.AsObject()[first[1]] = new string('0', 64);
        }
        File.WriteAllText(manifest, json.ToJsonString());

        var ledger = ExportLedger.Of(Work, Mapset);
        Assert.Equal(new[] { made[0], first[1] }.Order(), ledger.Made.Order());
        Assert.All(ledger.Made, n => Assert.True(ledger.IsOurs(Mapset, n)));
        Assert.Contains(made[0], Old(Plan(2)));
        // A file that comes under a name it never got to is the user's.
        File.WriteAllText(In(made[1]), "the user's");
        var third = Export(3);
        Assert.Equal([.. third.Export.SampleFiles, made[1]], Samples());
        MapsetApply.CleanUp(Work, Mapset, []);
        Assert.Contains(folder, Folders());
    }

    [Fact]
    public void A_mapset_with_only_an_unfinished_backup_does_not_start_from_anothers_numbers()
    {
        Export(0);
        string another = Path.Combine(_root, "Songs", "2 Another");
        Directory.CreateDirectory(another);
        // Its map plays number 2, a sound of its own. In the first mapset that is the number of the second sound.
        File.WriteAllText(Path.Combine(another, Normal), Map("Normal", "0,500,4,3,2,100,1,0"));
        var fresh = Plan(0, another, layers => layers[1..]).Export.SampleFiles;
        var written = MapsetApply.Write(Plan(0, another, layers => layers[1..]));
        MapsetApply.Restore(written.BackupFolder);
        string manifest = Path.Combine(written.BackupFolder, "manifest.json");
        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("\"complete\": true", "\"complete\": false").Replace("\"restored\": true", "\"restored\": false"));
        Export(0);                                  // the numbers in the osu folder are the first mapset's
        foreach (string aside in Directory.GetFiles(Path.Combine(Work, "mapsets"), "sample-schema.json", SearchOption.AllDirectories)) File.Delete(aside);
        Assert.Equal(fresh, Plan(0, another, layers => layers[1..]).Export.SampleFiles);
    }

    [Fact]
    public void A_restore_puts_the_numbers_back_too()
    {
        Export(0);
        string first = File.ReadAllText(Schema);
        Export(1);
        Assert.NotEqual(first, File.ReadAllText(Schema));
        MapsetApply.Restore(Folders()[1]);
        Assert.Equal(first, File.ReadAllText(Schema));
        MapsetApply.Restore(Folders()[0]);
        Assert.False(File.Exists(Schema));                       // there were none before the first
        // The numbers in a backup are no file of the user's: they keep none.
        for (int round = 2; round < 6; round++) Export(round);
        Assert.Equal(3, MapsetApply.CleanUp(Work, Mapset, []).Backups);
    }

    [Fact]
    public void A_restore_of_one_mapset_leaves_anothers_numbers_alone()
    {
        Export(0);
        string first = File.ReadAllText(Schema);
        Export(1);
        string another = Path.Combine(_root, "Songs", "2 Another");
        Directory.CreateDirectory(another);
        File.WriteAllText(Path.Combine(another, Normal), Map("Normal"));
        MapsetApply.Write(Plan(2, another));
        string others = File.ReadAllText(Schema), aside = PerMapset.PathOf(Work, Mapset, "sample-schema.json");
        Assert.NotEqual(first, File.ReadAllText(aside));
        MapsetApply.Restore(Folders()[1]);
        Assert.Equal(first, File.ReadAllText(aside));
        Assert.Equal(others, File.ReadAllText(Schema));
    }

    [Fact]
    public void Halves_that_a_crash_left_in_the_mapset_go()
    {
        string half = In($"drum-hitnormal.wav.{Guid.NewGuid():N}.tmp"), own = In("notes.tmp"), alike = In($"notes.txt.{Guid.NewGuid():N}.tmp");
        foreach (string file in new[] { half, own, alike }) File.WriteAllText(file, "x");
        Export(0);
        Assert.Equal((false, true, true), (File.Exists(half), File.Exists(own), File.Exists(alike)));
    }

    [Fact]
    public void Rendered_sounds_nobody_asks_for_go_and_the_rest_stays()
    {
        string folder = Path.Combine(Work, SampleBouncer.Folder), notes = Path.Combine(folder, "notes");
        Directory.CreateDirectory(notes); Directory.CreateDirectory(Path.Combine(folder, "tmp"));
        string File_(string path) { File.WriteAllText(path, "x"); File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-1)); return path; }
        string used = File_(Path.Combine(folder, "a.wav")), old = File_(Path.Combine(folder, "b.wav")), note = File_(Path.Combine(notes, "c.wav")), oldNote = File_(Path.Combine(notes, "d.wav"));
        string same = File_(Path.Combine(notes, "e.wav.same")), oldSame = File_(Path.Combine(notes, "f.wav.same")), mark = File_(used + ".broken"), oldMark = File_(old + ".broken"), answer = File_(Path.Combine(folder, "bus-1.txt")), temp = File_(Path.Combine(folder, "tmp", "g.wav"));
        string packed = File_(Path.Combine(folder, "i.wav.flac")), oldPacked = File_(Path.Combine(folder, "j.wav.flac")), other = File_(Path.Combine(folder, "k.flac"));
        string half = File_(Path.Combine(folder, "l.wav.flac.1.tmp")), oldHalf = File_(Path.Combine(folder, "m.wav.flac.2.tmp")); File.SetLastWriteTimeUtc(oldHalf, DateTime.UtcNow.AddDays(-2));
        string fresh = Path.Combine(folder, "h.wav"); File.WriteAllText(fresh, "x");
        var asked = RenderCache.AskedBy(() => { RenderCache.Ask(used); RenderCache.Ask(note); RenderCache.Ask(Path.Combine(notes, "e.wav")); RenderCache.Ask(Path.Combine(folder, "i.wav")); });
        Assert.Equal((3, 4L), RenderCache.RemoveUnused(folder, asked, DateTime.UtcNow.AddMinutes(-1)));
        Assert.All(new[] { used, note, same, mark, answer, temp, fresh, packed, other, half }, f => Assert.True(File.Exists(f), f));
        Assert.All(new[] { old, oldNote, oldSame, oldMark, oldPacked, oldHalf }, f => Assert.False(File.Exists(f), f));
    }

    // ---- Read-only samples ------------------------------------------------------------------------

    private static OsuLayer[] ReadOnly(OsuLayer[] layers) { foreach (var l in layers) File.SetAttributes(l.SamplePath, FileAttributes.ReadOnly); return layers; }
    private static List<string> ReadOnlyIn(string folder) => [.. Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Where(f => new FileInfo(f).IsReadOnly)];

    /// <summary>The user's sample files are read-only (from a CD, a synced folder): the copies of them are the app's, and are not.</summary>
    [Fact]
    public void Read_only_samples_are_exported_replaced_and_restored_like_others()
    {
        var before = All(Mapset);
        var first = Plan(0, some: ReadOnly);
        Assert.Empty(ReadOnlyIn(first.StagingFolder));
        var written = MapsetApply.Write(first);
        Assert.Empty(ReadOnlyIn(Mapset));
        Assert.Equal(2, ReadOnlyIn(Path.Combine(_root, "samples")).Count);          // the user's own stay as they are
        MapsetApply.CleanUp(Work, Mapset, []);
        Assert.False(Directory.Exists(Path.Combine(Work, "staging")));
        var second = Plan(1, some: ReadOnly);
        Assert.Equal(first.Export.SampleFiles.Order(), Old(second));
        MapsetApply.Restore(MapsetApply.Write(second).BackupFolder);
        MapsetApply.Restore(written.BackupFolder);
        Assert.Equal(before, All(Mapset));
    }

    [Fact]
    public void A_write_of_read_only_samples_that_fails_puts_everything_back()
    {
        Export(0);
        var before = All(Mapset);
        var plan = Plan(1, some: ReadOnly);
        using (File.Open(In(Old(plan)[^1]), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.StartsWith(Old(plan)[^1], Assert.Throws<IOException>(() => MapsetApply.Write(plan)).Message);
        Assert.Equal(before, All(Mapset));
        // The file that is in use is one a sample replaces: no half copy of it stays either.
        string name = plan.Files.First(f => f.Kind == "sample").Name;
        File.WriteAllText(In(name), "in use");
        before = All(Mapset);
        using (File.Open(In(name), FileMode.Open, FileAccess.Read, FileShare.Read)) Assert.Throws<IOException>(() => MapsetApply.Write(plan));
        Assert.Equal(before, All(Mapset));
    }

    /// <summary>Versions up to 0.2.3 left the read-only mark on their copies, in the mapset and in the staging folder.</summary>
    [Fact]
    public void Read_only_copies_an_earlier_version_left_are_no_obstacle()
    {
        var before = All(Mapset);
        void Mark(ApplyPlan plan)
        {
            foreach (string name in plan.Export.SampleFiles) File.SetAttributes(In(name), FileAttributes.ReadOnly);
            foreach (string file in Directory.GetFiles(plan.StagingFolder, "*.wav", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.ReadOnly);
        }
        var first = Export(0);
        Mark(first);
        var second = Export(1);
        Assert.Equal([.. second.Export.SampleFiles], Samples());
        Mark(second);
        MapsetApply.CleanUp(Work, Mapset, []);
        Assert.False(Directory.Exists(Path.Combine(Work, "staging")));
        foreach (string folder in Folders().AsEnumerable().Reverse()) MapsetApply.Restore(folder);
        Assert.Equal(before, All(Mapset));
    }

    [Fact]
    public void A_read_only_sample_of_the_users_is_not_replaced()
    {
        var plan = Plan(0);
        string own = In(plan.Export.SampleFiles[0]);
        File.WriteAllText(own, "the user's");
        File.SetAttributes(own, FileAttributes.ReadOnly);
        var before = All(Mapset);
        Assert.Throws<IOException>(() => MapsetApply.Write(plan));
        Assert.Equal(before, All(Mapset));
        Assert.Equal([own], ReadOnlyIn(Mapset));
    }

    // ---- Long names, and two mapsets --------------------------------------------------------------

    /// <summary>A file's name has 255 characters at most, and the copy that becomes the file needs a name too.</summary>
    [Theory]
    [InlineData(218)]
    [InlineData(219)]
    [InlineData(255)]
    public void A_difficulty_with_a_long_name_is_written_and_restored(int length)
    {
        string name = $"A - T (c) [{new string('x', length - 16)}].osu";
        Assert.Equal(length, name.Length);
        File.Move(In(Normal), In(name));
        string wav = Path.Combine(_root, "s.wav");
        AudioFile.WriteWav(wav, new AudioBuffer(44100, [new float[4410], new float[4410]]));
        var before = All(Mapset);
        ApplyPlan Plan() => MapsetApply.Plan([new("kick", OsuSampleSet.Soft, OsuHitsound.Clap, wav, [1000])], new ApplyOptions { MapsetFolder = Mapset, Difficulties = [name], WorkFolder = Work });
        var written = MapsetApply.Write(Plan());
        Assert.NotEqual(before[name], All(Mapset)[name]);
        MapsetApply.Restore(written.BackupFolder);
        Assert.Equal(before, All(Mapset));
        // A half that a crash left of it goes with the next write.
        string half = "";
        AtomicFile.Write(In(name), temp => { half = temp; File.Copy(In(name), temp); });
        File.WriteAllText(half, "x");
        MapsetApply.Write(Plan());
        Assert.False(File.Exists(half));
    }

    /// <summary>The app is ended in an export to another mapset, when its numbers are in the osu folder and its list is not finished yet.</summary>
    [Fact]
    public void An_export_to_another_mapset_that_is_cut_off_leaves_this_ones_numbers()
    {
        Export(0);
        string mine = File.ReadAllText(Schema);
        string[] others = [.. new[] { "2 Another", "3 Third" }.Select(n => Path.Combine(_root, "Songs", n))];
        foreach (string folder in others) { Directory.CreateDirectory(folder); File.WriteAllText(Path.Combine(folder, Normal), Map("Normal")); }
        void Cut(string folder) { string list = Path.Combine(folder, "manifest.json"); File.WriteAllText(list, File.ReadAllText(list).Replace("\"complete\": true", "\"complete\": false")); }

        string cut = MapsetApply.Write(Plan(5, others[0])).BackupFolder;
        Cut(cut);
        Assert.NotEqual(mine, File.ReadAllText(Schema));
        Assert.Equal(mine, File.ReadAllText(MapsetApply.SchemaFor(Work, Mapset)!));
        // Nor does a third mapset's export after that, cut off or not, or a restore of the one that was cut off, change them.
        string third = MapsetApply.Write(Plan(6, others[1])).BackupFolder;
        Assert.Equal(mine, File.ReadAllText(MapsetApply.SchemaFor(Work, Mapset)!));
        Cut(third);
        Assert.Equal(mine, File.ReadAllText(MapsetApply.SchemaFor(Work, Mapset)!));
        MapsetApply.Restore(cut);
        Assert.Equal(mine, File.ReadAllText(MapsetApply.SchemaFor(Work, Mapset)!));
        // The next export here goes on from them, and then they are in the osu folder again.
        Export(1);
        Assert.Equal(File.ReadAllText(Schema), File.ReadAllText(MapsetApply.SchemaFor(Work, Mapset)!));
    }

    // ---- Whose numbers count (the rule is written down at MapsetApply.SchemaFor) --------------------

    /// <summary>The numbers a mapset has, as text ("none": it has none).</summary>
    private string Numbers(string mapset) => MapsetApply.SchemaFor(Work, mapset) is { } file ? File.ReadAllText(file) : "none";
    private string Another(string name, string line = "0,500,4,3,0,100,1,0")
    {
        string folder = Path.Combine(_root, "Songs", name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, Normal), Map("Normal", line));
        return folder;
    }
    private static void SetComplete(string backup, bool complete)
    {
        string list = Path.Combine(backup, "manifest.json");
        var json = JsonNode.Parse(File.ReadAllText(list))!.AsObject();
        json["complete"] = complete;
        File.WriteAllText(list, json.ToJsonString(new() { WriteIndented = true }));
    }

    /// <summary>What can happen to a mapset, in the rule's words, and what numbers each one has to have then.</summary>
    private sealed class Rule(ExportCleanUpTests t, params string[] mapsets)
    {
        private readonly Dictionary<string, string> _has = mapsets.ToDictionary(m => m, _ => "none");
        private readonly Dictionary<string, List<(string Backup, string Before)>> _undo = mapsets.ToDictionary(m => m, _ => new List<(string, string)>());
        private readonly List<string> _done = [];
        private int _round;

        /// <param name="what">export; cut: ended before the numbers were written; late: ended after that; undo: the last write that still can be; first: the first one.</param>
        /// <returns>Whether there was anything to undo.</returns>
        public bool Do(string what, int at)
        {
            string mapset = mapsets[at], shared = t.Schema, aside = PerMapset.PathOf(t.Work, mapset, "sample-schema.json");
            _done.Add($"{what} {at + 1}");
            string[] can = [_has[mapset]];
            if (what is "undo" or "first")
            {
                if (_undo[mapset].Count == 0) return false;
                var one = _undo[mapset][what == "undo" ? ^1 : 0];
                _undo[mapset].Remove(one);
                MapsetApply.Restore(one.Backup);
                can = [one.Before];
            }
            else
            {
                string? Text(string file) => File.Exists(file) ? File.ReadAllText(file) : null;
                void Put(string file, string? text) { if (text is null) { if (File.Exists(file)) File.Delete(file); } else { Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllText(file, text); } }
                var plan = t.Plan(_round++, mapset);
                string made = File.ReadAllText(Path.Combine(plan.StagingFolder, "sample-schema.json"));
                // As they are while the mapset's files are written, before any numbers are.
                string? sharedWas = null, asideWas = null;
                var seen = new SeenProgress(_ => (sharedWas, asideWas) = (Text(shared), Text(aside)));
                string backup = MapsetApply.Write(plan, seen.Progress).BackupFolder;
                _undo[mapset].Add((backup, _has[mapset]));
                if (what == "export") can = [made];
                else
                {
                    // Back to where it was then: the list not finished, the mapset's own numbers still aside, and the new ones there or not.
                    SetComplete(backup, false);
                    Put(aside, asideWas);
                    if (what == "cut") Put(shared, sharedWas); else can = [_has[mapset], made];
                }
            }
            string now = t.Numbers(mapset);
            Assert.True(can.Contains(now), $"{string.Join(", ", _done)}: mapset {at + 1} has other numbers: {Whose(now)}");
            _has[mapset] = now;
            foreach (string other in mapsets.Where(m => m != mapset))
                Assert.True(_has[other] == t.Numbers(other), $"{string.Join(", ", _done)}: mapset {Array.IndexOf(mapsets, other) + 1} has other numbers: {Whose(t.Numbers(other))}");
            return true;
        }

        private string Whose(string numbers) => numbers == "none" ? "none" : _has.FirstOrDefault(h => h.Value == numbers).Key is { } mapset ? $"those of {Path.GetFileName(mapset)}" : numbers;
    }

    private static readonly string[] Events = ["export", "cut", "late", "undo", "first"];

    /// <summary>Every two things that can happen to one of two mapsets one after the other, and then an export to the one and to the other.</summary>
    [Theory]
    [InlineData("export")]
    [InlineData("cut")]
    [InlineData("late")]
    public void Each_mapset_has_its_own_numbers_whatever_happens_to_the_other(string first)
    {
        string another = Another("2 Another"), project = Path.Combine(_root, "project");
        foreach (string second in Events)
            foreach (int at in new[] { 0, 1 })
            {
                var rule = new Rule(this, Mapset, another);
                rule.Do(first, 0);
                if (rule.Do(second, at)) { rule.Do("export", 1 - at); rule.Do("first", at); rule.Do("export", at); rule.Do("late", 1 - at); }
                Directory.Delete(project, recursive: true);
                foreach (string file in new[] { Mapset, another }.SelectMany(m => Directory.GetFiles(m, "*.wav"))) File.Delete(file);
            }
    }

    /// <summary>Long ones with three mapsets, always the same ones.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Each_mapset_has_its_own_numbers_after_a_long_time_too(int seed)
    {
        var random = new Random(seed);
        var rule = new Rule(this, Mapset, Another("2 Another"), Another("3 Third"));
        for (int i = 0; i < 40; i++) rule.Do(Events[random.Next(Events.Length)], random.Next(3));
    }

    /// <summary>The mapset's map plays number 2, a sound of the mapper's own: an export that starts afresh does not take that number, another mapset's list has it.</summary>
    [Theory]
    [InlineData("export mine, export other, undo mine")]
    [InlineData("export mine, undo mine, export other")]
    [InlineData("export mine, late other, undo mine")]
    [InlineData("export other, export mine, undo mine")]
    [InlineData("export other, late mine, undo mine")]
    [InlineData("export mine, export mine, export other, first mine")]
    [InlineData("late other")]
    public void A_sound_of_the_mappers_own_is_not_written_over_by_anothers_numbers(string story)
    {
        string mine = Another("2 Mine", "0,500,4,3,2,100,1,0"), own = Path.Combine(mine, "drum-hitnormal2.wav");
        File.WriteAllText(own, "the mapper's own");
        ApplyPlan Of(string mapset) => mapset == mine ? Plan(0, mine, layers => layers[1..]) : Plan(0);
        var fresh = Of(mine).Export.SampleFiles;
        var backups = new List<string>();
        foreach (string[] step in story.Split(", ").Select(s => s.Split(' ')))
        {
            string mapset = step[1] == "mine" ? mine : Mapset;
            if (step[0] is "undo" or "first") { MapsetApply.Restore(step[0] == "undo" ? backups[^1] : backups[0]); continue; }
            string backup = MapsetApply.Write(Of(mapset)).BackupFolder;
            if (mapset == mine) backups.Add(backup);
            if (step[0] == "late") SetComplete(backup, false);
        }
        var plan = Of(mine);
        Assert.Equal(fresh, plan.Export.SampleFiles);
        MapsetApply.Write(plan);
        Assert.Equal("the mapper's own", File.ReadAllText(own));
    }

    /// <summary>Up to 0.2.2 one file had the numbers of all mapsets: the first one still has them after an export to the second.</summary>
    [Fact]
    public void Numbers_an_earlier_version_kept_for_all_mapsets_together_stay_the_ones_of_each()
    {
        string another = Another("2 Another");
        foreach (string mapset in new[] { Mapset, another })
        {
            string list = Path.Combine(MapsetApply.Write(Plan(0, mapset)).BackupFolder, "manifest.json");
            var json = JsonNode.Parse(File.ReadAllText(list))!.AsObject();
            json.Remove("schema");
            File.WriteAllText(list, json.ToJsonString());
        }
        Directory.Delete(Path.Combine(Work, "mapsets"), recursive: true);
        string all = File.ReadAllText(Schema);
        Assert.Equal((all, all), (Numbers(Mapset), Numbers(another)));
        MapsetApply.Write(Plan(1, another));
        Assert.NotEqual(all, Numbers(another));
        Assert.Equal(all, Numbers(Mapset));
    }
}
