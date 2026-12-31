using AHS.Core.Audio;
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

namespace AHS.Tests.Server;

/// <summary>A plug-in that gives broken sound is named in the export, also when the sound was rendered before. The host is the stand-in.</summary>
public sealed class BrokenPluginTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ahs-broken-" + Guid.NewGuid().ToString("N"));
    private readonly PluginService _plugins = new() { HostExe = Path.Combine(AppContext.BaseDirectory, "AHS.StandInHost.exe") };

    public BrokenPluginTests() => Directory.CreateDirectory(_folder);

    public void Dispose() { _plugins.Dispose(); Directory.Delete(_folder, recursive: true); }

    private string Sample(string name, double hz, double peak)
    {
        string file = Path.Combine(_folder, name + ".wav");
        float[] x = [.. Enumerable.Range(0, 8820).Select(i => (float)(peak * Math.Cos(2 * Math.PI * hz * i / 44100) * Math.Exp(-i / 3000.0)))];
        AudioFile.WriteWav(file, new AudioBuffer(44100, [x, (float[])x.Clone()]));
        return file;
    }

    private ProjectSession Open()
    {
        const int rate = 8000;
        var silence = new AudioBuffer(rate, [new float[rate * 16], new float[rate * 16]]);
        var grid = new BeatGrid(Enumerable.Range(0, 33).Select(i => i * 0.5).ToList(), 4, [new TempoSegment(0, 32, 0.5, true, 0)], 16);
        var result = new DrumPipelineResult
        {
            Mix = silence, Beats = null!, MemberDrumStems = new Dictionary<string, AudioBuffer>(), DrumStem = silence,
            Kit = new StemSet([new("kick", silence)]), Alignment = new GridAlignment(grid, 0, 0, "test"),
            TranscribedHits = [], Timings = [],
        };
        var refine = new RefineFile { InstrumentLanes = [new() { Id = "kick", Type = "kick" }, new() { Id = "hat", Type = "hat" }], PlacedOnly = true, AudioHash = "test" };
        refine.LaneSamples["kick"] = [Sample("kick", 90, 0.8)];
        refine.LaneSamples["hat"] = [Sample("hat", 3000, 0.4)];
        string project = Path.Combine(_folder, "in");
        Directory.CreateDirectory(project);
        var p = ProjectSession.FromResult(Path.Combine(_folder, "song.wav"), project, result, refine, new StemCache(Path.Combine(_folder, "stems")));
        p.AddHits("kick", [1, 2]);
        p.AddHits("hat", [1]);
        return p;
    }

    private ChainDevice Plugin(string name)
    {
        string file = Path.Combine(_folder, name + ".vst3");
        if (!File.Exists(file)) File.WriteAllText(file, "");
        return new(name, file, "c", name, "", "Sw==");
    }

    private static void Chain(ProjectSession p, string key, LaneChain chain)
    {
        var chains = ChainEndpoints.Load(p);
        chains.Lanes[key] = chain;
        chains.Save(ChainEndpoints.PathOf(p));
    }

    /// <summary>What the export says about broken sound, once each.</summary>
    private List<string> Said(ProjectSession p)
    {
        var notes = new List<ApplyWarning>();
        OsuEndpoints.Layers(p, OsuEndpoints.SettingsOf(p), render: true, _plugins, notes);
        var said = notes.Where(n => n.Code is "plugin-broken" or "sample-broken").ToList();
        Assert.All(said, n => Assert.False(n.Note));
        return [.. said.Select(n => n.Text).Distinct().Order()];
    }

    private static string Bounces(ProjectSession p) => Path.Combine(OsuEndpoints.WorkFolder(p), SampleBouncer.Folder);
    private static string[] Marks(ProjectSession p) => Directory.GetFiles(Bounces(p), "*.broken", SearchOption.AllDirectories);

    /// <summary>The rendered sounds go, their marks stay: they are rendered again.</summary>
    private static void Again(ProjectSession p)
    {
        foreach (string file in Directory.GetFiles(Bounces(p), "*", SearchOption.AllDirectories)) if (!file.EndsWith(".broken", StringComparison.Ordinal)) File.Delete(file);
    }

    [Fact]
    public void It_is_named_with_its_track_every_time_until_the_sound_comes_out_whole()
    {
        var p = Open();
        MidiTracks.SaveAll(p, [new MidiTrack("m1", "Lead", [new MidiClip("c1", 0, 4, [new MidiNote(0, 0.2, 64, 0.8), new MidiNote(2, 0.2, 66, 0.8)])])]);
        string lead = MidiTracks.Read(p).Tracks.Single().Lane;
        Chain(p, "kick", new([Plugin("fine"), Plugin("illfx")]));
        Chain(p, "hat", new([]) { Instrument = Plugin("illdrum"), WarmupMs = 0 });
        Chain(p, lead, new([]) { Instrument = Plugin("illsynth"), WarmupMs = 0 });
        string kick = TrackNames.Of(p, "kick"), hat = TrackNames.Of(p, "hat");
        string[] wanted = [.. new[] { $"{kick}: illfx gave broken sound. It is silent there.", $"{hat}: illdrum gave broken sound. It is silent there.", "Lead: illsynth gave broken sound. It is silent there." }.Order()];
        Assert.Equal(wanted, Said(p));
        int rendered = StandInLog.Read(_folder).Count;
        // Nothing is rendered now, and it is said all the same: under the track's name of today.
        MidiTracks.SaveAll(p, [MidiTracks.Load(p).Tracks.Single() with { Name = "Bells" }]);
        Assert.Equal([.. wanted.Select(w => w.Replace("Lead:", "Bells:")).Order()], Said(p));
        Assert.Equal(rendered, StandInLog.Read(_folder).Count);
        Assert.NotEmpty(Marks(p));
        // Rendered again, and whole: the marks go.
        foreach (string plugin in new[] { "illfx", "illdrum", "illsynth" }) File.WriteAllText(Path.Combine(_folder, plugin + ".vst3.mended"), "");
        Again(p);
        Assert.Empty(Said(p));
        Assert.Empty(Marks(p));
        Assert.Empty(Said(p));
    }

    [Fact]
    public void One_on_Main_that_hears_a_moments_sounds_together_is_named_too()
    {
        var p = Open();
        ChainDevice limiter = new("l", NativeDevices.LimiterPath, "", "Limiter", "AHS", "{\"ceilingDb\":-6,\"releaseMs\":60,\"lookaheadMs\":1.5}");
        Chain(p, MainTrack.Id, new([limiter, Plugin("illmain")]));
        var first = Said(p);
        Assert.Contains("Main: illmain gave broken sound. It is silent there.", first);
        Assert.Equal(first, Said(p));
        Assert.Contains(Marks(p), m => Path.GetFileName(m).StartsWith("sum-", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(_folder, "illmain.vst3.mended"), "");
        Again(p);
        Assert.Empty(Said(p));
        Assert.Empty(Marks(p));
    }

    [Fact]
    public void A_broken_sample_is_not_put_on_the_plugin()
    {
        var p = Open();
        float[] x = [.. Enumerable.Range(0, 8820).Select(i => i == 4000 ? float.NaN : 0.3f)];
        AudioFile.WriteWav(p.LaneSamples("kick").Files.Single(), new AudioBuffer(44100, [x, x]));
        Chain(p, "kick", new([Plugin("fine")]));
        string wanted = $"{TrackNames.Of(p, "kick")}: its sound is broken before the first device. It is silent there.";
        Assert.Equal([wanted], Said(p));
        Assert.Equal([wanted], Said(p));
    }
}
