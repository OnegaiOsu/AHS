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

namespace AHS.Tests.Server;

/// <summary>A group's devices in the export: its tracks' sounds go through them, and sounds that end up the same share a file.</summary>
public sealed class GroupChainExportTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ahs-groupchain-" + Guid.NewGuid().ToString("N"));

    public GroupChainExportTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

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
        var refine = new RefineFile
        {
            InstrumentLanes = [new() { Id = "kick", Type = "kick" }, new() { Id = "snare", Type = "snare" }, new() { Id = "hat", Type = "hat" }],
            PlacedOnly = true, AudioHash = "test",
        };
        return ProjectSession.FromResult(Path.Combine(_folder, "song.wav"), _folder, result, refine, new StemCache(Path.Combine(_folder, "stems")));
    }

    private static ChainDevice Utility(string id, double normalizedGain, bool bypass = false) =>
        new(id, NativeDevices.UtilityPath, "", "Utility", "AHS",
            NativeDevices.WithParameters(NativeDevices.UtilityPath, NativeDevices.DefaultState(NativeDevices.UtilityPath), new Dictionary<uint, double> { [0] = normalizedGain }), bypass);

    private static void Chain(ProjectSession p, string key, params ChainDevice[] devices)
    {
        var chains = ChainEndpoints.Load(p);
        chains.Lanes[key] = new LaneChain([.. devices]);
        chains.Save(ChainEndpoints.PathOf(p));
    }

    private static (string Path, Func<string>? Render) Sound(SoundNamer sounds, string lane, string file = "one-shot.wav") =>
        sounds.Resolve(lane, file, new AutomationValues(100, 0, 0), null, 1.0);

    [Fact]
    public void Without_devices_on_the_group_a_sound_stays_the_sample_itself()
    {
        var p = Open();
        TrackGroups.Save(p, [new("g1", "Drums", ["kick", "snare"])]);
        var (path, render) = Sound(new SoundNamer(p, null, []), "kick");
        Assert.Equal("one-shot.wav", path);
        Assert.Null(render);
    }

    [Fact]
    public void A_groups_devices_make_its_tracks_sounds_render_through_them()
    {
        var p = Open();
        TrackGroups.Save(p, [new("g1", "Drums", ["kick", "snare"])]);
        Chain(p, "group:g1", Utility("u1", 0.4));
        var sounds = new SoundNamer(p, null, []);
        var inGroup = Sound(sounds, "kick");
        Assert.NotEqual("one-shot.wav", inGroup.Path);
        Assert.NotNull(inGroup.Render);
        var outside = Sound(sounds, "hat");                  // a track outside the group is left alone
        Assert.Equal("one-shot.wav", outside.Path);
    }

    [Fact]
    public void The_same_sound_through_the_same_group_chain_is_one_file_and_through_another_it_is_two()
    {
        var p = Open();
        TrackGroups.Save(p, [new("g1", "A", ["kick", "snare"]), new("g2", "B", ["hat"])]);
        Chain(p, "group:g1", Utility("u1", 0.4));
        Chain(p, "group:g2", Utility("u2", 0.2));
        var sounds = new SoundNamer(p, null, []);
        Assert.Equal(Sound(sounds, "kick").Path, Sound(sounds, "snare").Path);       // same source, same chain: shared
        Assert.NotEqual(Sound(sounds, "kick").Path, Sound(sounds, "hat").Path);      // same source, another chain: its own file
    }

    [Fact]
    public void A_tracks_own_devices_come_before_the_groups_and_bypass_leaves_the_group_out()
    {
        var p = Open();
        TrackGroups.Save(p, [new("g1", "A", ["kick", "snare"])]);
        Chain(p, "kick", Utility("k1", 0.6));
        Chain(p, "group:g1", Utility("u1", 0.4, bypass: true));
        var sounds = new SoundNamer(p, null, []);
        var withBypassed = Sound(sounds, "kick").Path;
        Chain(p, "group:g1", Utility("u1", 0.4));
        var withGroup = Sound(new SoundNamer(p, null, []), "kick").Path;
        Assert.NotEqual(withBypassed, withGroup);
        Assert.Equal(2, new SoundNamer(p, null, []).ChainOf("kick").Devices.Count);       // its own device, then the group's
    }

    [Fact]
    public void Mains_devices_come_last_for_every_track()
    {
        var p = Open();
        TrackGroups.Save(p, [new("g1", "A", ["kick"])]);
        var plain = Sound(new SoundNamer(p, null, []), "hat").Path;
        Assert.Equal("one-shot.wav", plain);
        Chain(p, "main", Utility("m1", 0.3));
        var sounds = new SoundNamer(p, null, []);
        var hat = Sound(sounds, "hat");
        Assert.NotEqual("one-shot.wav", hat.Path);
        Assert.NotNull(hat.Render);
        Assert.Equal(hat.Path, Sound(sounds, "snare").Path);                       // the same Main chain on the same sound: one file
        Chain(p, "group:g1", Utility("u1", 0.4));
        var kick = new SoundNamer(p, null, []).ChainOf("kick");
        Assert.Equal(["u1", "m1"], kick.Devices.Select(d => d.Id));                // the group's, then Main's
    }

    /// <summary>What a sound was called while the pan always came last.</summary>
    private static string PanLast(ProjectSession p, SoundNamer sounds, string lane, double pan) =>
        SampleBouncer.PathFor("one-shot.wav", pan, 0, Path.Combine(OsuEndpoints.WorkFolder(p), SampleBouncer.Folder), null, sounds.ChainKeyAt(lane, 1, 0).Key);

    private static string Panned(SoundNamer sounds, string lane, double pan) => sounds.Resolve(lane, "one-shot.wav", new AutomationValues(100, pan, 0), null, 1.0).Path;

    [Fact]
    public void Only_a_panned_sound_that_a_groups_or_Mains_device_makes_different_gets_a_new_name()
    {
        var p = Open();
        TrackGroups.Save(p, [new("g1", "A", ["kick", "snare"])]);
        ChainDevice mono = new("m", NativeDevices.UtilityPath, "", "Utility", "AHS", "{\"mono\":true}"), limiter = new("l", NativeDevices.LimiterPath, "", "Limiter", "AHS", "");
        void Same(string lane, double pan, bool same)
        {
            var sounds = new SoundNamer(p, null, []);
            Assert.Equal(same, PanLast(p, sounds, lane, pan) == Panned(sounds, lane, pan));
        }
        // A track's own devices still come before its pan.
        Chain(p, "kick", mono);
        Same("kick", 0.5, true);
        // A gain does the same to a sound before its pan and after it.
        Chain(p, "group:g1", Utility("u1", 0.4));
        Same("kick", 0.5, true);
        foreach (var device in new[] { mono, limiter })
        {
            Chain(p, "group:g1", device);
            Same("kick", 0, true);
            Same("kick", 0.5, false);
            Same("hat", 0.5, true);                 // not in the group
        }
        // On the track and on the group the same device makes two sounds, when they are panned.
        Chain(p, "kick", mono);
        Chain(p, "group:g1");
        string own = Panned(new SoundNamer(p, null, []), "kick", 0.5);
        Chain(p, "kick");
        Chain(p, "group:g1", mono);
        Assert.NotEqual(own, Panned(new SoundNamer(p, null, []), "kick", 0.5));
        // Its width automated, a Utility is not only a gain any more.
        Chain(p, "group:g1", Utility("u1", 0.4));
        AutomationEndpoints.Change(p, f => { f.SetDevice("group:g1", "u1:1", new DeviceCurve([new(0, 0.2)], 0, "Utility: Width", 0.5)); return true; });
        Same("kick", 0.5, false);
        Same("kick", 0, true);
    }

    [Fact]
    public void A_group_that_is_gone_takes_its_devices_with_it()
    {
        var p = Open();
        TrackGroups.Save(p, [new("g1", "A", ["kick", "snare"])]);
        Chain(p, "group:g1", Utility("u1", 0.4));
        TrackGroups.Save(p, []);
        Assert.False(ChainEndpoints.Load(p).Lanes.ContainsKey("group:g1"));
    }
}
