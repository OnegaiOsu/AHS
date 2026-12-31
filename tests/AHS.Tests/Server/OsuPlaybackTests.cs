using System.Globalization;
using AHS.Core.Audio;
using AHS.Core.Automation;
using AHS.Core.Beats;
using AHS.Core.Drums;
using AHS.Core.Pipeline;
using AHS.Core.Refinement;
using AHS.Core.Separation;
using AHS.Desktop.AppCheck;
using AHS.Osu;
using AHS.Osu.Effects;
using AHS.Plugins;
using AHS.Server;
using AHS.Server.Playback;
using AHS.Tests.Osu;

namespace AHS.Tests.Server;

/// <summary>
/// What AHS plays against what osu! plays of the map it exports: the arrangement rendered by the plug-in host, and the written
/// difficulty with its files put together by the rules measured from recorded plays.
/// </summary>
public sealed class OsuPlaybackTests : IDisposable
{
    private const int Rate = 44100;
    private const string Difficulty = "A - T (c) [Normal].osu";
    private const double Seconds = 16;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ahs-osuplay-" + Guid.NewGuid().ToString("N"));
    private readonly PluginService _plugins = new() { HostExe = Host() };
    private string Osu => Path.Combine(_root, "osu!");
    private string Mapset => Path.Combine(Osu, "Songs", "1 Made up");
    private string Project => Path.Combine(_root, "project");
    private string In(string name) => Path.Combine(Mapset, name);

    /// <summary>The plug-in host as it was built last.</summary>
    private static string Host()
    {
        string? folder = AppContext.BaseDirectory;
        while (folder is not null && !File.Exists(Path.Combine(folder, "AHS.sln"))) folder = Path.GetDirectoryName(folder);
        return Directory.GetFiles(Path.Combine(folder!, "src", "AHS.PluginHost", "bin"), "AHS.PluginHost.exe", SearchOption.AllDirectories)
            .MaxBy(f => File.GetLastWriteTimeUtc(Path.ChangeExtension(f, ".dll")))!;
    }

    public OsuPlaybackTests()
    {
        Directory.CreateDirectory(Mapset);
        Directory.CreateDirectory(Project);
        File.WriteAllText(Path.Combine(Osu, "osu!.exe"), "");
        File.WriteAllText(Path.Combine(Osu, $"osu!.{Environment.UserName}.cfg"), "Skin = Mine\r\nSkinSamples = 1\r\n");
        string skin = Directory.CreateDirectory(Path.Combine(Osu, "Skins", "Mine")).FullName;
        AudioFile.WriteWav(Path.Combine(skin, "soft-hitnormal.wav"), Burst(500, 0.5));
        AudioFile.WriteWav(Path.Combine(skin, "normal-hitnormal.wav"), Burst(700, 0.5));
        File.WriteAllText(In(Difficulty), $"""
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
            0,500,4,2,0,70,1,0
            8000,-100,4,1,0,70,0,0

            [HitObjects]
            {string.Join("\n", Enumerable.Range(2, 56).Select(i => $"256,192,{i * 250},1,0,0:0:0:0:"))}

            """.ReplaceLineEndings("\r\n"));
    }

    public void Dispose() { _plugins.Dispose(); Directory.Delete(_root, recursive: true); }

    private static AudioBuffer Burst(double hz, double peak)
    {
        var x = Enumerable.Range(0, Rate / 5).Select(i => (float)(peak * Math.Sin(2 * Math.PI * hz * (i + 1) / Rate) * Math.Exp(-i * 25.0 / Rate))).ToArray();
        return new AudioBuffer(Rate, [x, (float[])x.Clone()]);
    }

    /// <summary>Four lanes, one on each of osu!'s slots, with boxes and a volume curve of their own.</summary>
    private ProjectSession Made()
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
            InstrumentLanes = [new() { Id = "kick", Type = "kick" }, new() { Id = "snare", Type = "snare" }, new() { Id = "hat", Type = "hat" }, new() { Id = "crash", Type = "crash" }],
            PlacedOnly = true, AudioHash = "test", FormatVersion = ProjectFormat.Current,
        };
        foreach (var (lane, hz, peak) in new[] { ("kick", 90.0, 0.7), ("snare", 1500, 0.5), ("hat", 6000, 0.4), ("crash", 3000, 0.4) })
        {
            string file = Path.Combine(_root, lane + ".wav");
            AudioFile.WriteWav(file, Burst(hz, peak));
            refine.LaneSamples[lane] = [file];
        }
        double Box(double db) => Math.Pow(10, db / 40);          // heard squared
        refine.Levels = new() { ["snare"] = Box(-3), ["hat"] = Box(-9), ["crash"] = Box(3), ["group:g1"] = Box(-2), [MainTrack.Id] = Box(-1.5) };
        var p = ProjectSession.FromResult(Path.Combine(_root, "song.wav"), Project, result, refine, new StemCache(Path.Combine(_root, "stems")));
        double[] Every(double from, double step) => [.. Enumerable.Range(0, 100).Select(i => from + i * step).TakeWhile(t => t < 14)];
        p.AddHits("kick", Every(0.5, 1));
        p.AddHits("snare", Every(1, 1));
        p.AddHits("hat", Every(0.75, 0.5));
        p.AddHits("crash", [2, 6.5, 10.25]);
        TrackGroups.Save(p, [new("g1", "Cymbals", ["hat", "crash"])]);
        AutomationEndpoints.Change(p, f =>
        {
            f.Set("snare", AutomationParameter.Volume, new AutomationCurve([new(0, 100), new(6, 100), new(7, 30), new(9, 3), new(10, 100)], 0));
            return true;
        });
        var settings = OsuEndpoints.SettingsOf(p);
        OsuEndpoints.SetSettings(p, settings with
        {
            SongsFolder = Path.GetDirectoryName(Mapset), MapsetFolder = Mapset, Difficulties = [Difficulty],
            Slots = new() { ["kick"] = new(OsuSampleSet.Drum, OsuHitsound.Normal), ["snare"] = new(OsuSampleSet.Soft, OsuHitsound.Clap),
                            ["hat"] = new(OsuSampleSet.Soft, OsuHitsound.Whistle), ["crash"] = new(OsuSampleSet.Soft, OsuHitsound.Finish) },
        });
        return p;
    }

    /// <summary>The written difficulty as osu! plays it: every hit's files at their line's volume (never under 8 %) and their slot's level, in whole percents.</summary>
    private float[] Played(Dictionary<int, (double Percent, string Files)> what)
    {
        var sum = new float[(int)(Seconds * Rate)];
        string[] lines = File.ReadAllLines(In(Difficulty));
        IEnumerable<string[]> Part(string name) => lines.SkipWhile(l => l != name).Skip(1).TakeWhile(l => l.Length > 0).Select(l => l.Split(','));
        double Number(string s) => double.Parse(s, CultureInfo.InvariantCulture);
        string Set(string s) => s switch { "1" => "normal", "2" => "soft", _ => "drum" };
        var points = Part("[TimingPoints]").ToList();
        foreach (string[] hit in Part("[HitObjects]"))
        {
            double time = Number(hit[2]);
            string[] line = points.Last(l => Number(l[0]) <= time + 1), own = hit[^1].Split(':');
            string set = Set(own[0] == "0" ? line[3] : own[0]), added = own[1] == "0" ? set : Set(own[1]);
            int index = int.Parse(own[2] != "0" ? own[2] : line[4]), sounds = int.Parse(hit[4]);
            double percent = Number(own[3] != "0" ? own[3] : line[5]);
            void Play(string name, double slot)
            {
                string file = In($"{name}{(index > 1 ? index : "")}.wav");
                if (index == 0 || !File.Exists(file)) file = Path.Combine(Osu, "Skins", "Mine", name + ".wav");
                Assert.True(File.Exists(file), $"{name} at {time} ms");
                float gain = (float)(Math.Floor(Math.Max(8, percent) * slot + 1e-9) / 100);
                float[] x = AudioFile.Read(file).Channels[0];
                what[(int)time] = (Math.Max(8, percent), what.GetValueOrDefault((int)time).Files + $"  {Path.GetFileName(file)} ({x.Max(Math.Abs):0.0000}) at {percent} % x {slot}");
                for (int i = 0, at = (int)Math.Round(time / 1000 * Rate); i < x.Length; i++) sum[at + i] += x[i] * gain;
            }
            Play($"{set}-hitnormal", 0.80);
            if ((sounds & 2) != 0) Play($"{added}-hitwhistle", 0.85);
            if ((sounds & 4) != 0) Play($"{added}-hitfinish", 1.00);
            if ((sounds & 8) != 0) Play($"{added}-hitclap", 0.85);
        }
        return sum;
    }

    /// <summary>The project as AHS plays it, without the song and the limiter.</summary>
    private float[] Live(ProjectSession p)
    {
        var levels = p.Refine.Levels!.ToDictionary(l => l.Key, l => l.Value * l.Value);
        var mix = new MixState("pattern", null, false, 1, 0, levels[MainTrack.Id], [], levels, [], null);
        var arrangement = new ArrangementBuilder(p, mix, Rate, ChainEndpoints.Read(p), AutomationEndpoints.Read(p)).Build();
        string file = Path.Combine(_root, "live.wav");
        _plugins.Host.CallAsync(Ops.LiveRender, new LiveRenderArgs(arrangement, NativeEngine.LiveMixOf(p, mix, limit: false), 0, Seconds, file, SampleRate: Rate), TimeSpan.FromSeconds(60)).GetAwaiter().GetResult();
        return AudioFile.Read(file).Channels[0];
    }

    public static TheoryData<string> Cases => new() { "as it is", "with a limiter on the group", "with the project's own hitnormal" };

    [Theory, MemberData(nameof(Cases))]
    public async Task Every_moment_is_as_loud_as_osu_plays_it(string how)
    {
        var p = Made();
        if (how.Contains("limiter"))
        {
            var chains = ChainEndpoints.Load(p);
            chains.Lanes["group:g1"] = new LaneChain([new("l1", NativeDevices.LimiterPath, "", "Limiter", "AHS", """{"ceilingDb":-14,"releaseMs":60,"lookaheadMs":1.5}""")]);
            chains.Save(ChainEndpoints.PathOf(p));
        }
        if (how.Contains("own"))
        {
            string own = Path.Combine(_root, "own.wav");
            AudioFile.WriteWav(own, Burst(300, 0.6));
            OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p) with { Hitnormal = new(own, 0.7) });
        }
        float[] live = await Task.Run(() => Live(p));
        OsuEndpoints.DryRun(p, _plugins);
        OsuEndpoints.Write(p);
        var what = new Dictionary<int, (double Percent, string Files)>();
        float[] osu = Played(what);
        var apart = new List<double>();
        for (int i = 2; i < 56; i++)
        {
            double Level(float[] x) => 10 * Math.Log10(x.Skip(i * Rate / 4).Take(Rate / 5).Sum(v => (double)v * v) + 1e-12);
            double difference = Level(live) - Level(osu);
            // The files are in steps of 1 dB, a line is a whole percent, and osu! rounds what it plays down to one: 1 dB at the quietest line, next to nothing at 100 %.
            var (percent, files) = what[i * 250];
            double steps = 0.6 + 20 * Math.Log10((percent + 0.5) / (Math.Floor(percent * 0.8) / 0.8));
            Assert.True(Math.Abs(difference) < steps, $"{how}: at {i * 250} ms AHS is {difference:+0.0;-0.0} dB beside osu!, which plays{files}");
            apart.Add(difference);
        }
        Assert.InRange(apart.Average(), -0.35, 0.35);
        // The sounds are the same ones, at the same places.
        var off = Enumerable.Range(2, 54).Select(i => (At: i * 250, Off: Enumerable.Range(i * Rate / 4, Rate / 4).Sum(k => Math.Pow(live[k] - osu[k], 2)), All: Enumerable.Range(i * Rate / 4, Rate / 4).Sum(k => Math.Pow(osu[k], 2)))).ToList();
        double whole = 10 * Math.Log10(off.Sum(x => x.Off) / off.Sum(x => x.All));
        Assert.True(whole < -25, $"{how}: the difference is {whole:0.0} dB under what osu! plays; most of it at"
            + string.Concat(off.OrderByDescending(x => x.Off).Take(8).Select(x => $"\n{x.At} ms, {10 * Math.Log10(x.Off / x.All):0.0} dB:{what[x.At].Files}")));
    }

    [Fact]
    public async Task Each_track_alone_sounds_the_same_played_and_exported()
    {
        var p = Made();
        var rows = await Task.Run(() => LiveCompare.Compare(p, _plugins, 0, 15));
        Assert.Equal(["crash", "hat", "kick", "snare"], rows.Select(r => r.Lane).Order());
        Assert.All(rows, r =>
        {
            Assert.True(r.ExportDb > -80, r.ToString());
            Assert.InRange(r.LevelDifferenceDb, -0.1, 0.1);
            Assert.True(r.ResidualDb < -40, r.ToString());
        });
    }

    private static ChainDevice Utility(double width = 1, bool mono = false) =>
        new("u" + Guid.NewGuid().ToString("N")[..6], NativeDevices.UtilityPath, "", "Utility", "AHS", FormattableString.Invariant($"{{\"gainDb\":0,\"width\":{width},\"mono\":{(mono ? "true" : "false")}}}"));

    /// <summary>Regression: the export panned a sound after its group's and Main's devices, playback before them.</summary>
    [Theory]
    [InlineData("mono on the group")]
    [InlineData("width on the group")]
    [InlineData("mono on Main")]
    [InlineData("width on Main")]
    [InlineData("a device on the track, mono on the group and width on Main")]
    public async Task A_panned_track_goes_through_the_groups_and_Mains_devices_as_it_is_heard(string how)
    {
        var p = Made();
        var chains = ChainEndpoints.Load(p);
        void On(string key, ChainDevice device) => chains.Lanes[key] = new LaneChain([device]);
        if (how.Contains("mono on the group")) On("group:g1", Utility(mono: true));
        if (how.Contains("width on the group")) On("group:g1", Utility(width: 2));
        if (how.Contains("mono on Main")) On(MainTrack.Id, Utility(mono: true));
        if (how.Contains("width on Main")) On(MainTrack.Id, Utility(width: 1.7));
        if (how.Contains("on the track")) On("hat", Utility(width: 0.4));
        chains.Save(ChainEndpoints.PathOf(p));
        AutomationEndpoints.Change(p, f =>
        {
            foreach (var (lane, pan) in new[] { ("hat", -0.6), ("crash", 0.5), ("kick", 0.8), (MainTrack.Id, 0.1) }) f.Set(lane, AutomationParameter.Pan, new AutomationCurve([new(0, pan)], 0));
            return true;
        });
        var rows = await Task.Run(() => LiveCompare.Compare(p, _plugins, 0, 15));
        Assert.Equal(4, rows.Count);
        Assert.All(rows, r =>
        {
            Assert.InRange(r.LevelDifferenceDb, -0.1, 0.1);
            Assert.True(r.ResidualDb < -40, r.ToString());
        });
    }
}
