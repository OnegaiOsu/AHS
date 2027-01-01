using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using AHS.Plugins;
using AHS.Server;

namespace AHS.Tests.Server;

/// <summary>A Serum 2 window that was only opened is no change; everything done in it is one. The states are made up, in Serum's form.</summary>
public sealed class PluginStateTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"ahs-state-{Guid.NewGuid():N}");
    private string ChainsPath => Path.Combine(_folder, ChainFile.DefaultName);
    private readonly string _plugin;

    public PluginStateTests()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(_plugin = Path.Combine(_folder, "synth.vst3"), "");
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    // ---- A state as Serum 2 writes it -------------------------------------------------------------

    private static void Cbor(MemoryStream to, object? value)
    {
        void Head(int kind, int length)
        {
            if (length < 24) { to.WriteByte((byte)(kind << 5 | length)); return; }
            to.WriteByte((byte)(kind << 5 | 25));
            to.WriteByte((byte)(length >> 8));
            to.WriteByte((byte)length);
        }
        switch (value)
        {
            case int n: Head(0, n); break;
            case bool b: to.WriteByte((byte)(b ? 0xF5 : 0xF4)); break;
            case float f: { var bytes = new byte[5]; bytes[0] = 0xFA; BinaryPrimitives.WriteSingleBigEndian(bytes.AsSpan(1), f); to.Write(bytes); break; }
            case double d: { var bytes = new byte[9]; bytes[0] = 0xFB; BinaryPrimitives.WriteDoubleBigEndian(bytes.AsSpan(1), d); to.Write(bytes); break; }
            case string s: Head(3, s.Length); to.Write(Encoding.UTF8.GetBytes(s)); break;
            case byte[] raw: Head(2, raw.Length); to.Write(raw); break;
            case object?[] list: Head(4, list.Length); foreach (var x in list) Cbor(to, x); break;
            case Dictionary<string, object?> map: Head(5, map.Count); foreach (var (k, v) in map) { Cbor(to, k); Cbor(to, v); } break;
            default: throw new ArgumentException("not used here");
        }
    }

    private static byte[] Half(string component, string product, object settings)
    {
        var body = new MemoryStream();
        Cbor(body, settings);
        byte[] plain = body.ToArray();
        string hash = Convert.ToHexString(MD5.HashData(plain)).ToLowerInvariant();
        byte[] head = Encoding.UTF8.GetBytes($$"""{"component":"{{component}}","hash":"{{hash}}","product":"{{product}}","version":10}""");
        var all = new MemoryStream();
        var w = new BinaryWriter(all);
        w.Write("XferJson\0"u8); w.Write((long)head.Length); w.Write(head); w.Write(plain.Length); w.Write(2);
        // A Zstandard frame with its one block stored as it is.
        w.Write(0xFD2FB528); w.Write((byte)0xA0); w.Write(plain.Length);
        int block = plain.Length << 3 | 1;
        w.Write((byte)block); w.Write((byte)(block >> 8)); w.Write((byte)(block >> 16)); w.Write(plain);
        return all.ToArray();
    }

    private sealed record Patch(double Ratio = 3.257135283448707, double Phasor = 0.79, double Volume = 0.5, string Preset = "Keys", byte[]? Table = null,
                                double ShapeY = 0.25, bool On = true, string Product = "Serum2", object? Cut = null)
    {
        public string State
        {
            get
            {
                byte[] a = Half("processor", Product, new Dictionary<string, object?>
                {
                    ["FXRack0"] = new object?[] { new Dictionary<string, object?> { ["FXChorus"] = new Dictionary<string, object?> { ["lfophasor"] = Phasor, ["on"] = On } },
                                                  new Dictionary<string, object?> { ["kParamRatio"] = Ratio, ["kParamVolume"] = Volume, ["kParamCut"] = Cut ?? 1 } },
                    ["LFO0"] = new Dictionary<string, object?> { ["points"] = new object?[] { 0, 0.5f, ShapeY } },
                    ["table"] = Table ?? [1, 2, 3],
                });
                byte[] b = Half("controller", Product, new Dictionary<string, object?> { ["presetName"] = Preset, ["defaults"] = new object?[] { Ratio } });
                var all = new MemoryStream();
                var w = new BinaryWriter(all);
                w.Write("V3ST"u8); w.Write(1); w.Write(a.Length); w.Write(a); w.Write(b.Length); w.Write(b);
                return Convert.ToBase64String(all.ToArray());
            }
        }
    }

    private static readonly Patch Saved = new();
    /// <summary>The same settings as Serum gives them back after a window was open.</summary>
    private static readonly Patch Opened = new(Ratio: 3.257135283448706, Phasor: 0.53);

    // ---- The comparison ----------------------------------------------------------------------------

    [Fact]
    public void Another_last_digit_and_where_the_chorus_stands_are_no_change()
    {
        Assert.NotEqual(Saved.State, Opened.State);
        Assert.True(PluginState.Same(Saved.State, Opened.State));
        Assert.True(PluginState.Same(Opened.State, Saved.State));
    }

    public static TheoryData<string> Changes => new() { "knob", "a hair", "to zero", "preset", "preset name", "table", "shape", "switch", "kind" };

    private static Patch Changed(string what) => what switch
    {
        "knob" => Opened with { Volume = 0.6 },
        "a hair" => Opened with { Volume = 0.5000001 },            // less than any knob's smallest step
        "to zero" => Opened with { Volume = 0 },
        "preset" => Opened with { Volume = 0.1, Preset = "Organ", ShapeY = 0.9 },
        "preset name" => Opened with { Preset = "Organ" },
        "table" => Opened with { Table = [1, 2, 4] },
        "shape" => Opened with { ShapeY = 0.26 },
        "switch" => Opened with { On = false },
        _ => Opened with { Cut = "1" },
    };

    [Theory, MemberData(nameof(Changes))]
    public void Every_change_counts_also_one_that_moves_no_knob(string what)
    {
        Assert.False(PluginState.Same(Saved.State, Changed(what).State));
        Assert.False(PluginState.Same(Changed(what).State, Saved.State));
    }

    [Fact]
    public void A_state_that_cannot_be_read_is_a_change()
    {
        Assert.False(PluginState.Same((Saved with { Product = "Other" }).State, (Opened with { Product = "Other" }).State));        // an unknown plug-in
        Assert.False(PluginState.Same("QUJD", "QUJE"));
        Assert.False(PluginState.Same("", Saved.State));
        Assert.False(PluginState.Same("not base64!", Saved.State));
        byte[] bytes = Convert.FromBase64String(Opened.State);
        for (int cut = 1; cut < bytes.Length; cut += 7) Assert.False(PluginState.Same(Saved.State, Convert.ToBase64String(bytes[..^cut])));
        Assert.True(PluginState.Same("QUJD", "QUJD"));
    }

    // ---- Where they differ -------------------------------------------------------------------------

    [Fact]
    public void The_places_two_states_differ_in_are_named()
    {
        string[] Of(Patch a, Patch b) => [.. PluginState.Places(a.State, b.State)!.Order()];
        Assert.Empty(Of(Saved, Opened));
        Assert.Equal(["FXRack0/1/kParamVolume"], Of(Saved, Opened with { Volume = 0.6 }));
        Assert.Equal(["FXRack0/0/FXChorus/on", "LFO0/points/2", "presetName", "table"], Of(Saved, Opened with { On = false, ShapeY = 0.3, Preset = "Organ", Table = [1, 2, 3, 4] }));
        Assert.Null(PluginState.Places(Saved.State, (Opened with { Cut = "1" }).State));               // another kind of value
        Assert.Null(PluginState.Places(Saved.State, (Opened with { Cut = new object?[] { 1 } }).State));
    }

    [Fact]
    public void In_any_other_state_they_are_bytes()
    {
        Assert.Empty(PluginState.Places("QUJD", "QUJD")!);
        Assert.Equal(["byte 2"], PluginState.Places("QUJD", "QUJE")!);
        Assert.Null(PluginState.Places("QUJD", "QUJDRA=="));               // longer
        Assert.Null(PluginState.Places("", "QUJD"));
        Assert.Null(PluginState.Places("not base64!", "QUJD"));
        Assert.Null(PluginState.Places(Convert.ToBase64String(new byte[1000]), Convert.ToBase64String(Enumerable.Repeat((byte)1, 1000).ToArray())));      // everywhere
        // Another plug-in's, in the same bundle.
        Assert.NotEmpty(PluginState.Places((Saved with { Product = "Other" }).State, (Saved with { Product = "Other", Phasor = 0.8 }).State)!);
    }

    /// <summary>The Hyper/Dimension's four LFOs go on while notes sound, as the chorus's does.</summary>
    [Fact]
    public void Where_the_LFOs_of_the_hyper_effect_stand_is_no_change()
    {
        string With(string effect, double at, double mix) => (Opened with { Cut = new Dictionary<string, object?> { [effect] = new Dictionary<string, object?>
            { ["lfo"] = new object?[] { new object?[] { at, 0.2 }, new object?[] { 0.3, at } }, ["mix"] = mix } } }).State;
        Assert.True(PluginState.Same(With("FXHyperD", 0.1, 0.5), With("FXHyperD", 0.7, 0.5)));
        Assert.Empty(PluginState.Places(With("FXHyperD", 0.1, 0.5), With("FXHyperD", 0.7, 0.5))!);
        Assert.False(PluginState.Same(With("FXHyperD", 0.1, 0.5), With("FXHyperD", 0.1, 0.6)));
        Assert.Equal(["FXRack0/1/kParamCut/FXHyperD/mix"], PluginState.Places(With("FXHyperD", 0.1, 0.5), With("FXHyperD", 0.7, 0.6))!);
        // The same name anywhere else may be a knob's.
        Assert.False(PluginState.Same(With("FXOther", 0.1, 0.5), With("FXOther", 0.7, 0.5)));
        Assert.Equal(2, PluginState.Places(With("FXOther", 0.1, 0.5), With("FXOther", 0.7, 0.5))!.Count);
    }

    /// <summary>Serum leaves out a knob that is on its default.</summary>
    [Fact]
    public void A_value_that_only_one_of_them_has_is_a_place()
    {
        string With(params (string Name, object? Value)[] knobs) => (Opened with { Cut = knobs.ToDictionary(k => k.Name, k => k.Value) }).State;
        string[] Of(string a, string b) { string[] places = [.. PluginState.Places(a, b)!.Order()]; Assert.Equal(places, PluginState.Places(b, a)!.Order()); return places; }
        Assert.Equal(["FXRack0/1/kParamCut/pan"], Of(With(("volume", 0.5)), With(("volume", 0.5), ("pan", 0.1))));
        Assert.Equal(["FXRack0/1/kParamCut/pan"], Of(With(("pan", 0.2), ("volume", 0.5)), With(("pan", 0.1), ("volume", 0.5))));
        Assert.Equal(["FXRack0/1/kParamCut/pan", "FXRack0/1/kParamCut/volume"], Of(With(("volume", 0.5), ("rate", 1)), With(("pan", 0.1), ("volume", 0.6), ("rate", 1))));
        Assert.Equal(["FXRack0/1/kParamCut/pan"], Of(With(), With(("pan", 0.1))));
        Assert.Equal(["FXRack0/1/kParamCut/lfo/0", "FXRack0/1/kParamCut/lfo/1"], Of(With(), With(("lfo", new object?[] { 0.1, 0.2 }))));
        Assert.Empty(Of(With(), With(("lfophasor", 0.1))));
        Assert.False(PluginState.Same(With(), With(("pan", 0.1))));
        // And in a text, where each has its name.
        string place = Assert.Single(Of(Written("pan=0.1 rate=2"), Written("pan=0.2 rate=2")));
        Assert.Equal([place], Of(Written("rate=2"), Written("pan=0.2 rate=2")));
        Assert.Equal([place], Of(Written("volume=1 rate=2"), Written("volume=1 pan=0.2 rate=2")));
        Assert.Null(PluginState.Places(Written("volume=1 rate=2"), Written("pan=0.2 rate=2")));           // one in place of another
    }

    /// <summary>Settings that are text.</summary>
    internal static string Written(string processor, string controller = "")
    {
        byte[] one = Encoding.UTF8.GetBytes(processor), two = Encoding.UTF8.GetBytes(controller);
        return Convert.ToBase64String([.. "V3ST"u8, .. BitConverter.GetBytes(1), .. BitConverter.GetBytes(one.Length), .. one, .. BitConverter.GetBytes(two.Length), .. two]);
    }

    [Theory]
    [InlineData("0.25", "0.123456")]
    [InlineData("0.25", "0.26")]
    [InlineData("0.25", "-1E-05")]
    [InlineData("0.123456", "1")]
    public void In_a_state_that_is_text_they_are_its_numbers(string from, string to)
    {
        // The same place however long it is written, and its neighbour is another.
        static string Patch(string mix, string tune = "0.5") => $"<osc1 mix='{mix}' tune='{tune}' name='Pad'/>";
        string place = Assert.Single(PluginState.Places(Written(Patch("0.7")), Written(Patch("0.71")))!);
        Assert.Equal([place], PluginState.Places(Written(Patch(from)), Written(Patch(to)))!);
        string next = Assert.Single(PluginState.Places(Written(Patch("0.7", from)), Written(Patch("0.7", to)))!);
        Assert.NotEqual(place, next);
        Assert.True(PluginState.Places(Written(Patch(from, from)), Written(Patch(to, to)))!.SetEquals([place, next]));
        Assert.NotEqual(place, Assert.Single(PluginState.Places(Written("", Patch(from)), Written("", Patch(to)))!));
    }

    [Theory]
    [InlineData("name=Pad 2", "name=Organ 2")]
    [InlineData("list=1 2 3", "list=1 2 3 4")]
    [InlineData("list=1 2 3", "list=1 2")]
    [InlineData("list=", "list=1")]
    [InlineData("on=0.25", "on=off")]
    [InlineData("on=0.25", "on=NaN")]
    [InlineData("steps=0101", "steps=01011")]
    [InlineData("steps=1111111111111111111111111111", "steps=11111111111111111111111111112")]
    public void What_cannot_be_told_by_a_number_has_no_place(string from, string to)
    {
        Assert.Null(PluginState.Places(Written(from), Written(to)));
        Assert.Null(PluginState.Places(Written($"own=0.1 {from}"), Written($"own=0.1234 {to}")));
    }

    [Fact]
    public void A_number_is_another_place_once_the_text_around_it_changed()
    {
        // What was the third number is the fourth now, and the fourth is the third one's neighbour.
        string Place(string text, string from, string to) => Assert.Single(PluginState.Places(Written(text.Replace("X", from)), Written(text.Replace("X", to)))!);
        Assert.NotEqual(Place("1 2 X 4", "0.5", "0.75"), Place("1,2 X 4", "0.5", "0.75"));
        Assert.NotEqual(Place("a=1 b=X", "0.5", "0.75"), Place("a=1 c=X", "0.5", "0.75"));
        Assert.NotEqual(Place("1 X", "0.5", "0.75"), Place("1 X 2", "0.5", "0.75"));
        // In what is no text there are none.
        Assert.Null(PluginState.Places(Written("one\0 5"), Written("one\0 55")));
    }

    [Fact]
    public void A_state_without_the_processors_half_is_empty()
    {
        static string Bundle(byte[] processor, byte[] controller) =>
            Convert.ToBase64String([.. "V3ST"u8, .. BitConverter.GetBytes(1), .. BitConverter.GetBytes(processor.Length), .. processor, .. BitConverter.GetBytes(controller.Length), .. controller]);
        Assert.True(PluginState.IsEmpty(""));
        Assert.True(PluginState.IsEmpty(Bundle([], [])));
        Assert.True(PluginState.IsEmpty(Bundle([], [1, 2, 3])));
        Assert.False(PluginState.IsEmpty(Bundle([1], [])));
        Assert.False(PluginState.IsEmpty(Saved.State));
        Assert.False(PluginState.IsEmpty("QUJD"));
    }

    // ---- In a project ------------------------------------------------------------------------------

    private void Project(params string[] lanes)
    {
        var chains = ChainFile.Empty();
        foreach (string lane in lanes)
            chains.Lanes[lane] = new LaneChain([new("fx", _plugin, "c", "Serum 2 FX", "", Saved.State)]) { Instrument = new("instrument", _plugin, "c", "Serum 2", "", Saved.State) };
        chains.Save(ChainsPath);
    }

    private static readonly RenderRules Rules = new();
    /// <summary>What decides whether the lane's sounds are rendered again.</summary>
    private (string?, string?) Keys(string lane) => (ChainFile.Load(ChainsPath).Of(lane).NoteKey(Rules), ChainFile.Load(ChainsPath).Of(lane).Key(Rules));
    private string StateOf(string lane) => ChainFile.Load(ChainsPath).Of(lane).Instrument!.State;

    [Fact]
    public void A_window_opened_and_closed_leaves_the_project_and_its_sounds_as_they_are()
    {
        Project("midi:m1");
        var (keys, file) = (Keys("midi:m1"), File.ReadAllBytes(ChainsPath));
        ChainEndpoints.SetState(_folder, "midi:m1", "instrument", Opened.State);
        ChainEndpoints.SetState(_folder, "midi:m1", "fx", Opened.State);
        ChainEndpoints.SetState(_folder, "midi:m1", "instrument", (Opened with { Phasor = 0.1 }).State);       // and once more
        Assert.Equal(file, File.ReadAllBytes(ChainsPath));
        Assert.Equal(keys, Keys("midi:m1"));
    }

    [Theory, MemberData(nameof(Changes))]
    public void A_change_in_the_window_is_kept_as_the_plugin_wrote_it(string what)
    {
        Project("midi:m1");
        var keys = Keys("midi:m1");
        ChainEndpoints.SetState(_folder, "midi:m1", "instrument", Changed(what).State);
        ChainEndpoints.SetState(_folder, "midi:m1", "fx", Changed(what).State);
        Assert.Equal(Changed(what).State, StateOf("midi:m1"));
        Assert.NotEqual(keys.Item1, Keys("midi:m1").Item1);
        Assert.NotEqual(keys.Item2, Keys("midi:m1").Item2);
    }

    [Fact]
    public void Of_two_windows_only_the_one_changed_is_a_change()
    {
        Project("midi:m1", "midi:m2");
        var (one, two) = (Keys("midi:m1"), Keys("midi:m2"));
        ChainEndpoints.SetState(_folder, "midi:m1", "instrument", Opened.State);
        ChainEndpoints.SetState(_folder, "midi:m2", "instrument", Changed("knob").State);
        Assert.Equal(one, Keys("midi:m1"));
        Assert.NotEqual(two, Keys("midi:m2"));
    }

    [Fact]
    public void After_an_undo_and_a_redo_the_window_is_compared_with_what_is_there()
    {
        Project("midi:m1");
        byte[] before = File.ReadAllBytes(ChainsPath);
        var keys = Keys("midi:m1");
        ChainEndpoints.SetState(_folder, "midi:m1", "instrument", Changed("knob").State);
        var (after, changed) = (File.ReadAllBytes(ChainsPath), Keys("midi:m1"));
        AHS.Core.IO.AtomicFile.WriteAllText(ChainsPath, Encoding.UTF8.GetString(before));                       // undo
        ChainEndpoints.SetState(_folder, "midi:m1", "instrument", Opened.State);
        Assert.Equal(keys, Keys("midi:m1"));
        AHS.Core.IO.AtomicFile.WriteAllText(ChainsPath, Encoding.UTF8.GetString(after));                        // redo
        ChainEndpoints.SetState(_folder, "midi:m1", "instrument", (Changed("knob") with { Ratio = Saved.Ratio }).State);
        Assert.Equal(changed, Keys("midi:m1"));
        ChainEndpoints.SetState(_folder, "midi:m1", "instrument", Opened.State);                                // turned back by hand: a change again
        Assert.Equal(Opened.State, StateOf("midi:m1"));
    }

    // ---- The unpacker ------------------------------------------------------------------------------

    [Theory]
    [InlineData(1200, "423FED535425DCBA9DE4F0E0E0F43BBA64E3D5E7D1E610132A31AA870D6FA332",
        "KLUv/WCwA0UOAIYaOhOgpSAP6N/xweolQopkkk2y+l+hNgAyADMAHzTa3/AMel1pMq5+xkmoOTsUL2OGMMxJ78L0KqOkk/GT5XVlyIzvNcy4C65HGWKBwcAAICAC6Iw/2M6w9yTDhMwustkUJcOXstex5AySq923a13GJWMkWEYQn9UqAw/RWLuMsp1C4TQzJ+OxAt46mGE51ZJRZ5tdkYLVYMMhtjLIPwZ5LYOGahOsMYMu4Em15AjFREqfIG5ZxgSU4cszZqw2C3PuUBCsHac6kjEB5YGQpjqVYabgKd/xxhioqGZ3VrTTIPZYvGANUrWpZzhoqFElI4yYMgqbxjCChVCeBxBAJZDS6iM58QiQWPmJflZwf+YosVQRERlhIOoBXsL/eWKwu6j5lq0ixpul/zs1S82mE7MYZMlSwk1SshOLgIBlCR/9oXIgO3TvURB4kuOEIGjUDg2FHpqEKkAFD7ulEqmDMSo7OPXF77BEPQ6sMuoZY3zlZzzvj+PSWyOufzC8mhCYwdTF04lGA2SGG02BERHdY5lwwoNGPWeqE8z9gsLOqlkWnKA+taGnfP5yB4ZKSd6Upiow19ZPu+4p01RoTBrYdKMkVyYr9U0vVQ==")]
    [InlineData(800, "1EF8E2D1DC24B734B8E86AE3B7CE7B19C13FBC750EF0CC41920351B002E96612",
        "KLUv/WAgAtUEAKQFAEAQGCAkJysuMIAyMzQ1Njc4ADk4NzY1NDMyLionIx4YEACAwAQSGCAkKCsvMTIzgDU2Njc4ODkAODc2NTQzMTAtKiYjHhYMv/g/4EAEEhohJSgsLzEyNTY3Vqgg+gFwLUmhAxIw8Z7YS8utWzfWpBbMIYyv617fFd6lViCAw27Bo50cQufYhcqrmkx31ZVwKeYp6cLITAI=")]
    [InlineData(50000, "4B4117E2D0C4C4D3096F5C27A25BDEDA86ADF26ADBEE721FEEFD70D41808A4AA",
        "KLUv/WBQwlUAABAHBwEAS0MdYAE=")]
    public void A_packed_frame_comes_out_as_it_went_in(int size, string hash, string frame) =>
        Assert.Equal(hash, Convert.ToHexString(SHA256.HashData(ZstdReader.Unpack(Convert.FromBase64String(frame), size))));

    [Fact]
    public void A_damaged_frame_is_an_error_not_a_hang()
    {
        byte[] frame = Convert.FromBase64String((string)typeof(PluginStateTests).GetMethod(nameof(A_packed_frame_comes_out_as_it_went_in))!
            .GetCustomAttributes(typeof(InlineDataAttribute), false).Cast<InlineDataAttribute>().First().GetData(null!).First()[2]);
        for (int i = 0; i < frame.Length; i++)
        {
            var broken = frame.ToArray();
            broken[i] ^= 0x55;
            try { Assert.Equal(1200, ZstdReader.Unpack(broken, 1200).Length); }
            catch (InvalidDataException) { }
        }
    }
}

/// <summary>How long it takes to find out where two long texts differ. With nothing else running, and against what reading them takes: runners are not equally fast.</summary>
[Collection("Alone")]
public sealed class PluginStateTimeTests
{
    [Fact]
    public void Long_texts_take_no_time_worth_a_word()
    {
        foreach (int size in new[] { 100_000, PluginState.LongestText - 100, 4 << 20, 7 << 20 })
        {
            string all = string.Concat(Enumerable.Range(0, size / 17 + 1).Select(i => $"knob{i % 1000:000}=0.123456;"))[..size];
            string one = PluginStateTests.Written(all + "own=0.5;"), two = PluginStateTests.Written(all + "own=0.4831;");
            double read = Best(() => { Convert.FromBase64String(one); Convert.FromBase64String(two); });
            Assert.InRange(Best(() => PluginState.Places(one, two)), 0, 50 + 4 * read);
            Assert.Equal(size > PluginState.LongestText, PluginState.Places(one, two) is null);
        }
    }

    /// <summary>The shortest of a few times, ms.</summary>
    private static double Best(Action does)
    {
        double best = double.MaxValue;
        for (int i = 0; i < 5; i++)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            does();
            best = Math.Min(best, watch.Elapsed.TotalMilliseconds);
        }
        return best;
    }
}
