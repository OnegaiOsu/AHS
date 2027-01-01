using AHS.Core.Audio;
using AHS.Core.Automation;
using AHS.Core.Beats;
using AHS.Core.Drums;
using AHS.Core.Effects;
using AHS.Core.Pipeline;
using AHS.Core.Refinement;
using AHS.Core.Separation;
using AHS.Osu;
using AHS.Osu.Effects;
using AHS.Plugins;
using AHS.Server;
using AHS.Tests.Effects;

namespace AHS.Tests.Server;

/// <summary>The built-in effects in the export: their tails, what comes after them, and which rendered sounds are used again.</summary>
public sealed class EffectExportTests : IDisposable
{
    private const string Reverb = "native:reverb", Eq = "native:eq", Saturator = "native:saturator";
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ahs-effects-" + Guid.NewGuid().ToString("N"));
    private readonly string _snare;

    public EffectExportTests()
    {
        Directory.CreateDirectory(_folder);
        _snare = Path.Combine(_folder, "snare.wav");
        AudioFile.WriteWav(_snare, new AudioBuffer(44100, EffectSounds.Snare(44100)));
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static ChainDevice Device(string id, string path, params (string Key, double Value)[] set) =>
        new(id, path, "", NativeDevices.NameOf(path), "AHS", BuiltInEffect.Of(path) is { } kind ? EffectSounds.State(kind, set) : NativeDevices.DefaultState(path));

    private AudioBuffer Render(RenderRules rules, List<ApplyWarning> notes, IReadOnlyList<DeviceMotion>? automation, params ChainDevice[] devices) =>
        ChainEndpoints.Renderer(null, "Snare", new LaneChain([.. devices]), rules, _folder, notes, automation)(AudioFile.Read(_snare));

    private ProjectSession Open()
    {
        const int rate = 8000;
        var silence = new AudioBuffer(rate, [new float[rate * 16], new float[rate * 16]]);
        var grid = new BeatGrid(Enumerable.Range(0, 33).Select(i => i * 0.5).ToList(), 4, [new TempoSegment(0, 32, 0.5, true, 0)], 16);
        var result = new DrumPipelineResult
        {
            Mix = silence, Beats = null!, MemberDrumStems = new Dictionary<string, AudioBuffer>(), DrumStem = silence,
            Kit = new StemSet([new("snare", silence)]), Alignment = new GridAlignment(grid, 0, 0, "test"),
            TranscribedHits = [], Timings = [],
        };
        var refine = new RefineFile { InstrumentLanes = [new() { Id = "snare", Type = "snare" }], PlacedOnly = true, AudioHash = "test" };
        refine.LaneSamples["snare"] = [_snare];
        var p = ProjectSession.FromResult(Path.Combine(_folder, "song.wav"), _folder, result, refine, new StemCache(Path.Combine(_folder, "stems")));
        p.AddHits("snare", [1, 3]);
        return p;
    }

    private static void Chain(ProjectSession p, string key, params ChainDevice[] devices)
    {
        var chains = ChainEndpoints.Load(p);
        chains.Lanes[key] = new LaneChain([.. devices]);
        chains.Save(ChainEndpoints.PathOf(p));
    }

    [Fact]
    public void An_effect_runs_at_playbacks_rate_and_one_that_changes_nothing_leaves_the_sound_as_it_is()
    {
        var rules = new RenderRules(Rate: 48000);
        var output = Render(rules, [], null, Device("a", Saturator));
        Assert.Equal(48000, output.SampleRate);
        Assert.Equal(new StreamedEffect(BuiltInEffect.Of(Saturator)!, "").Process(Resampler.Resample(AudioFile.Read(_snare), 48000)).Channels[0], output.Channels[0]);
        var plain = AudioFile.Read(_snare);
        var same = Render(rules, [], null, Device("a", Eq));
        Assert.Equal(44100, same.SampleRate);
        Assert.Equal(plain.Channels[0], same.Channels[0]);
    }

    [Fact]
    public void A_reverbs_tail_goes_through_what_comes_after_it()
    {
        var rules = new RenderRules();
        ChainDevice reverb = Device("r", Reverb, ("mix", 40)), down = Device("e", Eq, ("lowDb", -15), ("midDb", -15), ("midWidth", 4), ("highDb", -15));
        var alone = Render(rules, [], null, reverb);
        var after = Render(rules, [], null, reverb, down);
        int from = 24000;
        Assert.InRange(EffectSounds.Db(EffectSounds.Rms(after.Channels[0].AsSpan(from, 4000)) / EffectSounds.Rms(alone.Channels[0].AsSpan(from, 4000))), -40, -6);
        // EQ, saturator, reverb, limiter: one after the other as each does it by itself.
        ChainDevice[] four = [Device("1", Eq, ("midDb", 9)), Device("2", Saturator, ("driveDb", 20)), Device("3", Reverb), Device("4", NativeDevices.LimiterPath)];
        var whole = Render(rules, [], null, four);
        var step = AudioFile.Read(_snare);
        foreach (var d in four) step = ChainEndpoints.Renderer(null, "", new LaneChain([d]), rules, _folder, [])(step);
        Assert.Equal(step.Channels[0], whole.Channels[0]);
        Assert.True(EffectSounds.Peak(whole.Channels) <= Math.Pow(10, -0.3 / 20) + 1e-6);
        Assert.True(whole.Length > 48000 / 2);
    }

    [Fact]
    public void A_tail_that_is_cut_at_the_cap_is_told()
    {
        var notes = new List<ApplyWarning>();
        var loud = Device("r", Reverb, ("mix", 80), ("decayMs", 2000));
        Assert.Equal(0.35 + 0.5, Render(new RenderRules(CapSeconds: 0.5), notes, null, loud) is var cut ? cut.Length / 48000.0 : 0, 2);
        Assert.Equal("Snare: Short reverb rings longer than 0.5 s and is cut there (Settings > Plug-ins).", Assert.Single(notes).Text);
        notes.Clear();
        Assert.True(Render(new RenderRules(), notes, null, loud).Length > 2 * 48000);
        Assert.Empty(notes);
    }

    [Fact]
    public void A_control_moves_while_the_sound_plays()
    {
        // The filter closes after a tenth of a second.
        var filter = Device("f", "native:filter", ("cutoffHz", 20000));
        var output = Render(new RenderRules(), [], [new DeviceMotion("f:1", 1, [(0, 1), (0.1, 0.2)])], filter);
        var open = Render(new RenderRules(), [], [new DeviceMotion("f:1", 1, [])], filter);
        Assert.Equal(open.Channels[0][..4800], output.Channels[0][..4800]);
        Assert.True(EffectSounds.Rms(output.Channels[0].AsSpan(6000, 2000)) < 0.3 * EffectSounds.Rms(open.Channels[0].AsSpan(6000, 2000)));
    }

    [Fact]
    public void A_rendered_sound_is_used_again_only_with_the_same_settings_rate_and_tail_limit()
    {
        var rules = new RenderRules();
        LaneChain Of(params ChainDevice[] devices) => new([.. devices]);
        string key = Of(Device("r", Reverb)).Key(rules)!;
        Assert.Equal(key, Of(Device("other", Reverb)).Key(rules));
        string?[] others = [Of(Device("r", Reverb, ("mix", 21))).Key(rules), Of(Device("r", Reverb)).Key(rules with { CapSeconds = 2 }), Of(Device("r", Reverb)).Key(rules with { Rate = 44100 }), Of(Device("e", Eq)).Key(rules)];
        Assert.Equal(4, others.Append(key).Distinct().Count() - 1);
        // What was rendered through Utility before is still found; the Limiter sounds different since 0.2.4, so that is rendered again.
        ChainDevice utility = new("u", NativeDevices.UtilityPath, "", "Utility", "AHS", "{\"gainDb\":3,\"width\":1,\"mono\":false,\"invertLeft\":false,\"invertRight\":false}"),
                    limiter = new("l", NativeDevices.LimiterPath, "", "Limiter", "AHS", "{\"ceilingDb\":-1,\"releaseMs\":60,\"lookaheadMs\":1.5}");
        Assert.Equal("f01427fa0da9", Of(utility).Key(rules));
        Assert.NotEqual("c5cab3950c2a", Of(utility, limiter).Key(rules));
    }

    [Fact]
    public void An_automated_sound_with_a_reverb_carries_the_automation_through_its_tail()
    {
        var p = Open();
        var reverb = Device("r", Reverb, ("decayMs", 900));
        Chain(p, "snare", reverb, Device("f", "native:filter"));
        // The filter closes half a second after each hit, when only the reverb sounds.
        AutomationEndpoints.Change(p, file => { file.SetDevice("snare", "f:1", new DeviceCurve([new(1.5, 0.9, true), new(1.51, 0.2, true), new(3.4, 0.9, true)], 0, "Filter: Cutoff", 0.9)); return true; });
        var sounds = new SoundNamer(p, null, []);
        Assert.Equal(1.2, sounds.Rings("snare"), 6);
        var (key, motions) = sounds.ChainKeyAt("snare", 1, 0.35);
        Assert.Equal(2, Assert.Single(motions).Moves.Count);
        Assert.NotEqual(key, sounds.ChainKeyAt("snare", 2, 0.35).Key);
        // Without the reverb nothing sounds then: the hit is the one it always was.
        Chain(p, "snare", Device("f", "native:filter"));
        Assert.Empty(Assert.Single(new SoundNamer(p, null, []).ChainKeyAt("snare", 1, 0.35).Automation).Moves);
    }

    [Fact]
    public void A_length_limit_counts_the_tail()
    {
        var p = Open();
        Chain(p, "snare", Device("r", Reverb));
        var settings = OsuEndpoints.SettingsOf(p) with { Limits = new() { ["snare"] = 0.5 } };
        var layer = Assert.Single(OsuEndpoints.Layers(p, settings, render: true));
        Assert.Equal(0.5, AudioFile.Read(layer.SamplePath) is var cut ? cut.Length / (double)cut.SampleRate : 0, 3);
        Assert.True(AudioFile.Read(layer.Uncut!) is { } whole && whole.Length > 0.6 * whole.SampleRate);
    }
}
