using AHS.Core.Automation;
using AHS.Osu.Effects;
using AHS.Plugins;
using AHS.Server;

namespace AHS.Tests.Server;

/// <summary>What a track's automation menus list, the merged list of automated controls, clearing, and values typed and shown.</summary>
public sealed class AutomationMenuTests
{
    private static ChainDevice Plugin(string id, string name) => new(id, $@"C:\VST3\{name}.vst3", "class-" + name, name, "Maker", "");
    private static ChainDevice Utility(string id) => new(id, NativeDevices.UtilityPath, "", "Utility", "AHS", NativeDevices.DefaultState(NativeDevices.UtilityPath));
    private static LaneChain Chain() => new([Plugin("q", "Pro-Q 3"), Utility("u1"), Utility("u2")]);

    private static ParameterInfo P(uint id, string title, bool automatable = true) => new(id, title, "", 0, 0, 0.5, automatable, "");
    private static readonly List<ParameterInfo> Known = [P(1, "Band 1 Gain"), P(2, "Band 1 Q"), P(3, "Meter", automatable: false)];

    private static AutomationFile File()
    {
        var f = new AutomationFile();
        f.Set("kick", AutomationParameter.Pan, new([new(0, 0.5)], 0.5));
        f.SetDevice("kick", "u2:0", new([new(0, 0.5)], 0.125, "Utility: Gain", 0.5));
        f.SetDevice("kick", "q:2", new([new(0, 0.5)], 0.125, "Pro-Q 3: Band 1 Q", 0.5));
        f.SetDevice("snare", "q:2", new([new(0, 0.5)], 0.125, "Pro-Q 3: Band 1 Q", 0.5));
        return f;
    }

    [Fact]
    public void Devices_are_the_mixer_then_the_chain_with_what_is_automated_marked()
    {
        var devices = AutomationMenu.Devices(File(), Chain(), "kick");
        Assert.Equal([("Mixer", true), ("Pro-Q 3", true), ("Utility", false), ("Utility 2", true)], devices.Select(d => (d.Name, d.Automated)));
    }

    [Fact]
    public void An_instrument_comes_first_and_a_removed_device_stays_while_its_curves_do()
    {
        var chain = new LaneChain([Utility("u1")]) { Instrument = Plugin("instrument", "Synth") };
        var devices = AutomationMenu.Devices(File(), chain, "snare");
        Assert.Equal(["Mixer", "Synth", "Utility", "Pro-Q 3 (deleted)"], devices.Select(d => d.Name));
        Assert.True(devices[^1].Gone);
        Assert.Equal(["Band 1 Q"], AutomationMenu.Controls(File(), chain, "snare", "q").Select(c => c.Name));
    }

    [Fact]
    public void The_mixers_controls_are_volume_pan_and_pitch()
    {
        var controls = AutomationMenu.Controls(File(), Chain(), "kick", AutomationMenu.Mixer);
        Assert.Equal([("Volume", false), ("Pan", true), ("Pitch", false)], controls.Select(c => (c.Name, c.Automated)));
    }

    [Fact]
    public void A_groups_mixer_has_the_volume_alone_and_its_devices_all_of_theirs()
    {
        var file = new AutomationFile();
        file.Set("group:g1", AutomationParameter.Volume, new([new(0, 50)], 0));
        Assert.Equal([("Volume", true)], AutomationMenu.Controls(file, Chain(), "group:g1", AutomationMenu.Mixer).Select(c => (c.Name, c.Automated)));
        Assert.Equal(["Mixer: Volume"], AutomationMenu.Automated(file, Chain(), "group:g1").Select(c => c.FullName));
        Assert.Equal(AutomationMenu.Controls(file, Chain(), "kick", "u1").Select(c => c.Name), AutomationMenu.Controls(file, Chain(), "group:g1", "u1").Select(c => c.Name));
        Assert.Equal(3, AutomationMenu.Controls(file, Chain(), "main", AutomationMenu.Mixer).Count);
    }

    [Fact]
    public void A_plug_ins_controls_are_those_it_lets_automate_and_before_they_are_read_the_ones_with_a_curve_or_a_hand_on_them()
    {
        Assert.Equal([("Band 1 Gain", false), ("Band 1 Q", true)], AutomationMenu.Controls(File(), Chain(), "kick", "q", Known).Select(c => (c.Name, c.Automated)));
        Assert.Equal(["Band 1 Q", "Output"], AutomationMenu.Controls(File(), Chain(), "kick", "q", null, [("q:9", "Pro-Q 3: Output"), ("u1:0", "Utility: Gain")]).Select(c => c.Name));
    }

    private static ParameterInfo V(uint id, string title, double value, double @default = 0.5, int steps = 0) => new(id, title, "", steps, @default, value, true, "");

    [Fact]
    public void Changed_is_away_from_the_default_by_more_than_rounding()
    {
        Assert.False(AutomationMenu.Changed(V(1, "Gain", 0.5)));
        Assert.False(AutomationMenu.Changed(V(1, "Gain", 0.50001)));
        Assert.True(AutomationMenu.Changed(V(1, "Gain", 0.51)));
        Assert.False(AutomationMenu.Changed(V(2, "Shape", 0.334, 0.3333, 3)));
        Assert.True(AutomationMenu.Changed(V(2, "Shape", 0.667, 0.3333, 3)));
        Assert.True(AutomationMenu.Changed(V(3, "On", 1, 0, 1)));
        Assert.False(AutomationMenu.Changed(V(4, "A number of a list without end", 0.0001, 0, int.MaxValue)));
    }

    [Fact]
    public void An_unfolded_plug_in_lists_what_is_changed_or_automated()
    {
        List<ParameterInfo> all = [V(1, "Gain", 0.5), V(2, "Frequency", 0.7), V(3, "Q", 0.5), V(4, "Shape", 0.5)];
        var kept = new List<uint>();
        List<string> Titles(string search = "", bool showAll = false) => [.. AutomationMenu.Listed(all, search, showAll, x => x.Id == 4, kept).Select(x => x.Title)];
        Assert.Equal(["Frequency", "Shape"], Titles());
        // A search reaches one that is not changed; Show all lists them in the plug-in's order.
        Assert.Equal(["Gain"], Titles("ga"));
        Assert.Equal(["Gain", "Frequency", "Q", "Shape"], Titles(showAll: true));
        Assert.Equal(["Frequency", "Shape"], Titles());
        // Turned: it joins at the end. Back at its default it stays, until the card is unfolded anew.
        all[0] = all[0] with { Value = 0.6 };
        Assert.Equal(["Frequency", "Shape", "Gain"], Titles());
        all[0] = all[0] with { Value = 0.5 };
        all[1] = all[1] with { Value = 0.5 };
        Assert.Equal(["Frequency", "Shape", "Gain"], Titles());
        kept.Clear();
        Assert.Equal(["Shape"], Titles());
    }

    [Fact]
    public void The_control_chooser_lists_the_changed_the_automated_and_the_one_shown()
    {
        List<ParameterInfo> values = [V(1, "Band 1 Gain", 0.5), V(2, "Band 1 Q", 0.5), V(4, "Output", 0.8), V(5, "Mix", 0.5), V(6, "Scale", 0.5)];
        var controls = AutomationMenu.Controls(File(), Chain(), "kick", "q", values);
        Assert.Equal(5, controls.Count);
        Assert.Equal(["Band 1 Q", "Output", "Mix"], AutomationMenu.Short(controls, values, "q:5").Select(c => c.Name));
        Assert.Equal(["Band 1 Q"], AutomationMenu.Short(controls, null, null).Select(c => c.Name));
    }

    [Fact]
    public void Automated_only_merges_every_device_into_one_list_in_the_chains_order()
    {
        var file = File();
        file.SetOverride(AutomationFile.DeviceKeyOf("kick", "u2:0"), true);
        var all = AutomationMenu.Automated(file, Chain(), "kick");
        Assert.Equal(["Mixer: Pan", "Pro-Q 3: Band 1 Q", "Utility 2: Gain"], all.Select(c => c.FullName));
        Assert.Equal([false, false, true], all.Select(c => c.Overridden));
        Assert.Empty(AutomationMenu.Automated(file, Chain(), "hat"));
    }

    [Fact]
    public void A_device_opens_on_the_control_shown_last_then_an_automated_one_then_its_first()
    {
        var controls = AutomationMenu.Controls(File(), Chain(), "kick", "q", Known);
        Assert.Equal("q:1", AutomationMenu.First(controls, "q:1", known: false)?.Key);
        Assert.Equal("q:2", AutomationMenu.First(controls, "q:77", known: false)?.Key);
        var plain = AutomationMenu.Controls(File(), Chain(), "hat", "q", Known);
        Assert.Null(AutomationMenu.First(plain, null, known: false));
        Assert.Equal("q:1", AutomationMenu.First(plain, null, known: true)?.Key);
    }

    [Fact]
    public void Clearing_one_a_device_or_the_track_leaves_the_rest()
    {
        var file = File();
        Assert.True(AutomationMenu.Clear(file, "kick", AutomationMenu.Controls(file, Chain(), "kick", "q", Known)[1]));
        Assert.False(file.HasDevice("kick", "q:2"));
        Assert.True(file.HasDevice("kick", "u2:0"));
        Assert.False(AutomationMenu.Clear(file, "kick", AutomationMenu.Controls(file, Chain(), "kick", AutomationMenu.Mixer)[0]));

        file = File();
        file.SetDevice("kick", "q:1", new([new(0, 0.5)], 0.125, "Pro-Q 3: Band 1 Gain", 0.5));
        Assert.Equal(2, AutomationMenu.ClearDevice(file, "kick", "q"));
        Assert.Equal(["Mixer: Pan", "Utility 2: Gain"], AutomationMenu.Automated(file, Chain(), "kick").Select(c => c.FullName));

        Assert.Equal(2, AutomationMenu.ClearTrack(file, "kick"));
        Assert.Empty(AutomationMenu.Automated(file, Chain(), "kick"));
        Assert.True(file.HasDevice("snare", "q:2"));
    }

    [Fact]
    public void A_cleared_curve_takes_its_override_along_so_the_next_one_plays()
    {
        var file = File();
        file.SetOverride("kick", AutomationParameter.Pan, true);
        file.SetOverride(AutomationFile.DeviceKeyOf("kick", "u2:0"), true);
        AutomationMenu.ClearTrack(file, "kick");
        Assert.Empty(file.Overridden);
        file.Set("kick", AutomationParameter.Pan, new([new(0, -1)], 0.5));
        Assert.Equal(-1, file.At("kick", 0).Pan);
    }

    [Theory]
    [InlineData(AutomationParameter.Volume, 82.5, "82.5 %")]
    [InlineData(AutomationParameter.Pan, 0, "C")]
    [InlineData(AutomationParameter.Pan, -0.5, "25L")]
    [InlineData(AutomationParameter.Pan, 1, "50R")]
    [InlineData(AutomationParameter.Pitch, -3, "-3 st")]
    [InlineData(AutomationParameter.Pitch, 24, "24 st")]
    public void Mixer_values_read_with_their_unit_and_back(AutomationParameter parameter, double value, string text)
    {
        Assert.Equal(text, AutomationMenu.Text(parameter, null, false, value));
        Assert.Equal(value, AutomationMenu.Parse(parameter, null, false, text));
    }

    [Fact]
    public void Device_values_read_in_the_devices_unit_or_as_a_share_of_the_range()
    {
        var gain = AutomationMenu.NativeOf(Chain(), "u1:0");
        Assert.Equal("Gain", gain?.Title);
        Assert.Equal("0 dB", AutomationMenu.Text(default, gain, true, 0.75));
        Assert.Equal(0.5, AutomationMenu.Parse(default, gain, true, "-12 dB"));
        var mono = AutomationMenu.NativeOf(Chain(), "u1:2");
        Assert.Equal("On", AutomationMenu.Text(default, mono, true, 1));
        Assert.Equal(0, AutomationMenu.Parse(default, mono, true, "off"));
        Assert.Null(AutomationMenu.NativeOf(Chain(), "q:1"));
        Assert.Equal("37.5 %", AutomationMenu.Text(default, null, true, 0.375));
        Assert.Equal(0.375, AutomationMenu.Parse(default, null, true, "37,5"));
    }

    [Fact]
    public void An_effects_frequencies_times_and_choices_read_as_people_write_them()
    {
        var chain = new LaneChain([new("f", "native:filter", "", "Filter", "AHS", ""), new("r", "native:reverb", "", "Short reverb", "AHS", "")]);
        var type = AutomationMenu.NativeOf(chain, "f:0");
        var cutoff = AutomationMenu.NativeOf(chain, "f:1");
        var decay = AutomationMenu.NativeOf(chain, "r:1");
        Assert.Equal(["Type", "Cutoff", "Resonance"], AutomationMenu.Controls(File(), chain, "kick", "f").Select(c => c.Name));
        Assert.Equal(["20 Hz", "632 Hz", "20 kHz"], ((double[])[0, 0.5, 1]).Select(v => AutomationMenu.Text(default, cutoff, true, v)));
        Assert.Equal(0.5, AutomationMenu.Parse(default, cutoff, true, "632.456")!.Value, 5);
        Assert.Equal(1, AutomationMenu.Parse(default, cutoff, true, "20 kHz"));
        Assert.Equal(["100 ms", "447 ms", "2 s"], ((double[])[0, 0.5, 1]).Select(v => AutomationMenu.Text(default, decay, true, v)));
        Assert.Equal(1, AutomationMenu.Parse(default, decay, true, "2 s"));
        Assert.Equal(["Low pass", "Band pass", "High pass"], ((double[])[0, 0.5, 1]).Select(v => AutomationMenu.Text(default, type, true, v)));
        Assert.Equal(0.5, AutomationMenu.Parse(default, type, true, "band"));
        Assert.Null(AutomationMenu.Parse(default, type, true, "notch"));
        // A step is as wide everywhere on the scale: octaves for a frequency, a share of the range for a time.
        Assert.Equal("1.25 oct", AutomationMenu.StepText(default, cutoff, true, 0.1254));
        Assert.Equal("12.5 %", AutomationMenu.StepText(default, decay, true, 0.125));
        Assert.Equal("By choice", AutomationMenu.StepText(default, type, true, 0.5));
        Assert.Equal((0.5, 0.5), AutomationMenu.StepRange(default, type, true));
        Assert.Equal((0.5, 0.005), AutomationMenu.StepRange(default, cutoff, true));
    }

    [Theory]
    [InlineData("")]
    [InlineData("loud")]
    [InlineData("5 6")]
    [InlineData("5 dB")]
    public void What_is_no_value_is_refused(string typed) => Assert.Null(AutomationMenu.Parse(AutomationParameter.Volume, null, false, typed));

    [Theory]
    [InlineData("Band 1 Gain", "1", true)]
    [InlineData("Band 12 Gain", "1", false)]
    [InlineData("Band 21 Gain", "1", false)]
    [InlineData("Osc12 Level 1", "1", true)]
    [InlineData("Band 12 Gain", "band", true)]
    [InlineData("Band 12 Gain", "q", false)]
    public void A_typed_number_finds_that_number_only(string name, string word, bool found) => Assert.Equal(found, AutomationMenu.Matches(name, word));

    [Fact]
    public void A_typed_value_is_held_in_range() => Assert.Equal(100, AutomationMenu.Parse(AutomationParameter.Volume, null, false, "400"));

    [Fact]
    public void The_step_reads_in_the_unit_it_rounds()
    {
        Assert.Equal("Smooth", AutomationMenu.StepText(AutomationParameter.Volume, null, false, 0));
        Assert.Equal("25 L/R", AutomationMenu.StepText(AutomationParameter.Pan, null, false, 0.5));
        Assert.Equal("1 st", AutomationMenu.StepText(AutomationParameter.Pitch, null, false, 1));
        Assert.Equal("6 dB", AutomationMenu.StepText(default, AutomationMenu.NativeOf(Chain(), "u1:0"), true, 0.125));
        Assert.Equal("12.5 %", AutomationMenu.StepText(default, null, true, 0.125));
    }
}
