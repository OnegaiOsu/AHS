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

namespace AHS.Tests.Server;

/// <summary>Playback and the osu! export of the same project: the export is the reference, playback must play what it writes.</summary>
[Collection("The folder of playback's files")]
public sealed class ParityTests : IDisposable
{
    private const int Rate = 44100;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ahs-parity-" + Guid.NewGuid().ToString("N"));
    private readonly string _kick, _hat;

    public ParityTests()
    {
        Directory.CreateDirectory(_folder);
        _kick = Path.Combine(_folder, "kick.wav");
        _hat = Path.Combine(_folder, "hat.wav");
        AudioFile.WriteWav(_kick, Burst(90, 0.4, 0.8));
        AudioFile.WriteWav(_hat, Burst(3000, 0.15, 0.5));
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static AudioBuffer Burst(double hz, double seconds, double peak, double silence = 0)
    {
        int lead = (int)(silence * Rate), n = lead + (int)(seconds * Rate);
        var left = new float[n]; var right = new float[n];
        for (int i = lead; i < n; i++)
        {
            double t = (i - lead) / (double)Rate, v = peak * Math.Cos(2 * Math.PI * hz * t) * Math.Exp(-t * 12);
            left[i] = (float)v; right[i] = (float)(v * 0.7);
        }
        return new AudioBuffer(Rate, [left, right]);
    }

    private ProjectSession Open(Action<RefineFile>? saved = null)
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
        saved?.Invoke(refine);
        return ProjectSession.FromResult(Path.Combine(_folder, "song.wav"), _folder, result, refine, new StemCache(Path.Combine(_folder, "stems")));
    }

    private static readonly MixState Pattern = new("pattern", null, false, 1, 0, 1, [], [], [], null);

    private static (LiveArrangement Arrangement, ArrangementBuilder Builder) Live(ProjectSession p, bool dragging = false)
    {
        var builder = new ArrangementBuilder(p, Pattern, Rate, ChainEndpoints.Read(p), AutomationEndpoints.Read(p)) { Dragging = dragging };
        return (builder.Build(), builder);
    }

    /// <summary>The arrangement as the mixer plays it when no lane has devices of its own: each voice at its gain, its lane's level and pan.</summary>
    private static float[][] Play(LiveArrangement a, string lane, double seconds)
    {
        int n = (int)(seconds * Rate), index = a.Lanes.FindIndex(l => l.Id == lane);
        float[][] sum = [new float[n], new float[n]];
        foreach (var h in a.Hits.Where(h => h.Lane == index && h.Sample is not null))
        {
            var audio = AudioFile.Read(h.Sample!).ToStereo();
            int end = h.End > 0 ? Math.Min(h.End, audio.Length) : audio.Length, at = (int)Math.Round(h.Time * Rate);
            double position = h.Start;
            for (int i = 0; at + i < n && position < end; i++, position += h.Step)
            {
                int k = (int)position;
                float fade = 1;
                if (h.FadeIn > 0 && position - h.Start < h.FadeIn) fade *= (float)((position - h.Start) / h.FadeIn);
                if (h.FadeOut > 0 && end - position <= h.FadeOut) fade *= (float)((end - 1 - position) / h.FadeOut);
                sum[0][at + i] += audio.Channels[0][k] * fade * h.Left * h.PostGain * h.PanL;
                sum[1][at + i] += audio.Channels[1][k] * fade * h.Right * h.PostGain * h.PanR;
            }
        }
        return sum;
    }

    /// <summary>The export's files at osu!'s volume.</summary>
    private static float[][] Export(ProjectSession p, string lane, double seconds, bool trimPeaks = true)
    {
        int n = (int)(seconds * Rate);
        float[][] sum = [new float[n], new float[n]];
        var sounds = new SoundNamer(p, null, []);
        var settings = OsuEndpoints.SettingsOf(p);
        foreach (var x in OsuEndpoints.DrumSounds(p, sounds, lane, p.Hits.Where(h => h.Instrument == lane), render: true, null, []))
        {
            var audio = AudioFile.Read(x.File).ToStereo();
            if (trimPeaks && SampleChecks.LateCut(audio) > 0) audio = SampleChecks.TrimToPeak(audio);
            double volume = OsuEndpoints.GreenLineVolume(p, sounds.Automation, lane, x.Time);
            float gain = (float)volume;
            int at = (int)Math.Round(x.Time * Rate);
            for (int i = 0; i < audio.Length && at + i < n; i++)
            {
                sum[0][at + i] += audio.Channels[0][i] * gain;
                sum[1][at + i] += audio.Channels[1][i] * gain;
            }
        }
        return sum;
    }

    /// <summary>How far apart two mixes are, in dB under the second.</summary>
    private static double Residual(float[][] live, float[][] export)
    {
        double difference = 0, level = 0;
        for (int c = 0; c < 2; c++)
            for (int i = 0; i < live[c].Length; i++) { double d = live[c][i] - export[c][i]; difference += d * d; level += (double)export[c][i] * export[c][i]; }
        Assert.True(level > 1);
        return 10 * Math.Log10(difference / level + 1e-15);
    }

    private static void Automate(ProjectSession p, string lane, AutomationParameter parameter, params (double Time, double Value)[] points) =>
        AutomationEndpoints.Change(p, f =>
        {
            f.Set(lane, parameter, new AutomationCurve([.. points.Select(x => new AutomationPoint(x.Time, x.Value))], AutomationFile.Range(parameter).Step));
            return true;
        });

    [Fact]
    public void Volume_pan_pitch_and_a_sample_box_sound_the_same_live_and_exported_with_Mains_on_top()
    {
        var p = Open();
        p.AddHits("kick", [1, 2, 3, 4]);
        Automate(p, "kick", AutomationParameter.Volume, (0, 100), (5, 40));
        Automate(p, "kick", AutomationParameter.Pan, (0, -0.5), (5, 0.5));
        Automate(p, "kick", AutomationParameter.Pitch, (0, 0), (5, 5));
        Automate(p, MainTrack.Id, AutomationParameter.Volume, (0, 80));
        Automate(p, MainTrack.Id, AutomationParameter.Pan, (0, 0.25));
        Automate(p, MainTrack.Id, AutomationParameter.Pitch, (0, -2));
        ClipEndpoints.Save(p, "kick", new SampleTrim(5, 180, -3));
        double apart = Residual(Play(Live(p).Arrangement, "kick", 6), Export(p, "kick", 6));
        Assert.True(apart < -50, $"{apart:0.0} dB apart");
    }

    [Theory]
    [InlineData(-24, 0, 4)]
    [InlineData(24, 0, 0.25)]
    [InlineData(-20, -12, 4)]       // with Main's: no further than the limit
    [InlineData(30, 0, 0.25)]
    public void A_sample_goes_two_octaves_down_and_up(double pitch, double main, double times)
    {
        var p = Open();
        p.AddHits("kick", [1]);
        Automate(p, "kick", AutomationParameter.Pitch, (0, pitch));
        if (main != 0) Automate(p, MainTrack.Id, AutomationParameter.Pitch, (0, main));
        var hit = Assert.Single(Live(p).Arrangement.Hits);
        Assert.Equal(AudioFile.Read(_kick).DurationSeconds * times, AudioFile.Read(hit.Sample!).DurationSeconds, 2);
        double apart = Residual(Play(Live(p).Arrangement, "kick", 4), Export(p, "kick", 4, trimPeaks: false));
        Assert.True(apart < -50, $"{apart:0.0} dB apart");
    }

    [Fact]
    public void A_hits_saved_velocity_changes_nothing_live_or_exported()
    {
        var p = Open(r => r.Corrections["kick"] = new LaneCorrections { Hits = [new(1, 0.1), new(2, 0.5), new(3, 1)] });
        Assert.Equal([0.1, 0.5, 1], p.Hits.Select(h => h.Velocity));
        Assert.All(Live(p).Arrangement.Hits, h => Assert.Equal((1f, 1f), (h.Left, h.Velocity)));
        Assert.True(Residual(Play(Live(p).Arrangement, "kick", 4), Export(p, "kick", 4)) < -60);
        var layer = Assert.Single(OsuEndpoints.Layers(p, OsuEndpoints.SettingsOf(p)));
        Assert.Equal((3, 1.0), (layer.TimesMs.Count, layer.Volume));
    }

    [Fact]
    public void Export_settings_saved_with_velocity_steps_still_open()
    {
        var p = Open();
        OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p) with { TrimLatePeaks = false });
        string file = Directory.EnumerateFiles(p.OutDir, "*.json", SearchOption.AllDirectories).First(f => File.ReadAllText(f).Contains("trimLatePeaks"));
        File.WriteAllText(file, File.ReadAllText(file).Replace("\"trimLatePeaks\"", "\"velocitySteps\": 4, \"trimLatePeaks\""));
        Assert.False(OsuEndpoints.SettingsOf(p).TrimLatePeaks);
    }

    [Fact]
    public void A_sound_that_peaks_late_starts_where_the_export_cuts_it_unless_that_is_switched_off()
    {
        AudioFile.WriteWav(_hat, Burst(3000, 0.15, 0.5, silence: 0.03));
        var p = Open();
        p.AddHits("hat", [1]);
        var hit = Assert.Single(Live(p).Arrangement.Hits);
        Assert.InRange(hit.Start, (int)(0.0285 * Rate), (int)(0.0295 * Rate));
        Assert.True(hit.FadeIn > 0);
        Assert.True(Residual(Play(Live(p).Arrangement, "hat", 2), Export(p, "hat", 2)) < -60);
        OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p) with { TrimLatePeaks = false });
        Assert.Equal(0, Live(p).Arrangement.Hits[0].Start);
    }

    [Fact]
    public void A_curve_being_dragged_plays_the_sample_faster_at_once_and_renders_nothing()
    {
        var p = Open();
        p.AddHits("kick", [1]);
        Automate(p, "kick", AutomationParameter.Pitch, (0, 12));
        Assert.Equal(2, Live(p, dragging: true).Arrangement.Hits[0].Step, 6);
        Assert.Equal(1, Live(p).Arrangement.Hits[0].Step, 6);
    }

    [Theory]
    [InlineData(0, false), InlineData(4, false), InlineData(-5, true), InlineData(4, true)]
    public void A_cut_start_begins_the_same_live_and_exported(double pitch, bool dragging)
    {
        // A low tone, cut on a crest (15 ms) and between two (17 ms).
        AudioFile.WriteWav(_kick, new AudioBuffer(Rate, [[.. Enumerable.Range(0, Rate / 2).Select(i => (float)(0.7 * Math.Cos(2 * Math.PI * 200 * i / Rate) * Math.Exp(-i / 8000.0)))]]));
        foreach (double start in new[] { 15.0, 17 })
        {
            var p = Open();
            p.AddHits("kick", [1]);
            if (pitch != 0) Automate(p, "kick", AutomationParameter.Pitch, (0, pitch));
            ClipEndpoints.Save(p, "kick", new SampleTrim(start, 200));
            float[] live = Play(Live(p, dragging).Arrangement, "kick", 2)[0][Rate..], export = Export(p, "kick", 2)[0][Rate..];
            Assert.InRange(live.Take(3).Max(Math.Abs), 0, 0.15);
            Assert.InRange(export.Take(3).Max(Math.Abs), 0, 0.15);
            // The player of these tests takes the nearest frame.
            Assert.InRange(live.Zip(export).Take(48).Max(x => Math.Abs(x.First - x.Second)), 0, dragging ? 0.06 : 0.02);
        }
    }

    [Theory]
    [InlineData(-7), InlineData(7)]
    public void A_late_peak_is_cut_as_in_the_export_while_the_pitch_is_dragged_too(double pitch)
    {
        AudioFile.WriteWav(_hat, Burst(3000, 0.15, 0.5, silence: 0.03));
        var p = Open();
        p.AddHits("hat", [1]);
        Automate(p, "hat", AutomationParameter.Pitch, (0, pitch));
        double Begins(float[][] sum) => Array.FindIndex(sum[0], x => Math.Abs(x) > 0.1) / (double)Rate - 1;
        double export = Begins(Export(p, "hat", 2));
        Assert.InRange(export, 0, 0.002);
        Assert.InRange(Begins(Play(Live(p, dragging: true).Arrangement, "hat", 2)) - export, -0.0002, 0.0002);
    }

    [Fact]
    public void With_a_device_on_the_lane_volume_and_pan_come_after_it()
    {
        var p = Open();
        p.AddHits("kick", [1]);
        Automate(p, "kick", AutomationParameter.Volume, (0, 50));
        Automate(p, "kick", AutomationParameter.Pan, (0, 0.5));
        var without = Assert.Single(Live(p).Arrangement.Hits);
        Assert.Equal((1f, 1f, 1f), (without.PostGain, without.PanL, without.PanR));
        var chains = ChainEndpoints.Load(p);
        chains.Lanes["kick"] = new LaneChain([new("u1", NativeDevices.UtilityPath, "", "Utility", "AHS", NativeDevices.DefaultState(NativeDevices.UtilityPath))]);
        chains.Save(ChainEndpoints.PathOf(p));
        var with = Assert.Single(Live(p).Arrangement.Hits);
        Assert.Equal((1f, 1f), (with.Left, with.Right));
        Assert.Equal(ArrangementBuilder.Amplitude(50, 100), with.PostGain, 5);
        Assert.Equal(PanLaw.Gains(0.5), (with.PanL, with.PanR));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0.4)]
    public void The_projects_own_hitnormal_plays_live_where_the_export_puts_it_and_as_loud(bool underSynths, double level)
    {
        // The kick has the hitnormal, the hat a whistle: alone at 2.5 (12 ms after a second hat hit), quieter at 3 by its curve, and Main turned down from 3.5.
        string own = Path.Combine(_folder, "own.wav");
        AudioFile.WriteWav(own, Burst(300, 0.1, 0.7, silence: 0.02));
        var p = Open();
        p.AddHits("kick", [1, 2]);
        p.AddHits("hat", [2, 2.488, 2.5, 3, 4]);
        Automate(p, "hat", AutomationParameter.Volume, (0, 100), (2.9, 100), (2.95, 40), (3.2, 40), (3.3, 100));
        Automate(p, MainTrack.Id, AutomationParameter.Volume, (0, 100), (3.5, 100), (3.6, 60));
        Assert.Null(Live(p).Arrangement.Fill);
        OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p) with { Hitnormal = new(own, level, underSynths) });
        var a = Live(p).Arrangement;
        var fill = a.Fill!;
        Assert.False(fill.Skin);
        Assert.Equal(level * OsuVolume.Normal, fill.Level, 1e-6);
        Assert.Equal(underSynths ? level * OsuVolume.Normal * Math.Pow(10, DefaultHitnormal.UnderSynthsDb / 20) : 0, fill.UnderSynths, 1e-6);
        Assert.Equal([a.Lanes.FindIndex(l => l.Id == "kick")], fill.Normals);
        Assert.Empty(fill.Synths);
        // The late peak is cut as in the file the export writes.
        Assert.InRange(Assert.Single(fill.Sounds).Start, 1, 0.02 * Rate);
        // Each moment of the export's, with the volume its line gets.
        var settings = OsuEndpoints.SettingsOf(p);
        var layers = OsuEndpoints.Layers(p, settings, render: true);
        var moments = StandardExport.MomentsOf(layers);
        Assert.Equal(moments.Count, fill.Times.Length);
        Assert.All(moments.Zip(fill.Times), m => Assert.Equal(m.First.Time / 1000, m.Second, 0.0011));
        int hat = a.Lanes.FindIndex(l => l.Id == "hat");
        foreach (double time in new[] { 2.488, 3, 4 })
        {
            int at = Array.FindIndex(fill.Times, t => Math.Abs(t - time) < 0.002);
            Assert.Equal([hat], fill.Lanes[at]);
            double written = OsuEndpoints.GreenLineVolume(p, AutomationEndpoints.Read(p), "hat", time);
            Assert.Equal(written, Assert.Single(fill.Levels[at]), 0.01);
        }
        // Nothing to play without its file, nor for a track that is frozen.
        File.Delete(own);
        Assert.Null(Live(p).Arrangement.Fill);
    }

    [Fact]
    public void Where_the_project_has_no_hitnormal_the_players_skins_plays_as_in_osu()
    {
        // The map is on soft to 2.5 s, on drum to 3.5 s, then on normal. The skin has a soft one, an empty file for drum, and nothing for normal: the game's own.
        string osu = Path.Combine(_folder, "osu!"), mapset = Path.Combine(osu, "Songs", "1 Made up"), skin = Path.Combine(osu, "Skins", "Mine");
        foreach (string folder in new[] { mapset, skin }) Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(osu, "osu!.exe"), "");
        File.WriteAllText(Path.Combine(osu, $"osu!.{Environment.UserName}.cfg"), "Skin = Mine\r\nSkinSamples = 1\r\n");
        AudioFile.WriteWav(Path.Combine(skin, "soft-hitnormal.wav"), Burst(300, 0.1, 0.7, silence: 0.02));
        File.WriteAllBytes(Path.Combine(skin, "drum-hitnormal.wav"), []);
        AudioFile.WriteWav(Path.Combine(_folder, "normal.wav"), Burst(400, 0.1, 0.6));
        Osu.OsuSkinTests.Game(osu, ("normal-hitnormal", File.ReadAllBytes(Path.Combine(_folder, "normal.wav"))));
        File.WriteAllText(Path.Combine(mapset, "A - T (c) [Normal].osu"), """
            osu file format v14

            [General]
            AudioFilename: audio.mp3
            SampleSet: Soft

            [Metadata]
            Version:Normal

            [Difficulty]
            SliderMultiplier:1.4
            SliderTickRate:1

            [TimingPoints]
            0,500,4,2,0,100,1,0
            2500,-100,4,3,0,100,0,0
            3500,-100,4,1,0,100,0,0

            [HitObjects]
            256,192,1000,1,0,0:0:0:0:
            """.ReplaceLineEndings("\r\n"));
        var p = Open();
        p.AddHits("kick", [1]);
        p.AddHits("hat", [2, 3, 4]);
        Assert.Null(Live(p).Arrangement.Fill);          // where osu! is, is not known
        OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p) with { SongsFolder = Path.GetDirectoryName(mapset), MapsetFolder = mapset, Difficulties = ["A - T (c) [Normal].osu"] });
        var fill = Live(p).Arrangement.Fill!;
        Assert.True(fill.Skin);
        Assert.Equal(((float)OsuVolume.Normal, 0f), (fill.Level, fill.UnderSynths));
        Assert.Equal([1, 2, 4], fill.Times);            // the mixer leaves out what has a hitnormal; the empty one is silent
        Assert.Equal([0, 0, 1], fill.Which);
        Assert.Equal([0.7, 0.6], fill.Sounds.Select(s => (double)AudioFile.Read(s.Sample).Channels[0].Max()), new Near());
        Assert.All(fill.Sounds, s => Assert.Equal((0, 0), (s.Start, s.FadeIn)));         // as it is, its late peak too
        // The project's own one plays instead, everywhere.
        string own = Path.Combine(_folder, "own.wav");
        AudioFile.WriteWav(own, Burst(300, 0.1, 0.7));
        OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p) with { Hitnormal = new(own, 1) });
        fill = Live(p).Arrangement.Fill!;
        Assert.False(fill.Skin);
        Assert.Equal([1, 2, 3, 4], fill.Times);
        File.Delete(own);
        Assert.True(Live(p).Arrangement.Fill!.Skin);
    }

    private sealed class Near : IEqualityComparer<double>
    {
        public bool Equals(double a, double b) => Math.Abs(a - b) < 0.02;
        public int GetHashCode(double x) => 0;
    }

    private static ChainDevice BuiltIn(string id, string path, bool bypass = false) => new(id, path, "", NativeDevices.NameOf(path), "AHS", NativeDevices.DefaultState(path), bypass);

    private static void Devices(ProjectSession p, string lane, params ChainDevice[] devices)
    {
        var chains = ChainEndpoints.Load(p);
        chains.Lanes[lane] = new LaneChain([.. devices]);
        chains.Save(ChainEndpoints.PathOf(p));
    }

    private static void AutomateDevice(ProjectSession p, string lane, string key, params AutomationPoint[] points) =>
        AutomationEndpoints.Change(p, f => { f.SetDevice(lane, key, new DeviceCurve(points, 0, key, 0)); return true; });

    [Fact]
    public void Playback_gets_the_curves_of_the_devices_that_run()
    {
        var p = Open();
        p.AddHits("kick", [1]);
        TrackGroups.Save(p, [new("g1", "Drums", ["kick", "hat"])]);
        Devices(p, "kick", BuiltIn("u1", NativeDevices.UtilityPath), BuiltIn("off", NativeDevices.UtilityPath, bypass: true));
        Devices(p, "group:g1", BuiltIn("u2", NativeDevices.UtilityPath));
        Devices(p, MainTrack.Id, BuiltIn("l1", NativeDevices.LimiterPath));
        AutomateDevice(p, "kick", "u1:0", new(0, 0.2, Hold: true), new(1, 0.4), new(2, 0.6));
        AutomateDevice(p, "kick", "u1:1", new AutomationPoint(0, 0.5));
        AutomateDevice(p, "kick", "off:0", new AutomationPoint(0, 0.5));
        AutomateDevice(p, "kick", "gone:0", new AutomationPoint(0, 0.5));
        AutomateDevice(p, "group:g1", "u2:0", new AutomationPoint(0, 0.3));
        AutomateDevice(p, MainTrack.Id, "l1:0", new AutomationPoint(0, 0.7));
        AutomationEndpoints.SetOverride(p, AutomationFile.DeviceKeyOf("kick", "u1:1"), true);        // a hand on it

        var a = Live(p).Arrangement;
        var curve = Assert.Single(a.Lanes.Single(l => l.Id == "kick").Curves!);
        Assert.Equal(("u1", 0u), (curve.Device, curve.Parameter));
        Assert.Equal([0, 1, 2], curve.Times);
        Assert.Equal([0.2, 0.4, 0.6], curve.Values);
        Assert.Equal([0], curve.Holds);
        Assert.Null(a.Lanes.Single(l => l.Id == "hat").Curves);
        Assert.Equal("u2", Assert.Single(Assert.Single(a.Groups!).Curves!).Device);
        Assert.Equal("l1", Assert.Single(a.Main!.Curves!).Device);
    }

    [Fact]
    public void A_curve_that_moves_during_a_sound_is_baked_into_its_file()
    {
        // A second of level sound; the gain slides from -36 to 0 dB (0.75 of its range) between 1 and 2 s and stays there.
        AudioFile.WriteWav(_kick, new AudioBuffer(Rate, [Enumerable.Repeat(0.5f, Rate).ToArray(), Enumerable.Repeat(0.5f, Rate).ToArray()]));
        var p = Open();
        p.AddHits("kick", [1, 3, 4]);
        Devices(p, "kick", BuiltIn("u1", NativeDevices.UtilityPath));
        AutomateDevice(p, "kick", "u1:0", new(1, 0), new(2, 0.75));
        List<OsuEndpoints.PlacedSound> Sounds(bool render) =>
            [.. OsuEndpoints.DrumSounds(p, new SoundNamer(p, null, []), "kick", p.Hits.Where(h => h.Instrument == "kick"), render, null, [])];
        var named = Sounds(render: false);
        var files = Sounds(render: true);
        Assert.Equal(named.Select(x => x.File), files.Select(x => x.File));             // the dry run counts the files the export writes
        Assert.Equal(files[1].File, files[2].File);
        Assert.NotEqual(files[0].File, files[1].File);
        var moving = AudioFile.Read(files[0].File).Channels[0];
        foreach (double at in new[] { 0.25, 0.5, 0.75, 0.99 }) Assert.Equal(-36 + 36 * at, 20 * Math.Log10(moving[(int)(at * Rate)] / 0.5), 0.6);
        Assert.Equal(0.5f, AudioFile.Read(files[1].File).Channels[0][Rate / 2], 3);
    }

    private ChainDevice Instrument()
    {
        string plugin = Path.Combine(_folder, "Synth.vst3");
        File.WriteAllText(plugin, "");
        return new("instrument", plugin, "class", "Synth", "Test", "state");
    }

    [Fact]
    public void A_drum_lanes_instrument_ignores_the_sample_box_in_both_and_its_pitched_note_is_the_exports_file()
    {
        var p = Open();
        p.AddHits("kick", [1]);
        ClipEndpoints.Save(p, "kick", new SampleTrim(50, 60, -12));
        var chains = ChainEndpoints.Load(p);
        chains.Lanes["kick"] = new LaneChain([]) { Instrument = Instrument() };
        chains.Save(ChainEndpoints.PathOf(p));
        Assert.Null(Assert.Single(Live(p).Arrangement.Hits).Sample);
        string note = ChainEndpoints.NoteFile(p, null, "kick", render: false)!;
        var sound = Assert.Single(OsuEndpoints.DrumSounds(p, new SoundNamer(p, null, []), "kick", p.Hits, render: false, null, []));
        Assert.Equal(note, sound.File);              // the note itself: not cut, not turned down

        Automate(p, "kick", AutomationParameter.Pitch, (0, 3));
        var (missing, builder) = Live(p);
        Assert.Null(Assert.Single(missing.Hits).Sample);
        Assert.Equal(note, Assert.Single(builder.MissingNotes).File);
        Directory.CreateDirectory(Path.GetDirectoryName(note)!);
        AudioFile.WriteWav(note, Burst(200, 0.3, 0.6));
        var (ready, nothing) = Live(p);
        Assert.NotNull(Assert.Single(ready.Hits).Sample);
        Assert.Empty(nothing.MissingNotes);
    }

    [Fact]
    public void A_frozen_track_plays_its_audio_on_its_own_lane_in_its_group_and_its_instrument_when_the_audio_is_gone()
    {
        var p = Open();
        var track = new MidiTrack("m1", "MIDI 1", [new("c1", 0, 4, [new(0, 0.5, 60, 0.8), new(1, 0.5, 64, 0.8)])], Frozen: true);
        MidiTracks.SaveAll(p, [track]);
        TrackGroups.Save(p, [new("g1", "Keys", [track.Lane])]);
        var chains = ChainEndpoints.Load(p);
        chains.Lanes[track.Lane] = new LaneChain([]) { Instrument = Instrument() };
        chains.Save(ChainEndpoints.PathOf(p));

        var gone = Live(p).Arrangement;
        Assert.NotNull(gone.Lanes[^1].Instrument);
        Assert.Equal(2, gone.Hits.Count);

        Directory.CreateDirectory(Path.GetDirectoryName(MidiTracks.FrozenPath(p, "m1"))!);
        AudioFile.WriteWav(MidiTracks.FrozenPath(p, "m1"), Burst(200, 1, 0.5));
        var frozen = Live(p).Arrangement;
        Assert.Null(frozen.Lanes[^1].Instrument);
        Assert.NotNull(frozen.Lanes[^1].Audio);
        Assert.Equal("group:g1", frozen.Lanes[^1].Group);
        Assert.Empty(frozen.Stems);
        Assert.DoesNotContain(NativeEngine.LiveMixOf(p, Pattern).Stems.Keys, k => k.StartsWith("frozen:", StringComparison.Ordinal));
        // A curve on its group: its devices are told when the notes start and how long they are held.
        Assert.Empty(frozen.Hits);
        AutomationEndpoints.Change(p, f => { f.SetDevice("group:g1", "u1:0", new DeviceCurve([new(0, 0.2)], 0, "Gain", 0.5)); return true; });
        Assert.Equal([0.5, 0.5], Live(p).Arrangement.Hits.Select(h => h.NoteSeconds!.Value));
        Assert.All(Live(p).Arrangement.Hits, h => Assert.Equal((null, 1f), (h.Sample, h.PostGain)));
    }

    [Fact]
    public void A_groups_volume_curve_sounds_the_same_live_and_exported_on_top_of_the_tracks_and_Mains()
    {
        var p = Open();
        p.AddHits("kick", [1, 2, 3, 4]);
        p.AddHits("hat", [1, 2, 3, 4]);
        TrackGroups.Save(p, [new("g1", "Drums", ["kick"])]);
        var hats = Live(p).Arrangement.Hits.Where(h => h.Lane == 1).ToList();
        Automate(p, "kick", AutomationParameter.Volume, (0, 80));
        Automate(p, MainTrack.Id, AutomationParameter.Volume, (0, 90));
        Automate(p, "group:g1", AutomationParameter.Volume, (0, 100), (5, 50));
        var a = Live(p).Arrangement;
        var kicks = a.Hits.Where(h => h.Lane == 0).ToList();
        Assert.Equal([0.9, 0.8, 0.7, 0.6], kicks.Select(h => Math.Round(h.Left / 0.72, 4)));
        Assert.All(a.Hits.Where(h => h.Lane == 1), h => Assert.Equal(0.9f, h.Left, 5));       // not in the group
        Assert.All(hats, h => Assert.Equal(1f, h.Left));
        foreach (var hit in kicks) Assert.Equal(hit.Left, OsuEndpoints.GreenLineVolume(p, AutomationEndpoints.Read(p), "kick", hit.Time), 3);
        Assert.InRange(Residual(Play(a, "kick", 5), Export(p, "kick", 5)), -200, -50);
        // A hand on the group's volume.
        AutomationEndpoints.SetOverride(p, "group:g1", AutomationParameter.Volume, true);
        Assert.All(Live(p).Arrangement.Hits.Where(h => h.Lane == 0), h => Assert.Equal(0.72f, h.Left, 5));
        Assert.Equal(0.72, OsuEndpoints.GreenLineVolume(p, AutomationEndpoints.Read(p), "kick", 4), 4);
    }

    [Fact]
    public void Any_curves_of_a_track_its_group_and_Main_give_each_hit_the_same_level_live_and_exported()
    {
        var p = Open();
        double[] times = [.. Enumerable.Range(1, 24).Select(i => i * 0.5)];
        p.AddHits("kick", times);
        p.AddHits("hat", times);
        var wrong = new List<string>();
        for (int seed = 0; seed < 60; seed++)
        {
            var random = new Random(seed);
            TrackGroups.Save(p, [new("g1", "Drums", random.Next(3) == 0 ? ["kick", "hat"] : ["kick"], Folded: random.Next(2) == 0)]);
            AutomationEndpoints.Change(p, f => { foreach (string lane in new[] { "kick", "hat", "group:g1", MainTrack.Id }) AutomationMenu.ClearTrack(f, lane); return true; });
            foreach (string lane in new[] { "kick", "hat", "group:g1", MainTrack.Id })
                if (random.Next(4) > 0)
                    Automate(p, lane, AutomationParameter.Volume, [.. Enumerable.Range(0, random.Next(1, 6)).Select(_ => (random.NextDouble() * 13, (double)random.Next(0, 101))).OrderBy(x => x.Item1)]);
            var a = Live(p).Arrangement;
            var file = AutomationEndpoints.Read(p);
            foreach (var hit in a.Hits)
            {
                string lane = a.Lanes[hit.Lane].Id;
                // osu! has no quieter green line.
                double heard = Math.Max(0.005, hit.Left * hit.PostGain), written = OsuEndpoints.GreenLineVolume(p, file, lane, hit.Time);
                if (Math.Abs(heard - written) > 2e-3) wrong.Add($"seed {seed}, {lane} at {hit.Time}: {heard:0.####} live, {written:0.####} exported");
            }
        }
        Assert.True(wrong.Count == 0, $"{wrong.Count} wrong: {string.Join("; ", wrong.Take(10))}");
    }

    [Fact]
    public void A_groups_volume_curve_counts_for_MIDI_and_frozen_tracks()
    {
        var p = Open();
        var track = new MidiTrack("m1", "MIDI 1", [new("c1", 0, 4, [new(0, 0.5, 60, 0.8), new(1, 0.5, 64, 0.8)])]);
        MidiTracks.SaveAll(p, [track]);
        TrackGroups.Save(p, [new("g1", "Keys", [track.Lane])]);
        var chains = ChainEndpoints.Load(p);
        chains.Lanes[track.Lane] = new LaneChain([]) { Instrument = Instrument() };
        chains.Save(ChainEndpoints.PathOf(p));
        Automate(p, "group:g1", AutomationParameter.Volume, (0, 100), (2, 50));
        Assert.Equal([1f, 0.75f], Live(p).Arrangement.Hits.Select(h => h.PostGain));
        Assert.Equal([1, 0.75], OsuEndpoints.Layers(p, OsuEndpoints.SettingsOf(p), render: false).OrderBy(l => l.TimesMs[0]).Select(l => Math.Round(l.Volume, 4)));
        // What is frozen does not hold it: the audio is made without, and turned down as it plays.
        var alone = new ArrangementBuilder(p, Pattern, Rate, ChainEndpoints.Read(p), AutomationEndpoints.Read(p)) { Solo = track.Id }.Build();
        Assert.All(alone.Hits, h => Assert.Equal(1f, h.PostGain));
        MidiTracks.SaveAll(p, [track with { Frozen = true }]);
        Directory.CreateDirectory(Path.GetDirectoryName(MidiTracks.FrozenPath(p, "m1"))!);
        AudioFile.WriteWav(MidiTracks.FrozenPath(p, "m1"), Burst(200, 1, 0.5));
        var frozen = Live(p).Arrangement;
        Assert.NotNull(frozen.Lanes[^1].Audio);
        Assert.Equal([1f, 0.75f], frozen.Hits.Select(h => h.PostGain));
    }

    /// <summary>MIDI notes 0.3 s apart, each held 0.3 s and ringing for a second, exported at the track's box and Main's.</summary>
    private (ProjectSession P, List<OsuLayer> Layers, string Note) Notes(string voices)
    {
        var p = Open();
        var track = new MidiTrack("m1", "MIDI 1", [new("c1", 0, 4, [new(0, 0.3, 60, 0.8), new(0.3, 0.3, 60, 0.8)])]);
        MidiTracks.SaveAll(p, [track]);
        var chains = ChainEndpoints.Load(p);
        chains.Lanes[track.Lane] = new LaneChain([]) { Instrument = Instrument() };
        chains.Save(ChainEndpoints.PathOf(p));
        var settings = OsuEndpoints.SettingsOf(p);
        // The instrument's notes and what is known of its voices, as an earlier render left them.
        var files = OsuEndpoints.Layers(p, settings, render: false).Select(l => l.SamplePath).Distinct().ToList();
        Directory.CreateDirectory(Path.GetDirectoryName(files[0])!);
        foreach (string file in files) AudioFile.WriteWav(file, Burst(200, 1, 0.4));
        File.WriteAllText(NoteCut.AnswerPath(p, chains.Of(track.Lane).Instrument!), voices);
        p.Refine.Levels = new() { [track.Lane] = 1.4125375446227544 };
        return (p, OsuEndpoints.Layers(p, settings, render: true), files[0]);
    }

    [Fact]
    public void A_mono_instruments_note_ends_where_the_next_one_starts_and_a_boosted_track_keeps_its_boost()
    {
        var (_, layers, _) = Notes("one");
        var first = layers.Single(l => l.TimesMs.Contains(0));
        var second = layers.Single(l => l.TimesMs.Any(t => Math.Abs(t - 300) < 1));
        Assert.Equal(0.3, AudioFile.Read(first.SamplePath).DurationSeconds, 3);
        Assert.Equal(1, AudioFile.Read(second.SamplePath).DurationSeconds, 3);
        Assert.All(layers, l => Assert.Equal(6, 20 * Math.Log10(l.Volume), 2));
    }

    [Fact]
    public void Notes_of_an_instrument_with_many_voices_ring_out()
    {
        var (_, layers, _) = Notes("many");
        Assert.All(layers, l => Assert.Equal(1, AudioFile.Read(l.SamplePath).DurationSeconds, 3));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void One_voice_or_many_is_heard_from_two_held_notes(bool mono)
    {
        var random = new Random(3);
        // A saw with random phases (a synth's oscillators run free), as three renders of it.
        float[] Saw(double hz, double gain)
        {
            var x = new float[Rate];
            for (int k = 1; k * hz < 15000; k++)
            {
                double phase = random.NextDouble() * 2 * Math.PI;
                for (int i = 0; i < x.Length; i++) x[i] += (float)(gain / k * Math.Sin(2 * Math.PI * k * hz * i / Rate + phase));
            }
            return x;
        }
        double[] Heard(params float[][] notes) => NoteCut.Spectrum([[.. Enumerable.Range(0, Rate).Select(i => notes.Sum(n => n[i]))]], Rate, 0.1);
        double a = 110, b = 110 * Math.Pow(2, 0.5);
        Assert.Equal(mono, NoteCut.OneAtATime(Heard(Saw(a, 0.2)), Heard(Saw(b, 0.2)), mono ? Heard(Saw(b, 0.2)) : Heard(Saw(a, 0.2), Saw(b, 0.2))));
        // A first note that has died away says nothing.
        Assert.False(NoteCut.OneAtATime(Heard(Saw(a, 0.01)), Heard(Saw(b, 0.2)), Heard(Saw(b, 0.2))));
    }

    [Fact]
    public void Switched_off_lanes_stay_out_of_the_export_and_a_solo_does_not()
    {
        var p = Open();
        p.AddHits("kick", [1, 2]);
        p.AddHits("hat", [1.5]);
        var notes = new List<ApplyWarning>();
        var layers = OsuEndpoints.Layers(p, OsuEndpoints.SettingsOf(p), render: false, notes: notes, mutes: new(["hat"], Soloed: true));
        Assert.StartsWith("kick", Assert.Single(layers).Name);
        Assert.Contains(notes, n => n.Code == "lane-muted" && n.Text.Contains("hat"));
        Assert.Contains(notes, n => n.Code == "solo-ignored");
        Assert.Equal(2, OsuEndpoints.Layers(p, OsuEndpoints.SettingsOf(p), render: false).Count);
    }

    [Fact]
    public void A_render_over_full_scale_stays_whole_in_the_cache()
    {
        AudioFile.WriteWav(_kick, Burst(90, 0.4, 0.9));
        string file = SampleBouncer.Bounce(_kick, 0, 0, Path.Combine(_folder, "osu", SampleBouncer.Folder), new SampleTrim(0, 0, 6));
        Assert.True(AudioFile.Read(file).Channels[0].Max() > 1.5f);
    }

    [Fact]
    public void The_live_cache_lets_go_of_what_was_used_longest_ago_and_never_of_what_is_in_use()
    {
        string folder = Path.Combine(_folder, "prune");
        Directory.CreateDirectory(folder);
        for (int i = 0; i < 5; i++)
        {
            string f = Path.Combine(folder, $"{i}.wav");
            File.WriteAllBytes(f, new byte[1000]);
            File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddDays(-10 + i));
            File.SetLastAccessTimeUtc(f, DateTime.UtcNow.AddDays(-10 + i));
        }
        File.SetLastAccessTimeUtc(Path.Combine(folder, "1.wav"), DateTime.UtcNow);       // old, but heard today
        Assert.Equal(2, LiveAudioCache.Prune(folder, 3000, name => name == "0.wav"));
        Assert.Equal(["0.wav", "1.wav", "4.wav"], Directory.GetFiles(folder).Select(Path.GetFileName).Order());
    }
}
