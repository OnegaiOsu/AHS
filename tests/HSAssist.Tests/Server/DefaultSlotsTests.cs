using HSAssist.Core.Audio;
using HSAssist.Core.Beats;
using HSAssist.Core.Drums;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Refinement;
using HSAssist.Core.Separation;
using HSAssist.Osu;
using HSAssist.Server;
using static HSAssist.Osu.OsuHitsound;
using static HSAssist.Osu.OsuSampleSet;

namespace HSAssist.Tests.Server;

/// <summary>The osu! sample set and sound a lane starts with: the ones of now for a new lane, the ones of then for a lane from before.</summary>
public sealed class DefaultSlotsTests : IDisposable
{
    private static readonly string[] Types = ["kick", "snare", "clap", "hat", "openhat", "tom", "crash", "ride", "perc"];
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "hsassist-slots-" + Guid.NewGuid().ToString("N"));

    public DefaultSlotsTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private ProjectSession Open(RefineFile refine)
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
        return ProjectSession.FromResult(Path.Combine(_folder, "song.wav"), _folder, result, refine, new StemCache(Path.Combine(_folder, "stems")));
    }

    private ProjectSession New() => Open(new() { InstrumentLanes = [], PlacedOnly = true, AudioHash = "test" });

    /// <summary>A project as 0.2.0 saved it: its lanes say nothing of their slots.</summary>
    private ProjectSession Older() => Open(RefineFile.Parse($$"""
        { "instrumentLanes": [ {{string.Join(", ", Types.Select(t => $$"""{ "id": "{{t}}", "type": "{{t}}", "name": null, "note": null, "colour": null }"""))}} ],
          "placedOnly": true, "audioHash": "test", "formatVersion": 2 }
        """));

    private static (OsuSampleSet, OsuHitsound) Slot(ProjectSession p, string lane)
    {
        var slot = OsuEndpoints.SlotFor(p, OsuEndpoints.SettingsOf(p), lane);
        return (slot.Set, slot.Sound);
    }

    private static readonly (OsuSampleSet, OsuHitsound)[] Now =
        [(Drum, OsuHitsound.Normal), (Soft, Clap), (OsuSampleSet.Normal, Clap), (Soft, Whistle), (Drum, Whistle), (Drum, Clap), (Soft, Finish), (Soft, Whistle), (OsuSampleSet.Normal, Whistle)];

    private static readonly (OsuSampleSet, OsuHitsound)[] Before =
        [(Drum, OsuHitsound.Normal), (OsuSampleSet.Normal, Clap), (OsuSampleSet.Normal, Clap), (Soft, Whistle), (Soft, Finish), (Drum, Whistle), (Soft, Finish), (Soft, Whistle), (OsuSampleSet.Normal, Whistle)];

    [Fact]
    public void A_new_lane_starts_with_the_slots_of_now()
    {
        var p = New();
        foreach (string type in Types) p.AddInstrument(type);
        Assert.Equal(Now, Types.Select(t => Slot(p, t)));
    }

    [Fact]
    public void A_lane_from_before_keeps_its_own_and_one_added_to_that_project_has_the_ones_of_now()
    {
        var p = Older();
        Assert.Equal(Before, Types.Select(t => Slot(p, t)));
        Assert.Equal((Soft, Clap), Slot(p, p.AddInstrument("snare")));
        Assert.Equal((Drum, Whistle), Slot(p, p.AddInstrument("openhat")));
        Assert.Equal((Drum, Clap), Slot(p, p.AddInstrument("tom")));
        Assert.Equal(Before, Types.Select(t => Slot(p, t)));
    }

    [Fact]
    public void So_does_a_project_from_before_lanes_were_added_one_by_one()
    {
        var p = Open(new() { AudioHash = "test" });
        Assert.Equal((OsuSampleSet.Normal, Clap), Slot(p, "snare"));
        p = Open(new() { Instruments = ["snare", "tom"], AudioHash = "test" });
        Assert.Equal([(OsuSampleSet.Normal, Clap), (Drum, Whistle)], new[] { Slot(p, "snare"), Slot(p, "tom") });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Nothing_done_to_a_lane_changes_which_ones_it_has(bool before)
    {
        var p = before ? Older() : New();
        if (!before) foreach (string type in Types) p.AddInstrument(type);
        var slot = before ? (OsuSampleSet.Normal, Clap) : (Soft, Clap);
        p.SetInstrument("snare", "Rim", 40);
        p.SetLaneColour("snare", "#112233");
        p.SetLaneOrder([.. p.Instruments.Reverse()]);
        string copy = p.DuplicateInstrument("snare");
        Assert.Equal(("Rim 2", 40, "#112233"), p.Lanes.Where(l => l.Id == copy).Select(l => (l.Name, l.Note!.Value, l.Colour)).Single());
        Assert.Equal([slot, slot], new[] { Slot(p, "snare"), Slot(p, copy) });
        // The same from the file, which says nothing new about a lane from before.
        Assert.Equal(!before, File.ReadAllText(p.RefinePath).Contains("\"slots\""));
        p = Open(RefineFile.Load(p.RefinePath));
        Assert.Equal([slot, slot], new[] { Slot(p, "snare"), Slot(p, copy) });
        Assert.Equal(before ? Before : Now, Types.Select(t => Slot(p, t)));
    }

    [Fact]
    public void A_duplicate_takes_the_slot_chosen_for_its_track_along()
    {
        var p = New();
        p.AddInstrument("snare");
        p.AddInstrument("hat");
        MidiTracks.SaveAll(p, [new("m1", "MIDI 1", []), new("m2", "MIDI 2", [])]);
        OsuEndpoints.SetSettings(p, OsuEndpoints.SettingsOf(p) with { Slots = new() { ["snare"] = new(Drum, Finish), ["midi:m1"] = new(Soft, Finish) } });
        string snare = p.DuplicateInstrument("snare"), hat = p.DuplicateInstrument("hat");
        LaneCopy.Copy(p, "snare", snare);
        LaneCopy.Copy(p, "hat", hat);
        LaneCopy.Copy(p, "midi:m1", "midi:m2");
        Assert.Equal([(Drum, Finish), (Drum, Finish), (Soft, Whistle), (Soft, Finish)], new[] { "snare", snare, hat, "midi:m2" }.Select(l => Slot(p, l)));
        // One without a choice of its own has none after it either.
        Assert.Equal(["midi:m1", "midi:m2", "snare", snare], OsuEndpoints.SettingsOf(p).Slots.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_export_plays_a_new_snare_as_a_soft_clap_and_an_older_one_as_a_normal_clap()
    {
        string sample = Path.Combine(_folder, "snare.wav");
        AudioFile.WriteWav(sample, SoundFiles.Hit(0.1, 44100, 200));
        foreach (var (p, set) in new[] { (New(), Soft), (Older(), OsuSampleSet.Normal) })
        {
            if (p.Instruments.Count == 0) p.AddInstrument("snare");
            p.SetLaneSamples("snare", [sample]);
            p.AddHits("snare", [1, 2]);
            var layer = Assert.Single(OsuEndpoints.Layers(p, OsuEndpoints.SettingsOf(p), render: false));
            Assert.Equal((set, Clap), (layer.SampleSet, layer.Hitsound));
        }
    }
}
