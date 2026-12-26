using HSAssist.Core.Audio;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Refinement;
using HSAssist.Core.Separation;
using HSAssist.Osu;
using HSAssist.Osu.Effects;
using HSAssist.Plugins;
using HSAssist.Server;
using HSAssist.Server.Playback;
using HSAssist.Tests.Osu;

namespace HSAssist.Tests.Server;

/// <summary>A length limit for a track's sounds in the mapset: what it cuts, what it leaves alone, and what the window says it saves.</summary>
public sealed class LengthLimitTests : IDisposable
{
    private const int Rate = 44100;
    private const string Difficulty = "A - T (c) [Normal].osu";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hsassist-limit-" + Guid.NewGuid().ToString("N"));
    private readonly PluginService _plugins = new();
    private string Mapset => Path.Combine(_root, "Songs", "1 Made up");
    private string Kick => Path.Combine(_root, "samples", "kick.wav");
    private string Pad => Path.Combine(_root, "samples", "pad.wav");

    public LengthLimitTests()
    {
        Directory.CreateDirectory(Mapset);
        File.WriteAllText(Path.Combine(Mapset, Difficulty), """
            osu file format v14

            [General]
            AudioFilename: audio.mp3
            SampleSet: Soft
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
            0,500,4,2,1,100,1,0

            [HitObjects]
            256,192,1000,1,0,0:0:0:0:
            256,192,2000,1,0,0:0:0:0:
            256,192,3000,1,0,0:0:0:0:

            """.ReplaceLineEndings("\r\n"));
        SoundFiles.Write(Kick, SoundFiles.Wav, Tone(0.2, 90));
        SoundFiles.Write(Pad, SoundFiles.Wav, Tone(3, 700));
    }

    public void Dispose() { _plugins.Dispose(); Directory.Delete(_root, recursive: true); }

    /// <summary>A sound that is as loud at its end as at its start, with a little noise: none of it packs away.</summary>
    /// <param name="fall">How fast it dies away, as hitsounds do (0: it goes on evenly).</param>
    private static AudioBuffer Tone(double seconds, double hz, double fall = 0)
    {
        var random = new Random((int)hz);
        float[] left = [.. Enumerable.Range(0, (int)(seconds * Rate)).Select(i => (float)(Math.Exp(-fall * i / Rate) * (0.4 * Math.Cos(2 * Math.PI * hz * i / Rate) + 0.02 * (random.NextDouble() - 0.5))))];
        return new AudioBuffer(Rate, [left, [.. left.Select(x => x * 0.8f)]]);
    }

    /// <summary>A kick at 1 and 3 s, a pad at 2 and 3 s.</summary>
    private ProjectSession Open(string? padSample = null)
    {
        var silence = new AudioBuffer(Rate, [new float[Rate * 16], new float[Rate * 16]]);
        var grid = new BeatGrid(Enumerable.Range(0, 33).Select(i => i * 0.5).ToList(), 4, [new TempoSegment(0, 32, 0.5, true, 0)], 16);
        var result = new DrumPipelineResult
        {
            Mix = silence, Beats = null!, MemberDrumStems = new Dictionary<string, AudioBuffer>(), DrumStem = silence,
            Kit = new StemSet([new("kick", silence)]), Alignment = new GridAlignment(grid, 0, 0, "test"),
            TranscribedHits = [], Timings = [],
        };
        var refine = new RefineFile { InstrumentLanes = [new() { Id = "kick", Type = "kick" }, new() { Id = "perc", Type = "perc" }], PlacedOnly = true, AudioHash = "test" };
        refine.LaneSamples["kick"] = [Kick];
        refine.LaneSamples["perc"] = [padSample ?? Pad];
        string folder = Path.Combine(_root, "project");
        Directory.CreateDirectory(folder);
        var p = ProjectSession.FromResult(Path.Combine(_root, "song.wav"), folder, result, refine, new StemCache(Path.Combine(_root, "stems")));
        p.AddHits("kick", [1, 3]);
        p.AddHits("perc", [2, 3]);
        OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p) with { MapsetFolder = Mapset, Difficulties = [Difficulty] });
        return p;
    }

    private static void Limit(ProjectSession p, params (string Track, double Seconds)[] limits) =>
        OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p) with { Limits = limits.ToDictionary(l => l.Track, l => l.Seconds) });

    private ApplyPlan DryRun(ProjectSession p) => OsuEndpoints.DryRun(p, _plugins).Plan;

    /// <summary>A dry run's sounds, read at once: the next one makes them anew.</summary>
    private Dictionary<string, (byte[] Bytes, AudioBuffer Sound)> Sounds(ProjectSession p) =>
        DryRun(p).Files.Where(f => f.Kind == "sample").ToDictionary(f => Path.GetFileNameWithoutExtension(f.Name), f => (File.ReadAllBytes(f.Source!), AudioFile.Read(f.Source!)));

    private static string Bounces(ProjectSession p) => Path.Combine(OsuEndpoints.WorkFolder(p), SampleBouncer.Folder);

    [Fact]
    public void Only_the_tracks_that_have_a_limit_are_cut_and_with_a_fade()
    {
        var p = Open();
        var samples = Directory.GetFiles(Path.GetDirectoryName(Pad)!).ToDictionary(f => f, File.ReadAllBytes);
        var whole = Sounds(p);
        Assert.Equal(3 * Rate, whole["normal-hitwhistle"].Sound.Length);
        Assert.False(Directory.Exists(Bounces(p)));                     // nothing is cut by itself

        Limit(p, ("perc", 1.5));
        var cut = Sounds(p);
        AudioBuffer before = whole["normal-hitwhistle"].Sound, after = cut["normal-hitwhistle"].Sound;
        Assert.Equal(1.5 * Rate, after.Length);
        int fade = (int)(LengthLimit.FadeFor(1.5) * Rate);
        Assert.True(before.Channels[1].Zip(after.Channels[1].SkipLast(fade)).All(x => Math.Abs(x.First - x.Second) < 1 / 32000f));      // the same sound, in 16 bits
        Assert.InRange(Math.Abs(after.Channels[0][^1]), 0, 1e-4);
        Assert.InRange(after.Channels[0].TakeLast(fade / 2).Max(Math.Abs), 0.05, 0.25);      // on its way down, not gone at once
        Assert.Equal(whole["drum-hitnormal"].Bytes, cut["drum-hitnormal"].Bytes);
        // The user's own files stay as they are, with nothing beside them.
        Assert.Equal(samples.Keys.Order(), Directory.GetFiles(Path.GetDirectoryName(Pad)!).Order());
        Assert.All(samples, f => Assert.Equal(f.Value, File.ReadAllBytes(f.Key)));

        // Without a limit again it is what it was, and after a write the cut sound goes.
        Limit(p);
        Assert.Equal(whole["normal-hitwhistle"].Bytes, Sounds(p)["normal-hitwhistle"].Bytes);
        Assert.Single(Directory.GetFiles(Bounces(p), "*.flac"));
        OsuEndpoints.Write(p);
        Assert.Equal(1, OsuEndpoints.CleanUp(p, Mapset).Sounds);
    }

    [Theory]
    [InlineData(0.2)]           // as long as the kick
    [InlineData(0.195)]         // 5 ms less: nothing to gain
    [InlineData(4)]
    [InlineData(0)]             // no limit at all
    public void A_sound_that_is_not_longer_stays_the_file_it_is(double limit)
    {
        var p = Open();
        var whole = Sounds(p);
        Limit(p, ("kick", limit));
        Assert.Equal(whole["drum-hitnormal"].Bytes, Sounds(p)["drum-hitnormal"].Bytes);
        Assert.False(Directory.Exists(Bounces(p)));
    }

    [Fact]
    public void The_sounds_a_dry_run_will_need_have_the_same_names_before_they_are_made()
    {
        var p = Open();
        p.Refine.Levels = new() { ["perc"] = 0.8 };
        Limit(p, ("perc", 0.5));
        string[] Named(bool render) => [.. OsuEndpoints.Layers(p, OsuEndpoints.SettingsOf(p), render).Select(l => l.SamplePath)];
        var named = Named(false);
        Assert.Contains(named, f => f.EndsWith("-max500.wav", StringComparison.Ordinal) && !PackedSound.Exists(f));
        Assert.Equal(named, Named(true));
        Assert.All(named, f => Assert.True(PackedSound.Exists(f)));
        Assert.Contains(OsuEndpoints.SoundsOf(p), f => f.EndsWith("-max500.wav", StringComparison.Ordinal));      // in use: the clean-up leaves it
    }

    [Fact]
    public void Sounds_that_a_bus_made_one_are_cut_only_when_all_their_tracks_have_a_limit()
    {
        var p = Open();
        var chains = ChainEndpoints.Load(p);
        chains.Lanes[MainTrack.Id] = new LaneChain([new("l1", NativeDevices.LimiterPath, "", "Limiter", "HSAssist", "{\"ceilingDb\":-12,\"releaseMs\":60,\"lookaheadMs\":1.5}")]);
        chains.Save(ChainEndpoints.PathOf(p));
        double Together() => AudioFile.Read(Assert.Single(OsuEndpoints.Layers(p, OsuEndpoints.SettingsOf(p)), l => l.TimesMs.Contains(3000)).SamplePath).DurationSeconds;
        double PadAlone() => AudioFile.Read(Assert.Single(OsuEndpoints.Layers(p, OsuEndpoints.SettingsOf(p)), l => l.TimesMs.Contains(2000)).SamplePath).DurationSeconds;
        double whole = Together();
        Assert.InRange(whole, 2.99, 3.2);
        Limit(p, ("perc", 1));
        Assert.Equal((whole, 1), (Together(), Math.Round(PadAlone(), 3)));      // the kick is to be heard whole
        Limit(p, ("perc", 1), ("kick", 0.1));
        Assert.Equal(1, Together(), 3);
        var both = Assert.Single(OsuEndpoints.Layers(p, OsuEndpoints.SettingsOf(p)), l => l.TimesMs.Contains(3000));
        Assert.Equal(["kick", "perc"], both.Tracks.Order());
        Assert.Equal(whole, AudioFile.Read(both.Uncut!).DurationSeconds, 6);
    }

    [Theory]
    [InlineData("wav")]
    [InlineData("ogg")]
    public void What_a_limit_saves_is_known_after_a_dry_run_and_comes_true(string kind)
    {
        var p = Open();
        SoundFiles.Write(Pad, SoundFiles.Wav, Tone(3, 700, fall: 1.3));
        OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p) with { Format = new(kind) });
        Assert.Empty(ExportSize.SavingsOf(p, OsuEndpoints.SettingsOf(p), [1]));
        long whole = DryRun(p).Size!.Hitsounds;
        var savings = ExportSize.SavingsOf(p, OsuEndpoints.SettingsOf(p), [5, 1.5, 0.5]);
        Assert.Equal((3.0, 0.2), (Math.Round(savings["perc"].Longest, 3), Math.Round(savings["kick"].Longest, 3)));
        Assert.All(savings["kick"].Saved, x => Assert.Equal(0, x.Value));
        foreach (var (limit, saved) in savings["perc"].Saved)
        {
            Limit(p, ("perc", limit));
            var about = ExportSize.Of(p, OsuEndpoints.SettingsOf(p))!;
            Assert.Equal(ExportSize.Kind.About, about.Kind);
            Assert.InRange(about.Size.Hitsounds, whole - saved - 20, whole - saved + 20);      // each OGG written packs a few bytes differently
            long real = DryRun(p).Size!.Hitsounds;
            Assert.True(about.Size.Hitsounds > real * 0.85 && about.Size.Hitsounds < real * 1.15, $"{limit} s: {about.Size.Hitsounds:N0} expected, {real:N0} found, {whole:N0} without a limit");
            // Measured with a limit, it still knows how long the sound is without one.
            Assert.Equal(3.0, ExportSize.SavingsOf(p, OsuEndpoints.SettingsOf(p), [1])["perc"].Longest, 3);
            Limit(p);
            Assert.InRange(ExportSize.Of(p, OsuEndpoints.SettingsOf(p))!.Size.Hitsounds, whole * 0.85, whole * 1.15);
            DryRun(p);
        }
    }

    /// <summary>With "WAV, as they are" an OGG of the user's goes into the mapset as it is. Cut, it is a WAV: that may well be larger, and the window says so.</summary>
    [Fact]
    public void A_limit_on_an_ogg_may_add_to_the_size()
    {
        string ogg = SoundFiles.Write(Path.Combine(_root, "samples", "pad.ogg"), SoundFiles.Ogg, Tone(3, 700));
        var p = Open(padSample: ogg);
        long whole = DryRun(p).Size!.Hitsounds;
        long saved = ExportSize.SavingsOf(p, OsuEndpoints.SettingsOf(p), [2])["perc"].Saved[2];
        Assert.True(saved < -100_000, $"{saved:N0}");
        Limit(p, ("perc", 2));
        long real = DryRun(p).Size!.Hitsounds;
        Assert.InRange(whole - saved, real * 0.65, real * 1.35);
    }

    [Theory]
    [InlineData("wav", 0, false)]
    [InlineData("wav", 22050, true)]
    [InlineData("ogg", 0, false)]
    [InlineData("ogg", 22050, true)]
    public void Another_format_is_estimated_from_what_the_sounds_were_made_of(string kind, int rate, bool mono)
    {
        var p = Open();
        SoundFiles.Write(Pad, SoundFiles.Wav, Tone(3, 700, fall: 1.3));
        var formats = new SampleFormat[] { new("wav", 22050, true), new("ogg", 0, false, 0.8), new("wav") };
        var asked = new SampleFormat(kind, rate, mono);
        OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p) with { Format = asked, Limits = new() { ["perc"] = 2.5 } });
        long real = DryRun(p).Size!.Hitsounds;
        foreach (var was in formats)
        {
            OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p) with { Format = was, Limits = [] });
            DryRun(p);
            OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p) with { Format = asked, Limits = new() { ["perc"] = 2.5 } });
            long about = ExportSize.Of(p, OsuEndpoints.SettingsOf(p))!.Size.Hitsounds;
            Assert.True(about > real * 0.6 && about < real * 1.6, $"from {was}: {about:N0} expected, {real:N0} found");
        }
    }

    [Fact]
    public void A_limit_saves_nothing_while_a_track_without_one_plays_the_same_sound()
    {
        var p = Open(padSample: Kick);
        SoundFiles.Write(Kick, SoundFiles.Wav, Tone(2, 90));
        // Both on one slot, so that both play the one file.
        var slot = OsuEndpoints.SlotFor(p, OsuEndpoints.SettingsOf(p), "kick");
        OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p) with { Slots = new() { ["kick"] = slot, ["perc"] = slot } });
        DryRun(p);
        Assert.Equal(0, ExportSize.SavingsOf(p, OsuEndpoints.SettingsOf(p), [0.5])["kick"].Saved[0.5]);
        Limit(p, ("perc", 0.5));
        Assert.True(ExportSize.SavingsOf(p, OsuEndpoints.SettingsOf(p), [0.5])["kick"].Saved[0.5] > 100_000);
    }

    [Fact]
    public void The_size_is_the_mapsets_then_the_dry_runs_then_about_that_and_after_a_write_the_mapsets_again()
    {
        var p = Open();
        (ExportSize.Kind, long) Now(ApplyPlan? plan = null) { var x = ExportSize.Of(p, OsuEndpoints.SettingsOf(p), plan)!; return (x.Kind, x.Size.Total); }
        long empty = MapsetSize.Of(Mapset).Total;
        Assert.Equal((ExportSize.Kind.Now, empty), Now());
        var plan = DryRun(p);
        Assert.Equal((ExportSize.Kind.AfterWriting, plan.Size!.Total), Now(plan));
        Assert.Equal((ExportSize.Kind.About, plan.Size.Total), Now());      // the window was closed: not measured again, and not written
        OsuEndpoints.Write(p);
        Assert.Equal((ExportSize.Kind.Now, plan.Size.Total), Now());
        MapsetSizeTests.AssertAsPacked(Mapset, plan.Size);
        // OGG instead: known without a dry run, and close to what one finds.
        OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p) with { Format = new("ogg") });
        var (kind, about) = Now();
        Assert.Equal(ExportSize.Kind.About, kind);
        Assert.True(about < plan.Size.Total / 3);
        Assert.InRange(about, DryRun(p).Size!.Total * 0.7, DryRun(p).Size!.Total * 1.4);
        // Another mapset: what the last dry run found says nothing about it. And one that is gone has no size.
        string other = Path.Combine(_root, "Songs", "2 Other");
        Directory.CreateDirectory(other);
        File.Copy(Path.Combine(Mapset, Difficulty), Path.Combine(other, Difficulty));
        OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p) with { MapsetFolder = other });
        Assert.Equal((ExportSize.Kind.Now, MapsetSize.Of(other).Total), Now());
        Directory.Delete(other, recursive: true);
        Assert.Null(ExportSize.Of(p, OsuEndpoints.SettingsOf(p)));
    }

    [Fact]
    public void A_damaged_size_file_is_as_none()
    {
        var p = Open();
        DryRun(p);
        File.WriteAllText(Path.Combine(OsuEndpoints.WorkFolder(p), "size.json"), "{\"mapset\":");
        Assert.Equal(ExportSize.Kind.Now, ExportSize.Of(p, OsuEndpoints.SettingsOf(p))!.Kind);
        Assert.Empty(ExportSize.SavingsOf(p, OsuEndpoints.SettingsOf(p), [1]));
        File.WriteAllText(Path.Combine(OsuEndpoints.WorkFolder(p), "size.json"), "{}");
        Assert.Equal(ExportSize.Kind.Now, ExportSize.Of(p, OsuEndpoints.SettingsOf(p))!.Kind);
    }

    [Fact]
    public void A_duplicated_track_keeps_its_limit_and_a_new_one_does_not_get_a_deleted_ones()
    {
        var p = Open();
        Limit(p, ("perc", 1.5), ("midi:m1", 2));
        string copy = p.DuplicateInstrument("perc");
        LaneCopy.Copy(p, "perc", copy);
        Assert.Equal(1.5, OsuEndpoints.SettingsOf(p).Limits[copy]);
        Assert.Contains("midi:m1", TrackLeftovers.Keys(p));
        Assert.Equal("m2", TrackLeftovers.NewMidiId(p, []));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"limits\":null}")]
    public void Settings_from_before_have_no_limits(string json) => Assert.Empty(OsuEndpoints.Read(json).Limits);
}
