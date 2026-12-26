using HSAssist.Core.Audio;
using HSAssist.Core.Automation;
using HSAssist.Core.Beats;
using HSAssist.Server;

namespace HSAssist.Tests.Server;

/// <summary>What an exported note's render is told: the song's tempo and place in the bar, and automation that moves during the note.</summary>
public sealed class RenderTransportTests
{
    private static BeatGrid Grid(double bpm, double origin = 0.5, int beats = 64) =>
        new([.. Enumerable.Range(0, beats).Select(i => origin + i * 60 / bpm)], 4, [], origin + beats * 60 / bpm);

    [Fact]
    public void A_note_renders_at_the_songs_tempo_and_its_place_in_the_bar()
    {
        var grid = Grid(174);
        double beat = 60 / 174.0;
        var (bpm, phase, perBar) = ChainEndpoints.MusicalAt(grid, 0.5 + 5.5 * beat);     // bar 2, beat 2 and a half
        Assert.Equal(174, bpm, 2);
        Assert.Equal(1.5, phase, 3);
        Assert.Equal(4, perBar);
        // The same place in another bar: the same transport, so the same cached file.
        Assert.Equal((bpm, phase, perBar), ChainEndpoints.MusicalAt(grid, 0.5 + 13.5 * beat));
    }

    [Fact]
    public void Without_a_grid_a_note_renders_at_120()
    {
        Assert.Equal((120.0, 0.0, 4), ChainEndpoints.MusicalAt((BeatGrid?)null, 3));
    }

    [Fact]
    public void A_parameter_curve_during_a_note_is_kept_only_where_it_changes()
    {
        var automation = new AutomationFile();
        automation.SetDevice("midi:m1", "synth:7", new DeviceCurve([new(1.0, 0.2), new(1.5, 0.2), new(2.0, 0.8)], 0, "Comb", 0.5));
        var span = automation.DeviceSpan("midi:m1", "synth:7", 1.0, 1.2);
        Assert.Equal((0.0, 0.2), span[0]);
        Assert.Equal(0.8, span[^1].Value, 6);
        Assert.True(span.Count > 10 && span.Count < 60);       // the ramp from 1.5 s, not one point per step
        Assert.All(span.Zip(span.Skip(1)), pair => Assert.NotEqual(pair.First.Value, pair.Second.Value));
        Assert.Empty(automation.DeviceSpan("midi:m1", "synth:8", 1.0, 1.2));
    }

    [Fact]
    public void An_instruments_automation_gives_its_start_values_and_ramps_only_when_it_moves()
    {
        var automation = new AutomationFile();
        automation.SetDevice("midi:m1", "synth:7", new DeviceCurve([new(0, 0.1), new(4, 0.9)], 0, "Cutoff", 0.5));
        automation.SetDevice("midi:m1", "synth:9", new DeviceCurve([new(0, 0.3)], 0, "Mix", 0.5));
        automation.SetDevice("midi:m1", "fx:2", new DeviceCurve([new(0, 0.3), new(4, 1)], 0, "Other device", 0.5));
        var instrument = new HSAssist.Plugins.ChainDevice("synth", "C:/x.vst3", "cid", "Serum 2", "Xfer", "");
        var (start, ramps) = ChainEndpoints.InstrumentAutomation(automation, "midi:m1", instrument, 2, 0.5);
        Assert.Equal([7u, 9u], start.Keys.Order());
        Assert.Equal(0.5, start[7], 3);
        var ramp = Assert.Single(ramps!);          // the flat curve needs no ramp; the other device's is not the instrument's
        Assert.Equal(7u, ramp.Id);
        Assert.True(ramp.At(0.4) > ramp.At(0));
    }

    [Fact]
    public void Two_renders_the_same_within_16_bit_rounding_are_one_sound()
    {
        var a = new AudioBuffer(44100, [[0.1f, 0.2f, 0.3f], [0.1f, 0.2f, 0.3f]]);
        var same = new AudioBuffer(44100, [[0.1f, 0.20003f, 0.3f], [0.1f, 0.2f, 0.3f]]);
        var moved = new AudioBuffer(44100, [[0.1f, 0.25f, 0.3f], [0.1f, 0.2f, 0.3f]]);
        Assert.True(PackedSound.Same(a, same, ChainEndpoints.SameToOsu));
        Assert.False(PackedSound.Same(a, moved, ChainEndpoints.SameToOsu));
        Assert.False(PackedSound.Same(a, new AudioBuffer(44100, [[0.1f, 0.2f], [0.1f, 0.2f]]), ChainEndpoints.SameToOsu));
    }
}
