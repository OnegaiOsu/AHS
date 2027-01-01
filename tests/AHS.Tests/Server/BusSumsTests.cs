using AHS.Core.Audio;
using AHS.Core.Automation;
using AHS.Core.Beats;
using AHS.Core.Drums;
using AHS.Core.Pipeline;
using AHS.Core.Refinement;
using AHS.Core.Separation;
using AHS.Osu;
using AHS.Osu.Effects;
using AHS.Plugins;
using AHS.Server;
using AHS.Server.Playback;
using Mapping_Tools.Core.Audio;

namespace AHS.Tests.Server;

/// <summary>Group and Main devices that react to the sum: the export runs a moment's sounds through them together, as playback does.</summary>
public sealed class BusSumsTests : IDisposable
{
    private const int Rate = 44100;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ahs-bussums-" + Guid.NewGuid().ToString("N"));
    private readonly string _kick, _hat;

    public BusSumsTests()
    {
        Directory.CreateDirectory(_folder);
        _kick = Path.Combine(_folder, "kick.wav");
        _hat = Path.Combine(_folder, "hat.wav");
        AudioFile.WriteWav(_kick, Burst(90, 0.4, 0.8));
        AudioFile.WriteWav(_hat, Burst(3000, 0.15, 0.4));
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static AudioBuffer Burst(double hz, double seconds, double peak)
    {
        int n = (int)(seconds * Rate);
        var left = new float[n]; var right = new float[n];
        for (int i = 0; i < n; i++)
        {
            double t = i / (double)Rate, v = peak * Math.Cos(2 * Math.PI * hz * t) * Math.Exp(-t * 12);
            left[i] = (float)v; right[i] = (float)(v * 0.7);
        }
        return new AudioBuffer(Rate, [left, right]);
    }

    private ProjectSession Open()
    {
        var silence = new AudioBuffer(Rate, [new float[Rate * 16], new float[Rate * 16]]);
        var grid = new BeatGrid(Enumerable.Range(0, 33).Select(i => i * 0.5).ToList(), 4, [new TempoSegment(0, 32, 0.5, true, 0)], 16);
        var result = new DrumPipelineResult
        {
            Mix = silence, Beats = null!, MemberDrumStems = new Dictionary<string, AudioBuffer>(), DrumStem = silence,
            Kit = new StemSet([new("kick", silence)]), Alignment = new GridAlignment(grid, 0, 0, "test"),
            TranscribedHits = [], Timings = [],
        };
        var refine = new RefineFile
        {
            InstrumentLanes = [new() { Id = "kick", Type = "kick" }, new() { Id = "hat", Type = "hat" }],
            PlacedOnly = true, AudioHash = "test",
        };
        refine.LaneSamples["kick"] = [_kick];
        refine.LaneSamples["hat"] = [_hat];
        var p = ProjectSession.FromResult(Path.Combine(_folder, "song.wav"), _folder, result, refine, new StemCache(Path.Combine(_folder, "stems")));
        p.AddHits("kick", [1, 2]);
        p.AddHits("hat", [1, 3]);
        return p;
    }

    private static ChainDevice Limiter(double ceilingDb) => new("l1", NativeDevices.LimiterPath, "", "Limiter", "AHS",
        $"{{\"ceilingDb\":{ceilingDb.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"releaseMs\":60,\"lookaheadMs\":1.5}}");

    private static ChainDevice Gain(double db) => new("u1", NativeDevices.UtilityPath, "", "Utility", "AHS", $"{{\"gainDb\":{db.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"width\":1}}");

    private static void Chain(ProjectSession p, string key, params ChainDevice[] devices)
    {
        var chains = ChainEndpoints.Load(p);
        chains.Lanes[key] = new LaneChain([.. devices]);
        chains.Save(ChainEndpoints.PathOf(p));
    }

    private static List<OsuLayer> Layers(ProjectSession p, List<ApplyWarning>? notes = null) => OsuEndpoints.Layers(p, OsuEndpoints.SettingsOf(p), render: true, notes: notes ?? []);

    private static List<OsuLayer> At(List<OsuLayer> layers, double ms) => [.. layers.Where(l => l.TimesMs.Any(t => Math.Abs(t - ms) < 1))];

    /// <summary>What osu! plays at a time, against a hitnormal at 100 %: the files there, at their volumes and their slots' levels.</summary>
    private static AudioBuffer Heard(List<OsuLayer> layers, double ms) =>
        BusSums.Mix([.. At(layers, ms).Select(l => (AudioFile.Read(l.SamplePath), l.Volume * l.Hitsound.Level() / OsuVolume.Normal, 0.0))]);

    /// <summary>The two sounds together, the hat with what osu! plays its slot, a whistle or a clap, at.</summary>
    private AudioBuffer Sum(double kick, double hat) => BusSums.Mix([(AudioFile.Read(_kick), kick, 0), (AudioFile.Read(_hat), hat * OsuVolume.Clap / OsuVolume.Normal, 0)]);

    [Fact]
    public void Sounds_that_Mains_limiter_meets_together_become_one_file_and_the_others_stay_as_they_were()
    {
        var p = Open();
        Chain(p, MainTrack.Id, Limiter(-6));
        var notes = new List<ApplyWarning>();
        var layers = Layers(p, notes);
        var together = Assert.Single(At(layers, 1000));
        Assert.Equal((OsuSampleSet.Drum, OsuHitsound.Normal), (together.SampleSet, together.Hitsound));       // where the kick, its hitnormal, was
        Assert.True(BusSums.Difference(new Limiter(new(-6)).Process(Sum(1, 1)), Heard(layers, 1000)) < 1e-5);
        Assert.StartsWith("kick", Assert.Single(At(layers, 2000)).Name);        // alone the limiter does the same to it either way
        Assert.StartsWith("hat", Assert.Single(At(layers, 3000)).Name);
        Assert.Contains(notes, n => n.Code == "bus-sum" && n.Text.StartsWith("Main: Limiter works on") && n.Text.Contains("(1 file)"));
        // Again: the same files, nothing rendered anew.
        var stamp = File.GetLastWriteTimeUtc(together.SamplePath);
        Assert.Equal(together.SamplePath, Assert.Single(At(Layers(p), 1000)).SamplePath);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(together.SamplePath));
    }

    [Fact]
    public void A_track_turned_down_meets_the_groups_limiter_at_its_own_level_and_the_groups_and_Mains_faders_come_after()
    {
        var p = Open();
        TrackGroups.Save(p, [new("g1", "Drums", ["kick", "hat"])]);
        Chain(p, "group:g1", Limiter(-6));
        Chain(p, MainTrack.Id, Gain(3));
        // Positions: a box is heard squared.
        p.Refine.Levels = new() { ["kick"] = Math.Sqrt(0.5), ["group:g1"] = Math.Sqrt(0.7), [MainTrack.Id] = Math.Sqrt(0.8) };
        var layers = Layers(p);
        double after = 0.7 * 0.8 * Math.Pow(10, 3 / 20.0);
        AudioBuffer Expected(double kick, double hat) => BusSums.Mix([(new Limiter(new(-6)).Process(Sum(kick, hat)), after, 0)]);
        Assert.Single(At(layers, 1000));
        // The levels go into the limiter in whole dB (the export's level steps).
        Assert.True(BusSums.Difference(Expected(0.5, 1), Heard(layers, 1000)) < 2e-3);
        Assert.True(BusSums.Difference(Expected(0.5, 0), Heard(layers, 2000)) < 1e-4);
        Assert.True(BusSums.Difference(Expected(0, 1), Heard(layers, 3000)) < 1e-4);
    }

    [Theory]
    [InlineData("group:g1")]
    [InlineData(MainTrack.Id)]
    public void A_groups_volume_curve_goes_into_the_limiter_and_another_curve_makes_another_file(string bus)
    {
        var p = Open();
        TrackGroups.Save(p, [new("g1", "Drums", ["kick", "hat"])]);
        Chain(p, bus, Limiter(-6));
        string plain = Assert.Single(At(Layers(p), 1000)).SamplePath;
        void Curve(double volume) => AutomationEndpoints.Change(p, f => { f.Set("group:g1", AutomationParameter.Volume, new([new(0, volume)], 0)); return true; });
        Curve(70);
        var layers = Layers(p);
        var together = Assert.Single(At(layers, 1000));
        Assert.NotEqual(plain, together.SamplePath);
        // The levels go into the limiter in the export's level steps.
        Assert.True(BusSums.Difference(new Limiter(new(-6)).Process(Sum(0.7, 0.7)), Heard(layers, 1000)) < 5e-3);
        Curve(100);
        Assert.Equal(plain, Assert.Single(At(Layers(p), 1000)).SamplePath);
    }

    [Fact]
    public void Devices_that_treat_each_sound_alone_the_same_cost_no_file()
    {
        var p = Open();
        Chain(p, MainTrack.Id, Gain(-4));
        var notes = new List<ApplyWarning>();
        var layers = Layers(p, notes);
        Assert.Equal(2, layers.Count);
        Assert.Equal(2, At(layers, 1000).Count);
        Assert.DoesNotContain(notes, n => n.Code == "bus-sum");
    }

    [Fact]
    public void A_chain_is_measured_for_whether_it_reacts_to_the_sum()
    {
        static AudioBuffer Each(AudioBuffer a, Func<float[], int, float> f) =>
            new(a.SampleRate, [.. a.Channels.Select(c => Enumerable.Range(0, c.Length).Select(i => f(c, i)).ToArray())]);
        // An echo and a filter: linear.
        Assert.False(BusSums.ReactsToTheSum(a => Each(a, (c, i) => 0.5f * c[i] + (i > 0 ? 0.4f * c[i - 1] : 0) + (i > 900 ? 0.3f * c[i - 900] : 0)), Rate));
        Assert.True(BusSums.ReactsToTheSum(a => Each(a, (c, i) => (float)Math.Tanh(1.5 * c[i])), Rate));
        // A gate leaves loud sounds alone and closes on quiet ones.
        Assert.True(BusSums.ReactsToTheSum(a => a.Channels[0].Max() > 0.1 ? a : Each(a, (_, _) => 0), Rate));
        // A reverb that wanders a little: different every time, but not because of the sum.
        var random = new Random(5);
        Assert.False(BusSums.ReactsToTheSum(a =>
        {
            int at = 400 + random.Next(300);
            return Each(a, (c, i) => c[i] + (i > at ? 0.3f * c[i - at] : 0));
        }, Rate));
    }

    private static AudioBuffer Pan(AudioBuffer audio, double pan) => SampleBouncer.Render(audio, pan, 0);

    private static void Pan(ProjectSession p, string lane, double pan) => AutomationEndpoints.Change(p, f => { f.Set(lane, AutomationParameter.Pan, new AutomationCurve([new(0, pan)], 0)); return true; });

    [Fact]
    public void Panned_sounds_meet_Mains_devices_panned_together_and_alone()
    {
        var p = Open();
        ChainDevice mono = new("m1", NativeDevices.UtilityPath, "", "Utility", "AHS", "{\"mono\":true}");
        Chain(p, MainTrack.Id, mono, Limiter(-6));
        Pan(p, "kick", -0.5);
        Pan(p, "hat", 1);
        var layers = Layers(p);
        AudioBuffer Main(AudioBuffer audio) => ChainEndpoints.Renderer(null, "Main", ChainEndpoints.Read(p).Of(MainTrack.Id), ChainEndpoints.Rules(), _folder, [])(audio);
        AudioBuffer kick = Pan(AudioFile.Read(_kick), -0.5), hat = Pan(AudioFile.Read(_hat), 1);
        double level = OsuVolume.Clap / OsuVolume.Normal;
        Assert.Single(At(layers, 1000));
        Assert.True(BusSums.Difference(Main(BusSums.Mix([(kick, 1, 0), (hat, level, 0)])), Heard(layers, 1000)) < 1e-4);
        Assert.True(BusSums.Difference(Main(kick), Heard(layers, 2000)) < 1e-4);
        Assert.True(BusSums.Difference(Main(BusSums.Mix([(hat, level, 0)])), Heard(layers, 3000)) < 1e-4);
        // Alone, each is its own file: the limiter does the same to it there.
        Assert.StartsWith("kick", Assert.Single(At(layers, 2000)).Name);
        Assert.StartsWith("hat", Assert.Single(At(layers, 3000)).Name);
    }

    [Fact]
    public void An_answer_from_when_the_pan_came_last_does_not_count_for_a_panned_moment()
    {
        // At its own level the panned hat does not reach the limiter; its file, at full level, does.
        var p = Open();
        Chain(p, MainTrack.Id, Limiter(-6));
        Pan(p, "hat", -1);
        p.Refine.Levels = new() { ["hat"] = Math.Sqrt(0.5) };
        var alone = Assert.Single(At(Layers(p), 3000));
        Assert.StartsWith("Main", alone.Name);
        PackedSound.Delete(alone.SamplePath);
        File.WriteAllText(alone.SamplePath + ".apart", "");
        Assert.Equal(alone.SamplePath, Assert.Single(At(Layers(p), 3000)).SamplePath);
        // The clean-up leaves an answer that is in use, and one for a sound that is not panned is still the one it was.
        PackedSound.Delete(alone.SamplePath);
        var asked = OsuEndpoints.SoundsOf(p);
        string bounces = Path.Combine(OsuEndpoints.WorkFolder(p), SampleBouncer.Folder);
        Assert.All(Directory.GetFiles(bounces, "*.apart").Where(f => f != alone.SamplePath + ".apart"), f => Assert.Contains(f[..^".apart".Length], asked));
        Pan(p, "hat", 0);
        Layers(p);
        Assert.Contains(Directory.GetFiles(bounces, "sum-main-*.wav.apart"), f => !f.Contains("-pan"));
    }

    private static ChainDevice Effect(string path, params (string Key, double Value)[] set) =>
        new("e", path, "", NativeDevices.NameOf(path), "AHS", Effects.EffectSounds.State(AHS.Core.Effects.BuiltInEffect.Of(path)!, set));

    private bool Reacts(params ChainDevice[] devices) =>
        BusSums.ReactsToTheSum(ChainEndpoints.Renderer(null, "Main", new LaneChain([.. devices]), new RenderRules(Rate: Rate), _folder, []), Rate, shapes: true);

    [Fact]
    public void Saturator_transient_shaper_and_bitcrusher_work_on_the_sum()
    {
        foreach (var (drive, hard) in ((double, int)[])[(6, 0), (6, 1), (0, 0), (24, 0), (36, 1)]) Assert.True(Reacts(Effect("native:saturator", ("driveDb", drive), ("curve", hard))), $"drive {drive}");
        foreach (var (attack, sustain) in ((double, double)[])[(100, 0), (40, 0), (15, 0), (-40, 0), (-100, 0), (0, 100), (0, 40), (0, -40), (0, -100), (60, -60)])
            Assert.True(Reacts(Effect("native:transient", ("attack", attack), ("sustain", sustain))), $"attack {attack}, sustain {sustain}");
        foreach (var (bits, rate) in ((double, double)[])[(8, 12000), (4, 48000), (10, 48000), (1, 500)]) Assert.True(Reacts(Effect("native:bitcrusher", ("bits", bits), ("rateHz", rate))), $"{bits} bits");
        // Behind others, too.
        Assert.True(Reacts(Effect("native:eq", ("midDb", 6)), Effect("native:saturator"), Effect("native:reverb")));
    }

    [Fact]
    public void EQ_filter_and_reverb_stay_with_each_sound()
    {
        Assert.False(Reacts(Effect("native:eq")));
        Assert.False(Reacts(Effect("native:eq", ("lowCutHz", 300), ("lowDb", 15), ("midDb", -15), ("highDb", 15))));
        Assert.False(Reacts(Effect("native:filter")));
        for (int type = 0; type < 3; type++) Assert.False(Reacts(Effect("native:filter", ("type", type), ("cutoffHz", 700), ("resonance", 100))));
        Assert.False(Reacts(Effect("native:reverb")));
        Assert.False(Reacts(Effect("native:reverb", ("decayMs", 2000), ("size", 100), ("mix", 100), ("preDelayMs", 100))));
        // A transient shaper that nobody has turned yet does nothing to either.
        Assert.False(Reacts(Effect("native:transient")));
    }

    [Fact]
    public void A_reverbs_tail_is_in_a_moments_sum()
    {
        var p = Open();
        Chain(p, MainTrack.Id, Effect("native:reverb", ("mix", 40), ("decayMs", 900)), Limiter(-6));
        var layers = Layers(p);
        var together = Assert.Single(At(layers, 1000));
        var wanted = ChainEndpoints.Renderer(null, "Main", ChainEndpoints.Read(p).Of(MainTrack.Id), ChainEndpoints.Rules(), _folder, [])(Sum(1, 1));
        Assert.True(BusSums.Difference(wanted, Heard(layers, 1000)) < 1e-5);
        Assert.True(AudioFile.Read(together.SamplePath) is { } whole && whole.Length > 0.9 * whole.SampleRate, "the kick is 0.4 s long");
        // A reverb alone is baked into each sound: two files, and what is heard is the same.
        Chain(p, MainTrack.Id, Effect("native:reverb", ("mix", 40), ("decayMs", 900)));
        layers = Layers(p);
        Assert.Equal(2, At(layers, 1000).Count);
        wanted = ChainEndpoints.Renderer(null, "Main", ChainEndpoints.Read(p).Of(MainTrack.Id), ChainEndpoints.Rules(), _folder, [])(Sum(1, 1));
        Assert.True(BusSums.Difference(wanted, Heard(layers, 1000)) < 1e-5);
    }

    [Fact]
    public void The_shown_order_of_lanes_and_MIDI_tracks_is_the_exports_priority()
    {
        var p = Open();
        MidiTracks.SaveAll(p, [new MidiTrack("m1", "Lead", [])]);
        Assert.Equal([("kick", 0), ("hat", 1)], Layers(p).Select(l => (l.Name.Split(' ')[0], l.Priority)).Distinct().OrderBy(x => x.Priority));
        TrackOrder.Save(p, ["kick", "midi:m1", "hat"]);
        Assert.Equal([("kick", 0), ("hat", 2)], Layers(p).Select(l => (l.Name.Split(' ')[0], l.Priority)).Distinct().OrderBy(x => x.Priority));
    }
}
