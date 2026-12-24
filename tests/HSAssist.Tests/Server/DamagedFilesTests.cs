using System.Text;
using HSAssist.Core.Audio;
using HSAssist.Core.Automation;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.IO;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Refinement;
using HSAssist.Core.Separation;
using HSAssist.Osu;
using HSAssist.Plugins;
using HSAssist.Server;

namespace HSAssist.Tests.Server;

/// <summary>A project with a damaged file opens without what was in it, says so, and never loses the file.</summary>
public sealed class DamagedFilesTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"hsassist-damaged-{Guid.NewGuid():N}");
    public DamagedFilesTests() => Directory.CreateDirectory(_folder);
    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string At(string name) => Path.Combine(_folder, name);
    private string[] Copies() => [.. Directory.GetFiles(_folder, "*.damaged*").Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)];

    private ProjectSession Open()
    {
        const int rate = 8000;
        var silence = new AudioBuffer(rate, [new float[rate * 16], new float[rate * 16]]);
        var grid = new BeatGrid([.. Enumerable.Range(0, 33).Select(i => i * 0.5)], 4, [new TempoSegment(0, 32, 0.5, true, 0)], 16);
        var result = new DrumPipelineResult
        {
            Mix = silence, Beats = null!, MemberDrumStems = new Dictionary<string, AudioBuffer>(), DrumStem = silence,
            Kit = new StemSet([new("kick", silence)]), Alignment = new GridAlignment(grid, 0, 0, "test"),
            SuggestedSections = new(() => new SongSections([new Section(1, 8, "Song")])), TranscribedHits = [], Timings = [],
        };
        var refine = new RefineFile
        {
            InstrumentLanes = [new() { Id = "kick", Type = "kick" }, new() { Id = "snare", Type = "snare" }], PlacedOnly = true, FormatVersion = ProjectFormat.Current, AudioHash = "test",
        };
        return ProjectSession.FromResult(At("song.wav"), _folder, result, refine, new StemCache(At("stems")));
    }

    private static ChainDevice Device(string id) => new(id, @"C:\plug.vst3", "c", "Plug", "", "AAAA");

    /// <summary>Everything a project can have, saved the way the app does it; then an edit of each file.</summary>
    private void Fill(ProjectSession p)
    {
        TrackGroups.Save(p, [new TrackGroup("g1", "Drums", ["kick", "snare"])]);
        var chains = ChainEndpoints.Load(p);
        chains.Lanes["kick"] = new LaneChain([Device("d1")]);
        chains.Lanes["group:g1"] = new LaneChain([Device("d2")]);
        chains.Save(ChainEndpoints.PathOf(p));
        Edits["midi.json"](p);
        Edits["automation.json"](p);
        Edits["order.json"](p);
        Edits["clips.json"](p);
        Edits["timing.json"](p);
    }

    private static readonly Dictionary<string, Action<ProjectSession>> Edits = new()
    {
        ["chains.json"] = p => { var chains = ChainEndpoints.Load(p); chains.Lanes["snare"] = new LaneChain([Device("new")]); chains.Save(ChainEndpoints.PathOf(p)); },
        ["midi.json"] = p => MidiTracks.SaveAll(p, [new MidiTrack("m1", "Bass", [new MidiClip("c1", 0, 2, [new MidiNote(0, 0.5, 36, 0.8)])])]),
        ["automation.json"] = p => AutomationEndpoints.Change(p, file => { file.Set("kick", AutomationParameter.Volume, new AutomationCurve([new(1, 50)], 0)); return true; }),
        ["groups.json"] = p => TrackGroups.Save(p, [new TrackGroup("g2", "Others", ["snare"])]),
        ["order.json"] = p => TrackOrder.Save(p, ["snare", "kick"]),
        ["clips.json"] = p => ClipEndpoints.Save(p, "kick", new SampleTrim { GainDb = -3 }),
        ["timing.json"] = p => p.Follow(new TimingMap([new RedLine(100, 500)], 0, TimingSources.Edited)),
    };

    public static TheoryData<string, string> Files() => new()
    {
        { "chains.json", "plug-ins" }, { "midi.json", "MIDI tracks" }, { "automation.json", "automation" }, { "groups.json", "groups" },
        { "order.json", "track order" }, { "clips.json", "sample start, end and gain" }, { "timing.json", "timing" },
    };

    [Theory, MemberData(nameof(Files))]
    public void It_opens_without_it_says_so_and_keeps_the_file(string name, string holds)
    {
        Fill(Open());
        byte[] whole = File.ReadAllBytes(At(name));
        Assert.Empty(Open().Damaged);
        // Cut off in the middle.
        byte[] damaged = whole[..(whole.Length / 2)];
        File.WriteAllBytes(At(name), damaged);
        var p = Open();
        var part = Assert.Single(p.Damaged);
        Assert.Equal((name, holds, At(name + ".damaged")), (part.File, part.Holds, part.Copy));
        Assert.Equal(("Part of this project is damaged", $"It opened without its {holds}. The damaged file is kept in its folder as {name}.damaged."), ProjectFormat.About(p.Damaged));
        // An edit writes over it; the copy stays as it was. The files beside it lose nothing.
        Edits[name](p);
        Assert.NotEqual(damaged, File.ReadAllBytes(At(name)));
        Assert.Equal(damaged, File.ReadAllBytes(At(name + ".damaged")));
        Assert.Empty(Open().Damaged);
        Assert.Equal([name + ".damaged"], Copies());
        // The whole file put back is the project as it was.
        File.WriteAllBytes(At(name), whole);
        Assert.Empty(Open().Damaged);
        Assert.Equal(whole, File.ReadAllBytes(At(name)));
    }

    [Theory]
    [InlineData("")]                        // emptied
    [InlineData("\0\0\0\0\0\0\0\0")]        // what a power cut leaves
    [InlineData("null")]
    [InlineData("[ 1, 2")]
    [InlineData("\"text\"")]
    public void However_it_is_damaged(string text)
    {
        foreach (string name in Edits.Keys) File.WriteAllText(At(name), text);
        var p = Open();
        Assert.Equal(Edits.Keys.Order(), p.Damaged.Select(d => d.File).Order());
        Assert.Equal(Edits.Keys.Select(n => n + ".damaged").Order(StringComparer.Ordinal), Copies());
        Assert.Equal((0, 0, 0, 0), (Chains.Read(p).Lanes.Count, MidiTracks.Read(p).Tracks.Count, AutomationEndpoints.Read(p).Lanes.Count, TrackGroups.Load(p).Count));
        Assert.Equal(["kick", "snare"], TrackOrder.Of(p));
        Assert.Empty(ClipEndpoints.Load(p));
        Assert.All(Edits.Keys, n => Assert.Equal(Encoding.UTF8.GetBytes(text), File.ReadAllBytes(At(n + ".damaged"))));
        foreach (var edit in Edits.Values) edit(p);
        Assert.Empty(Open().Damaged);
    }

    [Fact]
    public void The_export_settings_too()
    {
        var p = Open();
        OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p) with { LevelStepDb = 2 });
        string file = At(Path.Combine("osu", "settings.json"));
        Assert.Equal(2, OsuEndpoints.SettingsOf(Open()).LevelStepDb);
        const string damaged = "{ \"levelStepDb\": ";
        File.WriteAllText(file, damaged);
        p = Open();
        Assert.Equal(@"It opened without its export settings. The damaged file is kept in its folder as osu\settings.json.damaged.", ProjectFormat.About(p.Damaged).Text);
        Assert.Equal(1, OsuEndpoints.SettingsOf(p).LevelStepDb);
        OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p));
        Assert.Equal(damaged, File.ReadAllText(file + ".damaged"));
        Assert.Empty(Open().Damaged);
    }

    [Fact]
    public void Each_damage_has_a_copy_of_its_own_and_none_is_written_over()
    {
        string file = At("midi.json");
        for (int round = 0; round < 3; round++)
            foreach (string text in new[] { "first", "second", "third" })
            {
                File.WriteAllText(file, text);
                string? copy = DamagedFile.Keep(file);
                Assert.Equal(text, File.ReadAllText(copy!));
            }
        Assert.Equal(["midi.json.damaged", "midi.json.damaged-2", "midi.json.damaged-3"], Copies());
        Assert.Null(DamagedFile.Keep(At("never there.json")));
    }

    [Fact]
    public async Task Many_readers_at_once_keep_one_copy()
    {
        File.WriteAllText(At("chains.json"), new string('x', 300_000));
        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => Assert.Equal(At("chains.json.damaged"), DamagedFile.Keep(At("chains.json"))))));
        Assert.Equal(["chains.json.damaged"], Copies());
    }

    [Fact]
    public void Groups_made_again_have_their_devices_back()
    {
        Fill(Open());
        File.WriteAllText(At("groups.json"), "{");
        var p = Open();
        TrackGroups.Save(p, TrackGroups.Add([], "hat", null));
        TrackGroups.Save(p, TrackGroups.Add(TrackGroups.Load(p), "kick", "g1"));
        Assert.Equal("d2", ChainEndpoints.Load(p).Of("group:g1").Devices[0].Id);
        // One that is taken apart by hand loses them, as before.
        TrackGroups.Save(p, []);
        Assert.False(ChainEndpoints.Load(p).Lanes.ContainsKey("group:g1"));
        Assert.True(ChainEndpoints.Load(p).Lanes.ContainsKey("kick"));
    }

    [Fact]
    public void The_message_names_all_of_them_and_the_ones_without_a_copy()
    {
        DamagedPart Part(string file, string holds, bool kept = true) => new(file, holds, kept ? At(file + ".damaged") : null);
        Assert.Equal("It opened without its plug-ins and MIDI tracks. The damaged files are kept in its folder as chains.json.damaged and midi.json.damaged.",
            ProjectFormat.About([Part("chains.json", "plug-ins"), Part("midi.json", "MIDI tracks")]).Text);
        Assert.Equal("It opened without its plug-ins, MIDI tracks and timing. The damaged file is kept in its folder as midi.json.damaged. chains.json and timing.json could not be copied: copy them yourself before you change anything.",
            ProjectFormat.About([Part("chains.json", "plug-ins", false), Part("midi.json", "MIDI tracks"), Part("timing.json", "timing", false)]).Text);
        Assert.Equal("It opened without its groups. groups.json could not be copied: copy it yourself before you change anything.", ProjectFormat.About([Part("groups.json", "groups", false)]).Text);
    }

    /// <summary>A file that is only in use, not damaged, is waited for: nothing is kept and nothing is lost.</summary>
    [Fact]
    public async Task A_file_another_program_holds_is_not_a_damaged_one()
    {
        Fill(Open());
        Task held;
        using (var ready = new ManualResetEventSlim())
        {
            held = Task.Run(() => { using var stream = new FileStream(At("midi.json"), FileMode.Open, FileAccess.Read, FileShare.None); ready.Set(); Thread.Sleep(60); });
            ready.Wait();
            Assert.Empty(Open().Damaged);
        }
        await held;
        Assert.Empty(Copies());
    }
}
