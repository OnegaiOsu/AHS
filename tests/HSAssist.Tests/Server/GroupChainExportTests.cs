using HSAssist.Core.Audio;
using HSAssist.Core.Automation;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Refinement;
using HSAssist.Core.Separation;
using HSAssist.Osu;
using HSAssist.Osu.Effects;
using HSAssist.Plugins;
using HSAssist.Server;

namespace HSAssist.Tests.Server;

/// <summary>A group's devices in the export: its tracks' sounds go through them, and sounds that end up the same share a file.</summary>
public sealed class GroupChainExportTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "hsassist-groupchain-" + Guid.NewGuid().ToString("N"));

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
            SuggestedSections = new(() => new SongSections([new Section(1, 8, "Song")])), TranscribedHits = [], Timings = [],
        };
        var refine = new RefineFile
        {
            InstrumentLanes = [new() { Id = "kick", Type = "kick" }, new() { Id = "snare", Type = "snare" }, new() { Id = "hat", Type = "hat" }],
            PlacedOnly = true, AudioHash = "test",
        };
        return ProjectSession.FromResult(Path.Combine(_folder, "song.wav"), _folder, result, refine, new StemCache(Path.Combine(_folder, "stems")));
    }

    private static ChainDevice Utility(string id, double normalizedGain, bool bypass = false) =>
        new(id, NativeDevices.UtilityPath, "", "Utility", "HSAssist",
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
    public void Mains_devices_come_last_for_every_track_and_are_reported_as_approximate()
    {
        var p = Open();
        TrackGroups.Save(p, [new("g1", "A", ["kick"])]);
        var plain = Sound(new SoundNamer(p, null, []), "hat").Path;
        Assert.Equal("one-shot.wav", plain);
        Chain(p, "main", Utility("m1", 0.3));
        var notes = new List<ApplyWarning>();
        var sounds = new SoundNamer(p, null, notes);
        var hat = Sound(sounds, "hat");
        Assert.NotEqual("one-shot.wav", hat.Path);
        Assert.NotNull(hat.Render);
        Assert.Equal(hat.Path, Sound(sounds, "snare").Path);                       // the same Main chain on the same sound: one file
        Chain(p, "group:g1", Utility("u1", 0.4));
        var kick = new SoundNamer(p, null, []).ChainOf("kick");
        Assert.Equal(["u1", "m1"], kick.Devices.Select(d => d.Id));                // the group's, then Main's
        sounds.ReportBaking();
        Assert.Contains(notes, n => n.Code == "bake-approx" && n.Text.StartsWith("Main:"));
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
