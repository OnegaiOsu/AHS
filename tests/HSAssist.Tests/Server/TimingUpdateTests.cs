using System.Globalization;
using HSAssist.Core.Audio;
using HSAssist.Core.Automation;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Refinement;
using HSAssist.Core.Separation;
using HSAssist.Server;

namespace HSAssist.Tests.Server;

/// <summary>The project follows its map's timing: made-up mapsets and projects in a temporary folder.</summary>
public sealed class TimingUpdateTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hsassist-timing-" + Guid.NewGuid().ToString("N"));
    private string Mapset => Path.Combine(_root, "mapset");
    private string Folder => Path.Combine(_root, "project");
    private string Osu => Path.Combine(Mapset, "a - b (c) [Hard].osu");

    public TimingUpdateTests()
    {
        Directory.CreateDirectory(Mapset);
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Path.Combine(Mapset, "audio.mp3"), "not really a song");
    }

    public void Dispose()
    {
        foreach (string file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    private void Map(string file, params RedLine[] lines) => File.WriteAllText(file, string.Join("\r\n",
        ["osu file format v14", "", "[General]", "AudioFilename: audio.mp3", "Mode: 0", "", "[Metadata]", $"Version:{Path.GetFileNameWithoutExtension(file)}", "", "[TimingPoints]",
         .. lines.Select(l => string.Create(CultureInfo.InvariantCulture, $"{l.OffsetMs:R},{l.MsPerBeat:R},{l.Meter},2,1,60,1,0")), "", "[HitObjects]", "256,192,1000,1,0,0:0:0:0:", ""]));

    private ProjectSession Open(string? folder = null, RefineFile? refine = null)
    {
        const int rate = 1000;
        var silence = new AudioBuffer(rate, [new float[rate * 64], new float[rate * 64]]);
        var grid = new BeatGrid(Enumerable.Range(0, 129).Select(i => i * 0.5).ToList(), 4, [new TempoSegment(0, 128, 0.5, true, 0)], 64);
        var result = new DrumPipelineResult
        {
            Mix = silence, Beats = null!, MemberDrumStems = new Dictionary<string, AudioBuffer>(), DrumStem = silence,
            Kit = new StemSet([new("kick", silence)]), Alignment = new GridAlignment(grid, 0, 0, "test"),
            SuggestedSections = new(() => new SongSections([new Section(1, 32, "Song")])), TranscribedHits = [], Timings = [],
        };
        folder ??= Folder;
        return ProjectSession.FromResult(Path.Combine(_root, "audio.mp3"), folder, result, refine ?? RefineFile.Load(Path.Combine(folder, "refine.json")), new StemCache(Path.Combine(_root, "stems")));
    }

    /// <summary>A project that follows [Hard]: kicks on beats, hats on sixteenths, triplet snares, a loop, a plain clip, curves on a lane and a device.</summary>
    private ProjectSession Project(params RedLine[] lines)
    {
        Map(Osu, lines);
        var timing = new TimingMap(lines, 12, TimingSources.Osu, Osu);
        var grid = timing.ToBeatGrid(64);
        double At(double beat) => grid.TimeAt(beat);
        int first = (int)Math.Ceiling(grid.BeatPosition(0.4)), last = (int)grid.BeatPosition(62);
        var refine = new RefineFile
        {
            InstrumentLanes = [new() { Id = "kick", Type = "kick" }, new() { Id = "hat", Type = "hat" }, new() { Id = "snare", Type = "snare" }],
            PlacedOnly = true, FormatVersion = ProjectFormat.Current, AudioHash = "test", SourcePath = Path.Combine(Mapset, "audio.mp3"),
            Sections = [new() { Name = "Intro", FirstBar = 1, LastBar = 8 }, new() { Name = "Drop", FirstBar = 9, LastBar = 32 }],
        };
        refine.Corrections["kick"] = new() { Hits = [.. Enumerable.Range(first, last - first).Select(b => new PlacedHit(At(b)))] };
        refine.Corrections["hat"] = new() { Hits = [.. Enumerable.Range(first * 4, 200).Select(s => new PlacedHit(At(s / 4.0), 0.5))] };
        refine.Corrections["snare"] = new() { Hits = [.. Enumerable.Range((first + 60) * 3, 60).Select(s => new PlacedHit(At(s / 3.0)))] };
        // Played 9 ms late: it stays that much behind its line.
        refine.Corrections["kick"].Hits[3] = new(refine.Corrections["kick"].Hits[3].Time + 0.009);
        refine.Save(Path.Combine(Folder, "refine.json"));
        File.WriteAllText(Path.Combine(Folder, "timing.json"), System.Text.Json.JsonSerializer.Serialize(timing, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        var p = Open();
        MidiTracks.SaveAll(p, [new("t1", "Bass",
        [
            new("c1", At(first + 4), At(first + 12) - At(first + 4), [new(0, 0.2, 40, 1), new(At(first + 5.5) - At(first + 4), 0.1, 43, 0.7)], Name: "Riff"),
            new("c2", At(first + 16), At(first + 32) - At(first + 16), [new(0, 0.2, 40, 1), new(At(first + 17) - At(first + 16), 0.2, 42, 1)], Loop: At(first + 20) - At(first + 16)),
        ], Frozen: true), new("t2", "Empty")]);
        AutomationEndpoints.Change(p, f =>
        {
            f.Lanes["kick"] = new() { [AutomationParameter.Volume] = new([new(At(first), 100), new(At(first + 8), 40, true), new(At(first + 40), 80)], 0) };
            f.Devices["hat"] = new() { ["d1:3"] = new([new(At(first + 2), 0), new(At(first + 10), 1)], 0.125, "Cutoff", 0.5) };
            return true;
        });
        p.Flush();
        return p;
    }

    private static readonly string[] Names = ["refine.json", "midi.json", "automation.json", "timing.json"];
    private Dictionary<string, string> Texts(string? folder = null) => Names.ToDictionary(n => n, n => File.ReadAllText(Path.Combine(folder ?? Folder, n)));

    private static List<(string, double)> Heard(ProjectSession p) => [.. p.Hits.Select(h => (h.Instrument!, h.OutputTime)).OrderBy(h => h.Item1).ThenBy(h => h.OutputTime)];

    private sealed record Moves(TimingPlan Plan, List<double> By);

    /// <summary>The map changes, the project follows; then what must hold for every change is checked, back to the exact files it began with.</summary>
    private Moves Follow(string name, RedLine[] was, RedLine[] now)
    {
        var p = Project(was);
        Assert.Equal(TimingState.Same, TimingUpdate.Check(p).State);
        var texts = Texts();
        var before = Heard(p);

        Map(Osu, now);
        var check = TimingUpdate.Check(p);
        Assert.Equal(TimingState.Changed, check.State);
        Assert.Equal(texts, Texts());                                       // looking changes nothing
        var (plan, backup) = TimingUpdate.Apply(p, check.Next!);
        Assert.Equal(12, p.Timing!.AudioOffsetMs);                          // the project's own offset stays
        Assert.Equal(before.Count, p.Hits.Count);                           // no hit is lost
        var after = Heard(p);
        var by = before.Zip(after, (a, b) => { Assert.Equal(a.Item1, b.Item1); return (b.Item2 - a.Item2) * 1000; }).ToList();

        // A hit and the step of the curve on it stay together.
        var curve = AutomationEndpoints.Read(p).Lanes["kick"][AutomationParameter.Volume];
        Assert.Contains(p.Hits, h => h.Instrument == "kick" && h.OutputTime == curve.Points[1].Time);

        // Reopened, it is the same project; the same timing again moves nothing.
        Assert.Equal(after, Heard(Open()));
        Assert.Equal(TimingState.Same, TimingUpdate.Check(p).State);
        var done = Texts();
        var (again, none) = TimingUpdate.Apply(p, check.Next!);
        Assert.False(again.Moves);
        Assert.Null(none);
        Assert.Equal(done, Texts());

        // The backup opens as a project of its own, as it was; and its files put back are the project as it was.
        Assert.Equal(texts, Texts(backup));
        string restored = Path.Combine(_root, "restored");
        Directory.CreateDirectory(restored);
        foreach (string file in Directory.GetFiles(backup!)) File.Copy(file, Path.Combine(restored, Path.GetFileName(file)));
        Assert.Equal(before, Heard(Open(restored)));
        foreach (string file in Names) File.Copy(Path.Combine(backup!, file), Path.Combine(Folder, file), overwrite: true);
        p.ReloadFromDisk();
        Assert.Equal(before, Heard(p));
        Assert.Equal(texts, Texts());

        if (Environment.GetEnvironmentVariable("HSASSIST_TIMING_REPORT") is { Length: > 0 } report)
            lock (Names) File.AppendAllText(report, string.Create(CultureInfo.InvariantCulture, $"{name} | {check.What} | {plan.Moving}, {plan.SectionsMoved} sections | largest {plan.LargestMs:0.###} ms | {plan.ToCheck.Count} of {before.Count} hits to check | {plan.LoopsToCheck.Count} loops to check | unfrozen {plan.Unfrozen.Count}\n"));
        return new(plan, by);
    }

    [Fact]
    public void An_offset_change_moves_everything_by_it()
    {
        var (plan, by) = Follow("offset", [new(100, 500)], [new(106, 500)]);
        Assert.All(by, b => Assert.Equal(6, b, 6));
        Assert.Equal((by.Count, 4, 2, 5), (plan.Hits, plan.Notes, plan.Clips, plan.Points));
        Assert.Equal(6, plan.LargestMs, 6);
        Assert.Empty(plan.ToCheck);
        Assert.Equal(["Bass"], plan.Unfrozen);
    }

    [Fact]
    public void A_small_tempo_correction_moves_each_hit_with_its_beat()
    {
        var (plan, by) = Follow("small BPM correction", [new(100, 500)], [new(100, 60000 / 120.05)]);
        Assert.All(by, b => Assert.InRange(b, -26, 0.001));
        Assert.Empty(plan.ToCheck);
        Assert.Empty(plan.LoopsToCheck);
    }

    [Theory]
    [InlineData("doubled BPM", 100, 250)]
    [InlineData("halved BPM", 100, 1000)]
    [InlineData("first beat one later", 600, 500)]
    [InlineData("first beat one earlier", -400, 500)]
    public void Another_count_of_the_same_beats_leaves_the_music_where_it_is(string name, double offset, double beat)
    {
        var (plan, by) = Follow(name, [new(100, 500)], [new(offset, beat)]);
        Assert.All(by, b => Assert.Equal(0, b, 6));
        Assert.Equal((0, 0, 0, 0), (plan.Hits, plan.Notes, plan.Clips, plan.Points));
        Assert.Empty(plan.ToCheck);
        Assert.Empty(plan.Unfrozen);
    }

    [Fact]
    public void An_added_red_line_moves_what_comes_after_it()
    {
        var (plan, by) = Follow("added red line", [new(100, 500)], [new(100, 500), new(20104, 500)]);
        Assert.All(by, b => Assert.InRange(b, -1e-6, 4 + 1e-6));
        Assert.Contains(by, b => Math.Abs(b) < 1e-6);
        Assert.Contains(by, b => Math.Abs(b - 4) < 1e-6);
        Assert.Empty(plan.ToCheck);
    }

    [Fact]
    public void Several_red_lines_each_move_their_own_stretch()
    {
        var (plan, by) = Follow("several red lines", [new(100, 500), new(20100, 400), new(40100, 500)], [new(106, 500), new(20106, 400.1), new(40100, 500)]);
        Assert.All(by, b => Assert.InRange(b, -0.001, 11.1));
        Assert.Empty(plan.ToCheck);
    }

    [Fact]
    public void Hits_before_the_first_red_line_move_along()
    {
        var (plan, by) = Follow("hits before the first red line", [new(10100, 500)], [new(10106, 500)]);
        Assert.All(by, b => Assert.Equal(6, b, 6));
        Assert.Empty(plan.ToCheck);
    }

    [Fact]
    public void Hits_whose_beat_has_no_clear_match_stay_and_are_named()
    {
        var (plan, by) = Follow("no clear match", [new(100, 500)], [new(100, 500), new(30300, 500)]);
        Assert.NotEmpty(plan.ToCheck);
        Assert.All(plan.ToCheck, c => Assert.True(c.Time > 29.5));
        Assert.True(plan.ToCheck.Count < by.Count);
    }

    [Fact]
    public void The_cuts_between_sections_stay_at_their_place_in_the_song()
    {
        var p = Project(new RedLine(0, 500));
        double cut = p.Grid.TimeAt((p.Refine.Sections![1].FirstBar - 1) * p.Grid.BeatsPerBar);
        TimingUpdate.Apply(p, p.Timing! with { RedLines = [new(0, 250)] });
        var s = p.Refine.Sections!;
        Assert.Equal(cut, p.Grid.TimeAt((s[1].FirstBar - 1) * p.Grid.BeatsPerBar), 6);
        Assert.Equal((1, s[0].LastBar + 1), (s[0].FirstBar, s[1].FirstBar));
        Assert.Equal(["Intro", "Drop"], s.Select(x => x.Name));
    }

    [Fact]
    public void Nothing_is_changed_when_the_backup_cannot_be_made_or_read()
    {
        var p = Project(new RedLine(100, 500));
        var texts = Texts();
        var next = p.Timing! with { RedLines = [new(106, 500)] };
        File.WriteAllText(Path.Combine(Folder, "backups"), "a file where the folder goes");
        Assert.Contains("not changed", Assert.Throws<InvalidOperationException>(() => TimingUpdate.Apply(p, next)).Message);
        Assert.Equal(texts, Texts());
        Assert.Equal(100, p.Timing!.RedLines[0].OffsetMs);
        File.Delete(Path.Combine(Folder, "backups"));

        // A damaged midi.json reads as no tracks: it is not written over.
        File.WriteAllText(Path.Combine(Folder, "midi.json"), "{ \"tracks\": [ {");
        Assert.Throws<InvalidOperationException>(() => TimingUpdate.Apply(p, next));
        Assert.Equal("{ \"tracks\": [ {", File.ReadAllText(Path.Combine(Folder, "midi.json")));
        Assert.Equal(texts["refine.json"], Texts()["refine.json"]);
    }

    [Fact]
    public void A_backup_with_a_byte_missing_is_noticed()
    {
        Project(new RedLine(100, 500));
        string backup = TimingUpdate.Backup(Folder);
        TimingUpdate.Verify(Folder, backup);
        string copy = Path.Combine(backup, "automation.json");
        File.WriteAllText(copy, File.ReadAllText(copy)[..^1]);
        Assert.Throws<InvalidDataException>(() => TimingUpdate.Verify(Folder, backup));
    }

    [Fact]
    public void A_file_that_cannot_be_written_puts_the_others_back()
    {
        var p = Project(new RedLine(100, 500));
        var texts = Texts();
        var heard = Heard(p);
        string blocked = Path.Combine(Folder, "automation.json");           // written after the hits and the MIDI tracks
        File.SetAttributes(blocked, FileAttributes.ReadOnly);
        try { Assert.ThrowsAny<Exception>(() => TimingUpdate.Apply(p, p.Timing! with { RedLines = [new(106, 500)] })); }
        finally { File.SetAttributes(blocked, FileAttributes.Normal); }
        Assert.Equal(texts, Texts());
        Assert.Equal(heard, Heard(p));
        Assert.Equal(100, p.Timing!.RedLines[0].OffsetMs);
    }

    [Fact]
    public void A_difficulty_that_is_gone_asks_which_to_follow()
    {
        var p = Project(new RedLine(100, 500));
        var texts = Texts();
        File.Delete(Osu);
        Assert.Equal(TimingState.Same, TimingUpdate.Check(p).State);        // nothing to choose from: nothing to ask
        string other = Path.Combine(Mapset, "other.osu"), renamed = Path.Combine(Mapset, "a - b (c) [Harder].osu");
        Map(other, new RedLine(90, 400));
        Map(renamed, new RedLine(100, 500));
        var check = TimingUpdate.Check(p);
        Assert.Equal(TimingState.Gone, check.State);
        Assert.Equal([renamed, other], check.Candidates!.Select(c => c.Path));
        var (plan, backup) = TimingUpdate.Apply(p, TimingUpdate.From(p, renamed));
        Assert.False(plan.Moves);
        Assert.Null(backup);
        Assert.Equal((renamed, 12), (p.Timing!.OsuFile, p.Timing.AudioOffsetMs));
        Assert.Equal(texts["refine.json"], Texts()["refine.json"]);
        Assert.Equal(renamed, Open().Timing!.OsuFile);
    }

    [Fact]
    public void A_song_without_a_mapset_follows_the_detected_beats_until_a_difficulty_is_chosen()
    {
        new RefineFile
        {
            InstrumentLanes = [new() { Id = "kick", Type = "kick" }], PlacedOnly = true, FormatVersion = ProjectFormat.Current, AudioHash = "test",
            Corrections = { ["kick"] = new() { Hits = [new(1), new(1.5)] } },
        }.Save(Path.Combine(Folder, "refine.json"));
        var p = Open();
        Assert.Null(p.Timing);
        Assert.Equal(TimingState.Same, TimingUpdate.Check(p).State);
        Assert.Empty(TimingUpdate.Candidates(p));
        Map(Osu, new RedLine(20, 500));
        OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p) with { MapsetFolder = Mapset });
        var next = TimingUpdate.From(p, Assert.Single(TimingUpdate.Candidates(p)).Path);
        Assert.Equal(20, next.AudioOffsetMs);                               // the beats of the map lie on those heard
        TimingUpdate.Apply(p, next);
        Assert.Equal([1, 1.5], p.Hits.Select(h => Math.Round(h.OutputTime, 6)));
        Assert.Equal(Osu, p.Timing!.OsuFile);
    }

    [Theory]
    [InlineData("offset +6 ms", 106, 500, 4)]
    [InlineData("offset -2.5 ms", 97.5, 500, 4)]
    [InlineData("120 to 120.05 BPM", 100, 60000 / 120.05, 4)]
    [InlineData("offset +6 ms, 120 to 240 BPM", 106, 250, 4)]
    [InlineData("another time signature", 100, 500, 3)]
    public void What_changed_is_said_in_words(string words, double offset, double beat, int meter) =>
        Assert.Equal(words, TimingUpdate.Difference([new(100, 500)], [new(offset, beat, meter)]));

    [Fact]
    public void Red_lines_added_or_moved_are_counted()
    {
        Assert.Equal("3 red lines instead of 1", TimingUpdate.Difference([new(100, 500)], [new(100, 500), new(900, 500), new(1900, 500)]));
        Assert.Equal("1 of 2 red lines moved, by up to -4 ms", TimingUpdate.Difference([new(100, 500), new(900, 500)], [new(100, 500), new(896, 500)]));
    }
}
