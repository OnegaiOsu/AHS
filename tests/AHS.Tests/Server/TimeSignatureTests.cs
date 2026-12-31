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

/// <summary>Plug-ins in the export are told the song's time signature. The host is the stand-in, which writes it down.</summary>
public sealed class TimeSignatureTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ahs-signature-" + Guid.NewGuid().ToString("N"));
    private readonly PluginService _plugins = new() { HostExe = Path.Combine(AppContext.BaseDirectory, "AHS.StandInHost.exe") };

    public TimeSignatureTests() => Directory.CreateDirectory(_folder);

    public void Dispose() { _plugins.Dispose(); Directory.Delete(_folder, recursive: true); }

    private string Sample(string name, double hz, double peak)
    {
        string file = Path.Combine(_folder, name + ".wav");
        float[] x = [.. Enumerable.Range(0, 8820).Select(i => (float)(peak * Math.Cos(2 * Math.PI * hz * i / 44100) * Math.Exp(-i / 3000.0)))];
        AudioFile.WriteWav(file, new AudioBuffer(44100, [x, (float[])x.Clone()]));
        return file;
    }

    private ProjectSession Open(int beatsPerBar)
    {
        const int rate = 8000;
        var silence = new AudioBuffer(rate, [new float[rate * 16], new float[rate * 16]]);
        var grid = new BeatGrid(Enumerable.Range(0, 33).Select(i => i * 0.5).ToList(), beatsPerBar, [new TempoSegment(0, 32, 0.5, true, 0)], 16);
        var result = new DrumPipelineResult
        {
            Mix = silence, Beats = null!, MemberDrumStems = new Dictionary<string, AudioBuffer>(), DrumStem = silence,
            Kit = new StemSet([new("kick", silence)]), Alignment = new GridAlignment(grid, 0, 0, "test"),
            TranscribedHits = [], Timings = [],
        };
        var refine = new RefineFile { InstrumentLanes = [new() { Id = "kick", Type = "kick" }, new() { Id = "hat", Type = "hat" }], PlacedOnly = true, AudioHash = "test" };
        refine.LaneSamples["kick"] = [Sample("kick", 90, 0.8)];
        refine.LaneSamples["hat"] = [Sample("hat", 3000, 0.4)];
        string project = Path.Combine(_folder, "in" + beatsPerBar);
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

    private List<string> Rendered(ProjectSession p)
    {
        OsuEndpoints.Layers(p, OsuEndpoints.SettingsOf(p), render: true, _plugins);
        return StandInLog.Read(_folder);
    }

    [Fact]
    public void Effects_of_a_track_a_group_and_Main_follow_it()
    {
        var p = Open(3);
        TrackGroups.Save(p, [new("g1", "Drums", ["kick"])]);
        Chain(p, "kick", new([Plugin("trackfx")]));
        // The limiter works on the sum: the moments go through Main's plug-in too, not only each sound.
        ChainDevice limiter = new("l", NativeDevices.LimiterPath, "", "Limiter", "AHS", "{\"ceilingDb\":-6,\"releaseMs\":60,\"lookaheadMs\":1.5}");
        Chain(p, "group:g1", new([limiter, Plugin("groupfx")]));
        Chain(p, MainTrack.Id, new([limiter with { Id = "l2" }, Plugin("mainfx")]));
        var log = Rendered(p);
        Assert.Contains("effects trackfx in 3/4", log);
        Assert.DoesNotContain("effects trackfx", log);
        // Each sound, and each moment.
        Assert.Equal(1 + 2, log.Count(l => l == "effects groupfx in 3/4"));
        Assert.Equal(2 + 2, log.Count(l => l == "effects mainfx in 3/4"));
    }

    [Fact]
    public void A_drum_lanes_instrument_follows_it()
    {
        foreach (int beats in new[] { 3, 4 })
        {
            var p = Open(beats);
            Chain(p, "kick", new([]) { Instrument = Plugin("synth"), WarmupMs = 0 });
            Rendered(p);
        }
        Assert.Equal(["render with 0 loaded in 3/4", "render with 0 loaded"], StandInLog.Read(_folder).Where(l => l.StartsWith("render", StringComparison.Ordinal)));
    }

    [Fact]
    public void Sounds_of_a_song_in_four_keep_their_names()
    {
        string? Key(int beats)
        {
            var p = Open(beats);
            Chain(p, "kick", new([Plugin("trackfx")]));
            Chain(p, "hat", new([new("u", NativeDevices.UtilityPath, "", "Utility", "AHS", "{\"gainDb\":3}")]));
            Assert.DoesNotContain("|", new SoundNamer(p, null, []).ChainKeyAt("hat", 1, 0).Key);           // a built-in device has no use for it
            return new SoundNamer(p, null, []).ChainKeyAt("kick", 1, 0).Key;
        }
        Assert.EndsWith("|t120", Key(4));
        Assert.EndsWith("|t120/3", Key(3));
        string Note(int beats)
        {
            var p = Open(beats);
            Chain(p, "kick", new([]) { Instrument = Plugin("synth") });
            return Path.GetFileNameWithoutExtension(ChainEndpoints.NoteFile(p, null, "kick", render: false)!);
        }
        string four = Note(4);
        Assert.Equal(2, four.Count(c => c == '-'));               // its name, note and key, as ever
        Assert.StartsWith(four + "-", Note(3));
    }
}
