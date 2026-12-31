using AHS.Core.Audio;
using AHS.Core.Beats;
using AHS.Core.Drums;
using AHS.Core.Pipeline;
using AHS.Core.Refinement;
using AHS.Core.Separation;
using AHS.Osu;
using AHS.Server;
using AHS.Server.Playback;

namespace AHS.Tests.Server;

/// <summary>Lanes whose samples sit in the mapset they are exported to: however often it is written, they keep their own sound.</summary>
public sealed class KeptSamplesTests : IDisposable
{
    private const int Rate = 44100;
    private const string Difficulty = "A - T (c) [Normal].osu";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ahs-kept-" + Guid.NewGuid().ToString("N"));
    private readonly PluginService _plugins = new();
    private string Mapset => Path.Combine(_root, "Songs", "1 Made up");
    private string Project => Path.Combine(_root, "project");
    private string In(string name) => Path.Combine(Mapset, name);

    public KeptSamplesTests()
    {
        Directory.CreateDirectory(Mapset);
        Directory.CreateDirectory(Project);
        File.WriteAllText(In(Difficulty), """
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
            0,500,4,3,1,100,1,0

            [HitObjects]
            256,192,1000,1,0,0:0:0:0:
            256,192,2000,1,0,0:0:0:0:
            256,192,3000,1,0,0:0:0:0:

            """.ReplaceLineEndings("\r\n"));
    }

    public void Dispose() { _plugins.Dispose(); Directory.Delete(_root, recursive: true); }

    private static AudioBuffer Burst(double hz, double peak)
    {
        var x = Enumerable.Range(0, Rate / 5).Select(i => (float)(peak * Math.Cos(2 * Math.PI * hz * i / Rate) * Math.Exp(-i * 12.0 / Rate))).ToArray();
        return new AudioBuffer(Rate, [x, (float[])x.Clone()]);
    }

    private static readonly AudioBuffer Kick = Burst(100, 0.8), Snare = Burst(1000, 0.4);

    /// <summary>The project as its file has it (or a new one): its two lanes, and the kick and snare hits.</summary>
    private ProjectSession Open(string? folder = null, RefineFile? made = null)
    {
        folder ??= Project;
        var silence = new AudioBuffer(Rate, [new float[Rate * 16], new float[Rate * 16]]);
        var grid = new BeatGrid(Enumerable.Range(0, 33).Select(i => i * 0.5).ToList(), 4, [new TempoSegment(0, 32, 0.5, true, 0)], 16);
        var result = new DrumPipelineResult
        {
            Mix = silence, Beats = null!, MemberDrumStems = new Dictionary<string, AudioBuffer>(), DrumStem = silence,
            Kit = new StemSet([new("kick", silence)]), Alignment = new GridAlignment(grid, 0, 0, "test"),
            TranscribedHits = [], Timings = [],
        };
        return ProjectSession.FromResult(Path.Combine(_root, "song.wav"), folder, result, made ?? RefineFile.Load(Path.Combine(folder, "refine.json")), new StemCache(Path.Combine(_root, "stems")));
    }

    private ProjectSession Made(string kick, string snare, SampleFormat? format = null)
    {
        SoundFiles.Write(In(kick), SoundFiles.Sixteen, Kick);
        SoundFiles.Write(In(snare), SoundFiles.Sixteen, Snare);
        var refine = new RefineFile { InstrumentLanes = [new() { Id = "kick", Type = "kick" }, new() { Id = "snare", Type = "snare" }], PlacedOnly = true, AudioHash = "test" };
        refine.LaneSamples["kick"] = [In(kick)];
        refine.LaneSamples["snare"] = [In(snare)];
        var p = Open(made: refine);
        p.AddHits("kick", [1, 3]);
        p.AddHits("snare", [2]);
        OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p) with { MapsetFolder = Mapset, Difficulties = [Difficulty], Format = format ?? SampleFormat.Default });
        return p;
    }

    private ApplyPlan DryRun(ProjectSession p) => OsuEndpoints.DryRun(p, _plugins).Plan;

    private ApplyPlan Export(ProjectSession p)
    {
        var plan = DryRun(p);
        OsuEndpoints.Write(p);
        return plan;
    }

    [Fact]
    public void A_dry_run_that_has_nowhere_to_go_says_so_before_it_renders_anything()
    {
        var p = Made("kick.wav", "snare.wav");
        OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p) with { BaseDifficulty = Difficulty });
        string Says()
        {
            string said = Assert.Throws<InvalidOperationException>(() => DryRun(p)).Message;
            Assert.False(Directory.Exists(Path.Combine(OsuEndpoints.WorkFolder(p), SampleBouncer.Folder)));
            return said;
        }
        // Renamed in osu!: it is not ticked any more, and the new one is not either.
        File.Move(In(Difficulty), In("A - T (c) [Hard].osu"));
        Assert.Equal((0, null), (OsuEndpoints.SettingsOf(p).Difficulties.Count, OsuEndpoints.SettingsOf(p).BaseDifficulty));
        Assert.Equal("Tick a difficulty first.", Says());
        OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p) with { Difficulties = ["A - T (c) [Hard].osu"] });
        Assert.NotEmpty(DryRun(p).Export.SampleFiles);
        Directory.Delete(OsuEndpoints.WorkFolder(p), recursive: true);

        // A mapset that is away for now keeps its ticks; without any there is none to pick.
        OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p) with { MapsetFolder = Mapset, Difficulties = ["A - T (c) [Hard].osu"] });
        Directory.Move(Mapset, Mapset + " away");
        Assert.Equal(["A - T (c) [Hard].osu"], OsuEndpoints.SettingsOf(p).Difficulties);
        Assert.StartsWith("The mapset is missing", Says());
        Directory.Move(Mapset + " away", Mapset);
        OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p) with { MapsetFolder = null });
        Assert.Equal("Pick a mapset first.", Says());
    }

    [Theory]
    [InlineData("osu/settings.json")]
    [InlineData("chains.json")]
    public void A_clean_up_that_cannot_read_the_project_takes_nothing_it_may_still_use(string file)
    {
        var p = Made("kick.wav", "snare.wav");
        AutomationEndpoints.Change(p, f => { f.Lanes["kick"] = new() { [AHS.Core.Automation.AutomationParameter.Pan] = new([new(0, 0.5)], 0) }; return true; });
        Export(p);
        string bounce = Path.Combine(OsuEndpoints.WorkFolder(p), SampleBouncer.Folder), path = Path.Combine(p.OutDir, file);
        foreach (string f in Directory.GetFiles(bounce)) File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddHours(-1));
        var sounds = Directory.GetFiles(bounce);
        // The same text saved anew, so that no copy of it in the memory is taken.
        File.WriteAllText(path, File.Exists(path) ? File.ReadAllText(path) + " " : "{}");
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var cleaned = OsuEndpoints.CleanUp(p, Mapset);
            Assert.Equal((0, 0), (cleaned.Backups, cleaned.Sounds));
        }
        Assert.Equal(sounds, Directory.GetFiles(bounce));
    }

    [Fact]
    public void After_a_write_the_sounds_the_project_no_longer_uses_go_and_the_next_dry_run_still_has_its_own()
    {
        var p = Made("kick.wav", "snare.wav");
        Pan(0.5);
        Export(p);
        string bounce = Path.Combine(OsuEndpoints.WorkFolder(p), SampleBouncer.Folder);
        var first = Directory.GetFiles(bounce, "*.flac");
        Assert.NotEmpty(first);
        Assert.Equal(0, OsuEndpoints.CleanUp(p, Mapset).Sounds);          // all of them are what it plays
        Assert.False(Directory.Exists(Path.Combine(OsuEndpoints.WorkFolder(p), "staging")));
        Pan(-0.5);
        Export(p);
        foreach (string f in Directory.GetFiles(bounce, "*.flac")) File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddHours(-1));
        var now = Directory.GetFiles(bounce, "*.flac").Except(first).ToList();
        Assert.Equal(first.Length, OsuEndpoints.CleanUp(p, Mapset).Sounds);
        Assert.Equal(now.Order(), Directory.GetFiles(bounce, "*.flac").Order());
        // A new dry run waits to be written: its files stay staged.
        DryRun(p);
        Assert.Equal(new OsuEndpoints.Cleaned(0, 0, 0), OsuEndpoints.CleanUp(p, Mapset));
        Assert.True(Directory.Exists(Path.Combine(OsuEndpoints.WorkFolder(p), "staging")));
        OsuEndpoints.Write(p);

        void Pan(double at) => AutomationEndpoints.Change(p, f =>
        {
            f.Lanes["kick"] = new() { [AHS.Core.Automation.AutomationParameter.Pan] = new([new(0, at)], 0) };
            return true;
        });
    }

    private static byte[] Bytes(AudioBuffer audio, string folder)
    {
        string file = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".wav");
        SoundFiles.Write(file, SoundFiles.Sixteen, audio);
        try { return File.ReadAllBytes(file); } finally { File.Delete(file); }
    }

    private void PlaysItsOwn(ProjectSession p, string lane, AudioBuffer sound) =>
        Assert.Equal(Bytes(sound, _root), File.ReadAllBytes(Assert.Single(p.LaneSamples(lane).Files)));

    /// <summary>What osu! plays on the object at a time: the peak and roughly the pitch of the hitsound file its line and set name (the hitnormal's under a clap, when asked).</summary>
    private (double Db, double Hz) Heard(int ms, bool under = false)
    {
        string[] lines = File.ReadAllLines(In(Difficulty));
        var line = lines.SkipWhile(l => l != "[TimingPoints]").Skip(1).TakeWhile(l => l.Length > 0).Select(l => l.Split(',')).Last(l => double.Parse(l[0]) <= ms + 1);
        string[] hit = lines.SkipWhile(l => l != "[HitObjects]").Skip(1).Select(l => l.Split(',')).First(l => l[0].Length > 0 && int.Parse(l[2]) == ms);
        string[] own = hit[^1].Split(':');
        string Set(string s) => s switch { "1" => "normal", "2" => "soft", _ => "drum" };
        string set = own[0] == "0" ? line[3] : own[0], add = own[1] == "0" ? set : own[1], index = own[2] != "0" ? own[2] : line[4];
        string number = index is "0" or "1" ? "" : index;
        bool clap = !under && (int.Parse(hit[4]) & 8) != 0;
        string name = clap ? $"{Set(add)}-hitclap{number}" : $"{Set(set)}-hitnormal{number}";
        string? file = new[] { ".wav", ".ogg" }.Select(x => In(name + x)).FirstOrDefault(File.Exists);
        Assert.True(file is not null, $"{name} at {ms} ms is not in the mapset");
        var x = AudioFile.Read(file!).Channels[0];
        double volume = double.Parse(line[5]) / 100;
        int turns = x.Take(Rate / 10).Zip(x.Skip(1).Take(Rate / 10)).Count(z => z.First < 0 != z.Second < 0);
        return (20 * Math.Log10(x.Max(Math.Abs) * volume), turns * 5.0);
    }

    private void Hears(int ms, double db, double hz, bool under = false)
    {
        var (d, h) = Heard(ms, under);
        Assert.InRange(d, db - 0.6, db + 0.6);
        Assert.InRange(h, hz * 0.8, hz * 1.2);
    }

    public static TheoryData<string, string, string, double, string> Cases => new()
    {
        { "nothing done to the sounds", "drum-hitnormal.wav", "soft-hitclap.wav", 0, "wav" },
        { "the kick turned down", "drum-hitnormal.wav", "soft-hitclap.wav", -6, "wav" },
        { "each lane under the other's name", "soft-hitclap.wav", "drum-hitnormal.wav", 0, "wav" },
        { "exported as ogg", "drum-hitnormal.wav", "soft-hitclap.wav", 0, "ogg" },
        { "a file of an old preview", "hsa-kick.wav", "soft-hitclap.wav", 0, "wav" },
    };

    [Theory, MemberData(nameof(Cases))]
    public void Three_exports_sound_the_same_and_the_lanes_keep_their_samples(string what, string kick, string snare, double gain, string format)
    {
        _ = what;
        var p = Made(kick, snare, SampleFormat.Default with { Kind = format });
        if (gain != 0) ClipEndpoints.Save(p, "kick", new SampleTrim(0, 0, gain));
        var before = Directory.EnumerateFiles(Mapset).ToDictionary(f => Path.GetFileName(f), File.ReadAllBytes);
        List<string>? names = null;
        for (int i = 1; i <= 3; i++)
        {
            var plan = Export(p);
            Assert.DoesNotContain(plan.Warnings, w => w.Text.Contains("not found"));
            Hears(1000, -1.9 + gain, 100);
            Hears(2000, -8.0, 1000);
            Hears(3000, -1.9 + gain, 100);
            PlaysItsOwn(p, "kick", Kick);
            PlaysItsOwn(p, "snare", Snare);
            names ??= [.. plan.Export.SampleFiles];
            Assert.Equal(names, plan.Export.SampleFiles);        // no new number each time
        }
        Assert.Equal(2, Directory.GetFiles(Path.Combine(Project, KeptSamples.Folder)).Length);      // one copy of each, not one per export

        // Undone, newest first: the mapset is as it was, and the lanes still play their own.
        foreach (var (folder, _) in MapsetApply.Backups(OsuEndpoints.WorkFolder(p))) { MapsetApply.Restore(folder); PlaysItsOwn(p, "kick", Kick); }
        Assert.Equal(before.Keys.Order(), Directory.EnumerateFiles(Mapset).Select(Path.GetFileName).Order());
        Assert.All(before, f => Assert.Equal(f.Value, File.ReadAllBytes(In(f.Key))));
        var again = Open();
        PlaysItsOwn(again, "kick", Kick);
        PlaysItsOwn(again, "snare", Snare);
    }

    [Fact]
    public void A_dry_run_changes_no_lane_and_nothing_in_the_mapset()
    {
        var p = Made("drum-hitnormal.wav", "soft-hitclap.wav");
        p.Flush();
        string refine = File.ReadAllText(p.RefinePath);
        var before = Directory.EnumerateFiles(Mapset).ToDictionary(f => f, File.ReadAllBytes);
        DryRun(p); DryRun(p);
        Assert.Equal([In("drum-hitnormal.wav")], p.LaneSamples("kick").Files);
        Assert.Equal(refine, File.ReadAllText(p.RefinePath));
        Assert.All(before, f => Assert.Equal(f.Value, File.ReadAllBytes(f.Key)));
        Assert.Equal(before.Count, Directory.GetFiles(Mapset).Length);
    }

    [Fact]
    public void Reopened_after_an_export_the_lanes_play_their_own_samples_and_export_the_same()
    {
        var p = Made("soft-hitclap.wav", "drum-hitnormal.wav");
        Export(p);
        for (int i = 0; i < 2; i++)
        {
            p = Open();
            PlaysItsOwn(p, "kick", Kick);
            PlaysItsOwn(p, "snare", Snare);
            Export(p);
            Hears(1000, -1.9, 100);
            Hears(2000, -8.0, 1000);
        }
    }

    [Fact]
    public void Undo_past_an_export_does_not_bring_the_replaced_file_back_to_the_lane()
    {
        var p = Made("soft-hitclap.wav", "drum-hitnormal.wav");
        p.Flush();
        string earlier = File.ReadAllText(p.RefinePath);         // what the app's undo puts back
        Export(p); Export(p);
        File.WriteAllText(p.RefinePath, earlier);
        p.ReloadFromDisk();
        PlaysItsOwn(p, "kick", Kick);
        PlaysItsOwn(p, "snare", Snare);
        // The export undone too: the mapset has the original again, and that is what plays.
        foreach (var (folder, _) in MapsetApply.Backups(OsuEndpoints.WorkFolder(p))) MapsetApply.Restore(folder);
        File.WriteAllText(p.RefinePath, earlier);
        p.ReloadFromDisk();
        PlaysItsOwn(p, "snare", Snare);
    }

    [Fact]
    public void A_mapset_file_picked_after_an_export_plays_as_it_sounds_now()
    {
        var p = Made("soft-hitclap.wav", "drum-hitnormal.wav");
        Export(p);
        p.SetLaneSamples("snare", [In("drum-hitnormal.wav")]);           // the export's kick, chosen on purpose
        PlaysItsOwn(p, "snare", Kick);
        Export(p);
        PlaysItsOwn(p, "snare", Kick);
        var other = Burst(400, 0.6);
        SoundFiles.Write(In("drum-hitnormal.wav"), SoundFiles.Sixteen, other);             // the user's own new file under that name
        p.SetLaneSamples("snare", [In("drum-hitnormal.wav")]);
        PlaysItsOwn(p, "snare", other);
        Export(p); Export(p);
        PlaysItsOwn(p, "snare", other);
        PlaysItsOwn(Open(), "snare", other);
    }

    [Fact]
    public void A_write_that_fails_before_it_changes_anything_changes_no_lane()
    {
        var p = Made("drum-hitnormal.wav", "soft-hitclap.wav");
        Assert.Throws<IOException>(() => KeptSamples.Around<int>(p, Mapset, () => throw new IOException("disk full")));
        Assert.Equal([In("drum-hitnormal.wav")], p.LaneSamples("kick").Files);
        // It got as far as the kick's file: the kick is saved, the snare is as it was.
        Assert.Throws<IOException>(() => KeptSamples.Around<int>(p, Mapset, () => { SoundFiles.Write(In("drum-hitnormal.wav"), SoundFiles.Sixteen, Snare); throw new IOException("disk full"); }));
        PlaysItsOwn(p, "kick", Kick);
        Assert.Equal([In("soft-hitclap.wav")], p.LaneSamples("snare").Files);
    }

    [Fact]
    public void A_copy_of_the_project_plays_its_own_copies()
    {
        var p = Made("soft-hitclap.wav", "drum-hitnormal.wav");
        Export(p);
        p.Flush();
        string second = Path.Combine(_root, "second");
        foreach (string file in Directory.EnumerateFiles(Project, "*", SearchOption.AllDirectories))
        {
            string to = Path.Combine(second, Path.GetRelativePath(Project, file));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to);
        }
        var copy = Open(second);
        Assert.StartsWith(second, copy.LaneSamples("kick").Files[0]);
        PlaysItsOwn(copy, "kick", Kick);
        copy.Flush();
        Assert.StartsWith(second, Open(second).LaneSamples("snare").Files[0]);
        Assert.StartsWith(Project, p.LaneSamples("kick").Files[0]);
    }

    [Fact]
    public void The_projects_own_hitnormal_keeps_its_sound_when_its_file_lies_in_the_mapset()
    {
        // Under the snare alone the export writes a hitnormal of its own, here over the very file that was picked.
        var own = Burst(400, 0.6);
        SoundFiles.Write(In("drum-hitnormal2.wav"), SoundFiles.Sixteen, own);
        var p = Made("kick.wav", "snare.wav");
        OsuEndpoints.SetSettings(p, OsuEndpoints.WithHitnormal(p, OsuEndpoints.SettingsOf(p) with { Hitnormal = new(Level: 0.5) }, In("drum-hitnormal2.wav")));
        Assert.Equal(new(Path.Combine(KeptSamples.Folder, "drum-hitnormal2.wav"), 0.5), OsuEndpoints.SettingsOf(p).Hitnormal);      // copied as it is picked
        string Now(ProjectSession of) => OsuEndpoints.HitnormalFile(of, OsuEndpoints.SettingsOf(of))!;
        List<string>? names = null;
        for (int i = 1; i <= 3; i++)
        {
            var plan = Export(p);
            Hears(1000, -1.9, 100);
            Hears(2000, -8.0, 1000);
            Hears(2000, -4.4 - 6.0, 400, under: true);
            Assert.Equal(Path.Combine(KeptSamples.Folder, "drum-hitnormal2.wav"), OsuEndpoints.SettingsOf(p).Hitnormal.Sample);     // the project's own copy
            Assert.Equal(Bytes(own, _root), File.ReadAllBytes(Now(p)));
            names ??= [.. plan.Export.SampleFiles];
            Assert.Equal(names, plan.Export.SampleFiles);
            Assert.Equal(0, OsuEndpoints.CleanUp(p, Mapset).Sounds);
        }
        Assert.Contains("drum-hitnormal2.wav", names!);
        // A copy of the project plays the copy's.
        string second = Path.Combine(_root, "second");
        foreach (string file in Directory.EnumerateFiles(Project, "*", SearchOption.AllDirectories))
        {
            string to = Path.Combine(second, Path.GetRelativePath(Project, file));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to);
        }
        Assert.StartsWith(second, Now(Open(second)));
        // Taken off: the skin's plays again, and the level stays for the next one.
        OsuEndpoints.SetSettings(p, OsuEndpoints.WithHitnormal(p, OsuEndpoints.SettingsOf(p), null));
        Assert.Equal(new(null, 0.5), OsuEndpoints.SettingsOf(p).Hitnormal);
        Assert.DoesNotContain(Export(p).Export.SampleFiles, f => f == "drum-hitnormal2.wav");
    }

    [Fact]
    public void Midi_tracks_and_frozen_audio_are_left_alone()
    {
        var p = Made("drum-hitnormal.wav", "soft-hitclap.wav");
        string library = Path.Combine(_root, "library.wav");
        SoundFiles.Write(library, SoundFiles.Sixteen, Snare);
        p.SetLaneSamples("snare", [library]);
        string midi = Path.Combine(Project, MidiTracks.FileName), frozen = MidiTracks.FrozenPath(p, "m1");
        File.WriteAllText(midi, """{"tracks":[{"id":"m1","name":"Keys","frozen":true,"clips":[]}]}""");
        Directory.CreateDirectory(Path.GetDirectoryName(frozen)!);
        SoundFiles.Write(frozen, SoundFiles.Sixteen, Snare);
        byte[] was = File.ReadAllBytes(frozen);
        string text = File.ReadAllText(midi);
        for (int i = 0; i < 3; i++) Export(p);
        Assert.Equal([Copy("library.wav")], p.LaneSamples("snare").Files);
        Assert.Equal(text, File.ReadAllText(midi));
        Assert.Equal(was, File.ReadAllBytes(frozen));
        Assert.True(MidiTracks.Read(p).Tracks.Single().Frozen);
        Assert.Equal(["drum-hitnormal.wav", "library.wav"], Copies());
    }

    // ---- Every sample has its copy ---------------------------------------------------------------

    private string Library(string name, AudioBuffer sound)
    {
        string file = Path.Combine(_root, "library", name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        SoundFiles.Write(file, SoundFiles.Sixteen, sound);
        return file;
    }
    private string Copy(string name) => Path.Combine(Project, KeptSamples.Folder, name);
    private string[] Copies() => Directory.Exists(Copy("")) ? [.. Directory.GetFiles(Copy("")).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)] : [];

    /// <summary>As the app opens it.</summary>
    private ProjectSession Opened(string? folder = null)
    {
        var p = Open(folder);
        p.KeepSamples();
        p.Flush();
        return p;
    }

    [Fact]
    public void A_picked_sample_plays_from_its_copy_and_the_original_can_go()
    {
        var p = Made("kick.wav", "snare.wav");
        string mine = Library("a/kick.wav", Burst(300, 0.5)), other = Library("b/kick.wav", Burst(500, 0.5)), twin = Library("c/kick.wav", Burst(300, 0.5));
        File.SetAttributes(mine, FileAttributes.ReadOnly);
        byte[] was = File.ReadAllBytes(mine);
        p.SetLaneSamples("kick", [mine, other, twin]);
        Assert.Equal([Copy("kick.wav"), Copy("kick (2).wav")], p.LaneSamples("kick").Files);        // the third is the first again
        Assert.Equal(was, File.ReadAllBytes(mine));
        Assert.False(new FileInfo(Copy("kick.wav")).IsReadOnly);
        p.SetLaneSamples("snare", [Copy("kick.wav")]);
        Assert.Equal(["kick (2).wav", "kick.wav"], Copies());
        File.SetAttributes(mine, FileAttributes.Normal);
        Directory.Delete(Path.Combine(_root, "library"), recursive: true);
        PlaysItsOwn(Opened(), "snare", Burst(300, 0.5));
        Assert.Equal(["kick (2).wav", "kick.wav"], Copies());
        // One that is not there is no copy, and stays what it is.
        p.SetLaneSamples("snare", [mine]);
        Assert.Equal([mine], p.LaneSamples("snare").Files);
    }

    [Fact]
    public void A_replaced_copy_stays_for_undo_and_goes_when_the_project_opens_again()
    {
        var p = Made("kick.wav", "snare.wav");
        string first = Library("first.wav", Burst(300, 0.5)), second = Library("second.wav", Burst(500, 0.5));
        p.SetLaneSamples("kick", [first]);
        string earlier = File.ReadAllText(p.RefinePath);
        p.SetLaneSamples("kick", [second]);
        string later = File.ReadAllText(p.RefinePath);
        File.WriteAllText(p.RefinePath, earlier);
        p.ReloadFromDisk();
        PlaysItsOwn(p, "kick", Burst(300, 0.5));
        File.WriteAllText(p.RefinePath, later);
        p.ReloadFromDisk();
        PlaysItsOwn(p, "kick", Burst(500, 0.5));
        // Another window of the app has it open, and may undo.
        using (new ProjectHold(Project)) Opened();
        Assert.Contains("first.wav", Copies());
        PlaysItsOwn(Opened(), "kick", Burst(500, 0.5));
        Assert.Equal(["second.wav", "snare.wav"], Copies());
        Assert.True(File.Exists(first) && File.Exists(second));
    }

    [Theory]
    [InlineData("original gone")]
    [InlineData("original changed")]
    [InlineData("copy changed")]
    [InlineData("other lane")]
    [InlineData("hitnormal")]
    [InlineData("backup")]
    [InlineData("damaged backup")]
    [InlineData("not made by the app")]
    public void A_replaced_copy_that_is_needed_or_is_the_last_one_stays(string why)
    {
        var p = Made("kick.wav", "snare.wav");
        string first = Library("first.wav", Burst(300, 0.5)), second = Library("second.wav", Burst(500, 0.5));
        if (why == "not made by the app") { Directory.CreateDirectory(Copy("")); File.Copy(first, Copy("first.wav")); }
        p.SetLaneSamples("kick", [first]);
        if (why == "other lane") p.SetLaneSamples("snare", [first]);
        if (why == "hitnormal") OsuEndpoints.SetSettings(p, OsuEndpoints.WithHitnormal(p, OsuEndpoints.SettingsOf(p), first));
        string? backup = why.EndsWith("backup", StringComparison.Ordinal) ? ProjectFormat.Backup(Project, "v3-test") : null;
        if (why == "damaged backup") File.WriteAllText(Path.Combine(backup!, "refine.json"), "{");
        p.SetLaneSamples("kick", [second]);
        if (why == "original gone") File.Delete(first);
        if (why == "original changed") SoundFiles.Write(first, SoundFiles.Sixteen, Burst(700, 0.5));
        if (why == "copy changed") AudioFile.WriteWav(Copy("first.wav"), Burst(700, 0.5));
        Opened();
        Assert.Contains("first.wav", Copies());
    }

    [Fact]
    public void An_older_project_gets_its_copies_as_it_opens()
    {
        string a = Library("a/kick.wav", Burst(300, 0.5)), b = Library("b/kick.wav", Burst(500, 0.5)), gone = Path.Combine(_root, "gone.wav"), own = Library("own.wav", Burst(400, 0.6));
        var p = Made("kick.wav", "snare.wav");
        p.Refine.LaneSamples["kick"] = [a, b, gone];
        p.Refine.AutoSamples["hat"] = b;
        p.Flush();
        string settings = Path.Combine(Project, "osu", "settings.json");
        OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p) with { Hitnormal = new(own), Difficulties = [Difficulty, "renamed.osu"] });
        var before = Directory.GetFiles(_root, "*.wav", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllBytes);

        p = Opened();
        Assert.Equal([Copy("kick.wav"), Copy("kick (2).wav"), gone], p.LaneSamples("kick").Files);
        Assert.Equal(Copy("kick (2).wav"), p.Refine.AutoSamples["hat"]);
        PlaysItsOwn(p, "snare", Snare);
        Assert.Equal(Copy("own.wav"), OsuEndpoints.HitnormalFile(p, OsuEndpoints.SettingsOf(p)));
        Assert.Contains("renamed.osu", File.ReadAllText(settings));          // still told of at the next export
        Assert.Contains("gone.wav", ProjectFormat.MissingSamples(Project, p.Refine));
        Assert.All(before, f => Assert.Equal(f.Value, File.ReadAllBytes(f.Key)));
        // Once: the next opening changes nothing.
        string text = File.ReadAllText(p.RefinePath), record = File.ReadAllText(Path.Combine(Project, "osu", "kept-samples.json"));
        Opened();
        Assert.Equal((text, record), (File.ReadAllText(p.RefinePath), File.ReadAllText(Path.Combine(Project, "osu", "kept-samples.json"))));
        Assert.Equal(4, Copies().Length);
    }

    /// <summary>The whole opening, of projects of every format so far (the song's grid is known: no model runs).</summary>
    [Theory]
    [InlineData(0), InlineData(2), InlineData(3), InlineData(4)]
    public void A_project_of_any_version_opens_with_its_copies(int version)
    {
        string song = Path.Combine(Project, "song.wav"), there = Library("kick.wav", Kick), gone = Path.Combine(_root, "gone.wav");
        SoundFiles.Write(song, SoundFiles.Sixteen, new AudioBuffer(Rate, [new float[Rate * 4]]));
        var cache = new StemCache(Path.Combine(_root, "stems"));
        string hash = ProjectSession.HashOf(song);
        cache.SaveGrid(hash, new BeatGrid([.. Enumerable.Range(0, 9).Select(i => i * 0.5)], 4, [new TempoSegment(0, 8, 0.5, true, 0)], 4));
        var refine = new RefineFile { FormatVersion = version, NoStems = true, PlacedOnly = version > 0, SongPath = song, AudioHash = hash, InstrumentLanes = [new() { Id = "kick", Type = "kick" }, new() { Id = "snare", Type = "snare" }] };
        refine.LaneSamples["kick"] = [there];
        refine.LaneSamples["snare"] = [gone];
        refine.Corrections["kick"] = new LaneCorrections { Hits = [new PlacedHit(1, 0.8)] };
        refine.Save(Path.Combine(Project, RefineFile.DefaultName));
        using var pipeline = new DrumPipeline(null!, new DrumPipelineOptions(new Dictionary<string, double>()));
        for (int i = 0; i < 2; i++)
        {
            var p = ProjectSession.Open(song, Project, pipeline, new Progress<PipelineProgress>(), cache, CancellationToken.None);
            Assert.Equal([Copy("kick.wav")], p.LaneSamples("kick").Files);
            PlaysItsOwn(p, "kick", Kick);
            Assert.Contains(p.OpenNotes, n => n.Contains("gone.wav", StringComparison.Ordinal));
            Assert.Equal([Copy("kick.wav")], RefineFile.Load(p.RefinePath).LaneSamples["kick"]);
            if (i == 0) File.Delete(there);
        }
    }

    [Fact]
    public void A_sample_that_cannot_be_copied_now_is_copied_the_next_time()
    {
        var p = Made("kick.wav", "snare.wav");
        string held = Library("held.wav", Burst(300, 0.5));
        p.Refine.LaneSamples["kick"] = [held];
        p.Flush();
        using (File.Open(held, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal([held], Opened().LaneSamples("kick").Files);
            p.SetLaneSamples("snare", [held]);
            Assert.Equal([held], p.LaneSamples("snare").Files);
        }
        Assert.Equal([Copy("held.wav")], Opened().LaneSamples("snare").Files);
    }

    [Fact]
    public void A_backup_that_names_the_originals_plays_the_copies()
    {
        // A project of before, whose kick is a file of the mapset, and its files as a backup has them.
        var p = Made("drum-hitnormal.wav", "soft-hitclap.wav");
        string gone = Library("gone.wav", Burst(300, 0.5));
        p.Refine.LaneSamples["snare"] = [gone];
        p.Flush();
        string backup = File.ReadAllText(p.RefinePath);
        p = Opened();
        ClipEndpoints.Save(p, "kick", new SampleTrim(0, 0, -6));
        Export(p);                                                  // over the kick's original
        Assert.NotEqual(Bytes(Kick, _root), File.ReadAllBytes(In("drum-hitnormal.wav")));
        File.Delete(gone);
        File.WriteAllText(p.RefinePath, backup);
        p = Opened();
        PlaysItsOwn(p, "kick", Kick);
        PlaysItsOwn(p, "snare", Burst(300, 0.5));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_copied_or_moved_project_plays_and_drops_only_its_own_copies(bool moved)
    {
        var p = Made("kick.wav", "snare.wav");
        p.SetLaneSamples("kick", [Library("first.wav", Burst(300, 0.5))]);
        p.SetLaneSamples("kick", [Library("second.wav", Burst(500, 0.5))]);
        string second = Path.Combine(_root, "second");
        if (moved) Directory.Move(Project, second);
        else
            foreach (string file in Directory.EnumerateFiles(Project, "*", SearchOption.AllDirectories))
            {
                string to = Path.Combine(second, Path.GetRelativePath(Project, file));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(file, to);
            }
        var copy = Opened(second);
        Assert.Equal([Path.Combine(second, KeptSamples.Folder, "second.wav")], copy.LaneSamples("kick").Files);
        PlaysItsOwn(copy, "kick", Burst(500, 0.5));
        Assert.False(File.Exists(Path.Combine(second, KeptSamples.Folder, "first.wav")));
        if (!moved) Assert.Equal(["first.wav", "second.wav"], Copies());
    }

    /// <summary>A sample that is missing from a folder called "samples", and another lane's of the same name.</summary>
    [Theory]
    [InlineData("samples", true), InlineData("samples", false), InlineData("drums", true)]
    public void A_missing_sample_never_becomes_the_copy_of_another_one(string folder, bool reopened)
    {
        string there = Library("other/kick.wav", Burst(300, 0.5)), gone = Path.Combine(_root, "usb", folder, "kick.wav");
        var p = Made("kick.wav", "snare.wav");
        p.Refine.LaneSamples["kick"] = [there];
        p.Refine.LaneSamples["snare"] = [gone];
        p.Flush();
        p = Opened();
        for (int i = 0; i < 2; i++)
        {
            if (reopened) p = Opened(); else p.ReloadFromDisk();
            Assert.Equal([Copy("kick.wav")], p.LaneSamples("kick").Files);
            Assert.Equal([gone], p.LaneSamples("snare").Files);
            Assert.Contains(gone, ProjectFormat.MissingSamples(Project, p.Refine));
        }
    }

    /// <summary>Its file can still name the copies where they were two folders ago: a backup put back, or a crash between two saves.</summary>
    [Fact]
    public void A_project_moved_more_than_once_finds_its_copies()
    {
        var p = Made("kick.wav", "snare.wav");
        string first = Library("first.wav", Burst(300, 0.5));
        p.SetLaneSamples("kick", [first]);
        p.Flush();
        string before = File.ReadAllText(p.RefinePath), folder = Project;
        File.Delete(first);
        foreach (string next in new[] { "second", "third", "fourth" })
        {
            string to = Path.Combine(_root, next);
            Directory.Move(folder, to);
            folder = to;
            File.WriteAllText(Path.Combine(folder, "refine.json"), before);
            p = Opened(folder);
            Assert.Equal([Path.Combine(folder, KeptSamples.Folder, "first.wav")], p.LaneSamples("kick").Files);
            PlaysItsOwn(p, "kick", Burst(300, 0.5));
        }
    }

    /// <summary>A copy's name is free again once it went. What takes it next can have the same size and time: a pack's files often do.</summary>
    [Fact]
    public void A_sample_that_takes_the_name_of_a_dropped_copy_plays_and_exports_its_own_sound()
    {
        // The same number of samples at half the rate: a file of the same size, twice as long.
        string a = Library("a/kick.wav", Burst(300, 0.5)), b = Library("b/other.wav", Burst(500, 0.5)), c = Library("c/kick.wav", new AudioBuffer(Rate / 2, Burst(900, 0.5).Channels));
        foreach (string file in new[] { a, b, c }) File.SetLastWriteTimeUtc(file, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal(new FileInfo(a).Length, new FileInfo(c).Length);
        var p = Made("k.wav", "snare.wav");
        string bounce = Path.Combine(_root, "bounce"), copy = Copy("kick.wav");
        (string Played, string Pitched, string Rendered, double Seconds) Now()
        {
            Assert.Equal([copy], p.LaneSamples("kick").Files);
            return (LiveAudioCache.Decoded(copy, 1, 48000), LiveAudioCache.Pitched(copy, null, 2, 48000), SampleBouncer.PathFor(copy, 0.5, 0, bounce), new SoundNamer(p, _plugins, []).Length(copy));
        }
        p.SetLaneSamples("kick", [a]);
        var first = Now();
        Assert.Equal(first, Now());
        p.SetLaneSamples("kick", [b]);
        p.Flush();
        p = Opened();
        Assert.False(File.Exists(copy));
        p.SetLaneSamples("kick", [c]);
        var second = Now();
        Assert.Equal((0.2, 0.4), (first.Seconds, second.Seconds));
        Assert.NotEqual(first.Played, second.Played);
        Assert.NotEqual(first.Pitched, second.Pitched);
        Assert.NotEqual(first.Rendered, second.Rendered);
        Assert.Equal(0.4, AudioFile.Read(second.Played).DurationSeconds, 0.01);
    }

    [Fact]
    public void The_browser_lists_the_folder_a_sample_was_picked_from_and_the_copies_when_that_is_gone()
    {
        var p = Made("kick.wav", "snare.wav");
        string kick = Library("pack/kick.wav", Burst(300, 0.5)), pack = Path.GetDirectoryName(kick)!;
        p.SetLaneSamples("kick", [kick]);
        p.SetLaneSamples("snare", [kick]);
        Assert.Equal(pack, Path.GetDirectoryName(KeptSamples.OriginalOf(Project, p.LaneSamples("kick").Files[0])));
        Assert.Equal(kick, KeptSamples.OriginalOf(Project, kick));
        var state = new AppState(AHS.Core.Platform.AppPaths.ForRepository(_root), []);
        state.Session = p;
        Assert.Contains(pack, state.ExtraSampleFolders());
        Assert.DoesNotContain(Path.Combine(Project, KeptSamples.Folder), state.ExtraSampleFolders());
        Directory.Delete(pack, recursive: true);
        Assert.Contains(Path.Combine(Project, KeptSamples.Folder), state.ExtraSampleFolders());
        Assert.DoesNotContain(pack, state.ExtraSampleFolders());
    }

    /// <summary>A renamed project finds every sound it rendered: hits with pan, cut ones, and sums of a group.</summary>
    [Fact]
    public void Rendered_sounds_are_named_by_what_is_in_the_sample()
    {
        string cache = Path.Combine(_root, "one", "bounce"), other = Path.Combine(_root, "two", "bounce");
        string a = Library("a/kick.wav", Kick), b = Library("b/kick.wav", Kick);
        File.SetLastWriteTimeUtc(b, DateTime.UtcNow.AddDays(-3));
        string Name(string sample, string folder) => Path.GetFileName(SampleBouncer.PathFor(sample, 0.5, 0, folder));
        Assert.Equal(Name(a, cache), Name(b, other));
        Assert.Equal(Name(Path.Combine(cache, "notes", "x.wav"), cache), Name(Path.Combine(other, "notes", "x.wav"), other));
        string before = Name(a, cache);
        SoundFiles.Write(a, SoundFiles.Sixteen, Snare);
        Assert.NotEqual(before, Name(a, cache));

        var p = Made("kick.wav", "snare.wav");
        p.SetLaneSamples("kick", [b]);
        AutomationEndpoints.Change(p, f => { f.Lanes["kick"] = new() { [AHS.Core.Automation.AutomationParameter.Pan] = new([new(0, 0.5)], 0) }; return true; });
        OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p) with { Limits = new() { ["kick"] = 0.1, ["snare"] = 0.1 } });
        Export(p);
        p.Flush();
        string bounce = Path.Combine(Project, "osu", SampleBouncer.Folder);
        string[] rendered = [.. Directory.GetFiles(bounce).Select(f => Path.GetFileName(f)!).Order()];
        Assert.Equal(3, rendered.Length);           // the kick with its pan, and that and the snare cut
        string now = ProjectFolders.Rename(Project, "renamed");
        p = Opened(now);
        Export(p);
        Assert.Equal(rendered, Directory.GetFiles(Path.Combine(now, "osu", SampleBouncer.Folder)).Select(f => Path.GetFileName(f)!).Order());
    }

    [Fact]
    public void A_clean_up_never_fails_whatever_the_projects_files_hold()
    {
        var p = Made("kick.wav", "snare.wav");
        Export(p);
        var wrong = new List<string>();
        foreach (string file in new[] { "osu/settings.json", "osu/kept-samples.json", "chains.json", "midi.json", "automation.json", "clips.json", "groups.json", "refine.json", "timing.json" })
            foreach (string text in new[] { "", "null", "[]", "{}", """{"lanes":null}""", """{"lanes":{"kick":null}}""", """{"tracks":[null]}""", "not json", "7" })
            {
                string path = Path.Combine(p.OutDir, file);
                byte[]? was = File.Exists(path) ? File.ReadAllBytes(path) : null;
                File.WriteAllText(path, text);
                if (Record.Exception(() => OsuEndpoints.CleanUp(p, Mapset)) is { } e) wrong.Add($"{file} with {text}: {e.GetType().Name}");
                if (was is null) File.Delete(path); else File.WriteAllBytes(path, was);
            }
        Assert.Empty(wrong);
    }
}
