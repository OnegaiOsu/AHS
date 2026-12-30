using AHS.Core.Audio;
using AHS.Core.Effects;
using AHS.Osu.Effects;
using static AHS.Tests.Effects.EffectSounds;

namespace AHS.Tests.Effects;

/// <summary>What holds for each of the built-in effects: playback and the export are one sound, whatever the settings.</summary>
public sealed class BuiltInEffectTests
{
    private const int Seed = 11;

    public static TheoryData<string, int> EffectsAndRates()
    {
        var all = new TheoryData<string, int>();
        foreach (var x in BuiltInEffect.All) foreach (int rate in (int[])[44100, 48000]) all.Add(x.Path, rate);
        return all;
    }

    public static TheoryData<string> Effects()
    {
        var all = new TheoryData<string>();
        foreach (var x in BuiltInEffect.All) all.Add(x.Path);
        return all;
    }

    private static string Anything(BuiltInEffect kind, Random random) => kind.State([.. kind.Parameters.Select(x => x.Value(random.NextDouble()))]);

    /// <summary>Playback: silence, the sound, its tail and silence, twice, the first time from any frame of a block on.</summary>
    private static void SameAsExport(BuiltInEffect kind, string state, int rate, (int Frame, uint Id, double Value)[] moves, string what)
    {
        var sound = Snare(rate);
        var export = new StreamedEffect(kind, state).Process(new AudioBuffer(rate, sound), new Dictionary<uint, double>(), moves).Channels;
        var random = new Random(Seed);
        foreach (int size in (int[])[1, 7, 64, 256, 1000, 0])
        {
            var effect = kind.Create(state, rate);
            // Without moves a second hit after the first one's end is the same as the first.
            foreach (int silence in moves.Length > 0 ? (int[])[0] : [1234, 0])
            {
                int length = silence + sound[0].Length + 4 * rate;
                float[][] song = [new float[length], new float[length]];
                for (int c = 0; c < 2; c++) sound[c].CopyTo(song[c], silence);
                var played = Stream(effect, song, () => size > 0 ? size : random.Next(1, 700), moves);
                int from = silence + effect.Latency;
                for (int c = 0; c < 2; c++)
                    Assert.True(export[c].AsSpan().SequenceEqual(played[c].AsSpan(from, export[c].Length)), $"{what}, blocks of {size}, after {silence}: {state}");
                Assert.True(Peak([.. played.Select(x => x[(from + export[0].Length)..])]) < 1.1e-4, $"{what}: the export ended too soon");
            }
        }
    }

    [Theory]
    [MemberData(nameof(EffectsAndRates))]
    public void Playback_in_blocks_of_any_size_has_the_very_samples_of_the_export(string path, int rate)
    {
        var kind = BuiltInEffect.Of(path)!;
        var random = new Random(Seed);
        SameAsExport(kind, kind.DefaultState, rate, [], "as it is added");
        for (int i = 0; i < 3; i++) SameAsExport(kind, Anything(kind, random), rate, [], "without automation");
    }

    [Theory]
    [MemberData(nameof(EffectsAndRates))]
    public void Playback_and_export_are_one_sound_with_every_control_automated(string path, int rate)
    {
        var kind = BuiltInEffect.Of(path)!;
        var random = new Random(Seed);
        for (int i = 0; i < 3; i++)
        {
            (int Frame, uint Id, double Value)[] moves = [.. Enumerable.Range(0, 40)
                .Select(_ => (random.Next(1, rate / 2), (uint)random.Next(kind.Parameters.Count), random.NextDouble())).OrderBy(m => m.Item1)];
            SameAsExport(kind, Anything(kind, random), rate, moves, "with automation");
        }
    }

    [Theory]
    [MemberData(nameof(Effects))]
    public void Silence_stays_silence(string path)
    {
        var kind = BuiltInEffect.Of(path)!;
        var random = new Random(Seed);
        for (int i = 0; i < 5; i++)
        {
            var output = Stream(kind.Create(Anything(kind, random), 48000), [new float[48000], new float[48000]], () => 512, (9000, 0, 1), (20000, 1, 0));
            Assert.All(output, c => Assert.DoesNotContain(c, x => x != 0));
        }
    }

    [Theory]
    [MemberData(nameof(EffectsAndRates))]
    public void Nothing_blows_up_with_every_control_at_its_ends(string path, int rate)
    {
        var kind = BuiltInEffect.Of(path)!;
        var random = new Random(Seed);
        int n = kind.Parameters.Count, corners = 1 << n;
        float[][] loud = [[.. Enumerable.Range(0, rate / 5).Select(i => i < rate / 10 ? (float)(random.NextDouble() * 2 - 1) : i % 400 < 200 ? 1f : -1f)], new float[rate / 5]];
        loud[0].CopyTo(loud[1], 0);
        var moving = kind.Create("", rate);
        foreach (int corner in Enumerable.Range(0, corners).OrderBy(_ => random.Next()).Take(64))
        {
            string state = kind.State([.. kind.Parameters.Select((x, i) => (corner >> i & 1) == 0 ? x.Min : x.Max)]);
            // On its own, and all of a sudden after another corner.
            foreach (var effect in (StreamEffect[])[kind.Create(state, rate), moving])
            {
                effect.Take(state, null);
                var output = Stream(effect, loud, () => 333);
                Assert.All(output, c => Assert.All(c, x => Assert.True(float.IsFinite(x) && Math.Abs(x) < 300, $"{x} with {state}")));
            }
        }
        // And it all dies away (a filter at 20 Hz that rings takes three seconds).
        var after = Stream(moving, [new float[6 * rate], new float[6 * rate]], () => 480);
        Assert.True(Peak([.. after.Select(c => c[^1000..])]) == 0);
    }

    [Theory]
    [MemberData(nameof(Effects))]
    public void What_is_no_number_does_not_stay_in_it(string path)
    {
        var kind = BuiltInEffect.Of(path)!;
        var effect = kind.Create(kind.DefaultState, 48000);
        var sound = Snare(48000);
        var broken = sound.Select(c => c.ToArray()).ToArray();
        (broken[0][5000], broken[1][7000], broken[0][7001]) = (float.NaN, float.PositiveInfinity, float.NegativeInfinity);
        Assert.All(Stream(effect, broken, () => 256), c => Assert.All(c, x => Assert.True(float.IsFinite(x))));
        Stream(effect, [new float[96000], new float[96000]], () => 256);
        Assert.Equal(Stream(kind.Create(kind.DefaultState, 48000), sound, () => 256)[0], Stream(effect, sound, () => 256)[0]);
    }

    [Theory]
    [MemberData(nameof(Effects))]
    public void New_settings_go_on_with_the_sound_and_leave_automated_controls_alone(string path)
    {
        var kind = BuiltInEffect.Of(path)!;
        var random = new Random(Seed);
        string first = Anything(kind, random), second = Anything(kind, random);
        double[] wanted = kind.Settings(second);
        var silence = new float[10];
        var effect = kind.Create(first, 48000);
        effect.Set(0, 0.3);
        effect.Take(second, new HashSet<uint> { 0 });
        effect.Process(silence, silence);
        // As one made with the new settings and the automated value.
        var same = kind.Create(second, 48000);
        same.Set(0, 0.3);
        Assert.Equal(Stream(same, Snare(48000), () => 100)[0], Stream(effect, Snare(48000), () => 100)[0]);
        // Its automation is gone: back to the setting.
        effect.Take(second, null);
        Stream(effect, [new float[300000], new float[300000]], () => 100);
        Assert.Equal(Stream(kind.Create(second, 48000), Snare(48000), () => 100)[0], Stream(effect, Snare(48000), () => 100)[0]);
        Assert.Equal(wanted, kind.Settings(second));
    }

    [Theory]
    [MemberData(nameof(Effects))]
    public void Its_settings_are_kept_as_text_and_what_makes_no_sense_is_the_default(string path)
    {
        var kind = BuiltInEffect.Of(path)!;
        var random = new Random(Seed);
        double[] defaults = kind.Settings("");
        Assert.Equal(defaults, kind.Parameters.Select(x => x.Default));
        Assert.Equal(defaults, kind.Settings(kind.DefaultState));
        Assert.Equal(defaults, kind.Settings("no json"));
        Assert.Equal(defaults, kind.Settings("[1]"));
        Assert.Equal(defaults, kind.Settings($"{{\"{kind.Parameters[0].Key}\":\"what\",\"other\":3}}"));
        for (int i = 0; i < 20; i++)
        {
            string state = Anything(kind, random);
            Assert.Equal(state, kind.State(kind.Settings(state)));
        }
        Assert.Equal(kind.Parameters.Select(x => x.Max), kind.Settings($"{{{string.Join(',', kind.Parameters.Select(x => $"\"{x.Key}\":1e9"))}}}"));
        Assert.Equal(kind.Parameters.Select((_, i) => (uint)i), kind.Parameters.Select(x => x.Id));
    }

    [Theory]
    [MemberData(nameof(Effects))]
    public void The_export_knows_it_by_its_device_path(string path)
    {
        var kind = BuiltInEffect.Of(path)!;
        Assert.Equal(kind.Name, NativeDevices.NameOf(path));
        Assert.Equal(kind.DefaultState, NativeDevices.DefaultState(path));
        Assert.Same(kind.Parameters, NativeDevices.Parameters(path));
        var second = kind.Parameters[1];
        string turned = NativeDevices.WithParameters(path, kind.DefaultState, new Dictionary<uint, double> { [second.Id] = 1 });
        Assert.Equal(second.Max, NativeDevices.ValueOf(path, turned, second.Id));
        Assert.Equal(kind.Parameters[0].Default, NativeDevices.ValueOf(path, turned, 0));
        Assert.NotEqual(NativeDevices.Create(path, turned).Key, NativeDevices.Create(path, kind.DefaultState).Key);
    }

    [Fact]
    public void A_device_nobody_knows_is_refused()
    {
        Assert.Throws<ArgumentException>(() => NativeDevices.Create("native:other", ""));
        Assert.Empty(NativeDevices.Parameters("native:other"));
    }

    [Theory]
    [InlineData("Hz", 20, 20000, 1250, "1.25 kHz", "1.25k")]
    [InlineData("Hz", 20, 20000, 85.4, "85.4 Hz", "85.4")]
    [InlineData("Hz", 20, 20000, 999.7, "1 kHz", "1k")]
    [InlineData("ms", 100, 2000, 600, "600 ms", "600")]
    [InlineData("ms", 100, 2000, 1200, "1.2 s", "1.2k")]
    public void A_frequency_or_a_time_reads_with_three_figures(string unit, double min, double max, double value, string text, string small)
    {
        var x = new NativeParameter(0, "", min, max, unit) { Log = true };
        Assert.Equal(text, x.Text(value));
        if (unit == "Hz") Assert.Equal(small, x.Short(value));
        Assert.Equal(value, x.Parse(text)!.Value, value * 0.002);
        // The middle of the scale is as far from one end as from the other.
        Assert.Equal(Math.Sqrt(min * max), x.Value(0.5), 6);
        Assert.Equal(value, x.Value(x.Normalized(value)), 6);
    }

    [Theory]
    [InlineData("2.5k", 2500.0)]
    [InlineData("2,5 kHz", 2500.0)]
    [InlineData("440", 440.0)]
    [InlineData("440 Hz", 440.0)]
    [InlineData("5", 20.0)]
    [InlineData("off", 20.0)]
    [InlineData("4 4", null)]
    [InlineData("3 dB", null)]
    [InlineData("", null)]
    public void A_typed_frequency_may_have_its_unit(string typed, double? value) =>
        Assert.Equal(value, new NativeParameter(0, "", 20, 20000, "Hz") { Log = true, Off = 20 }.Parse(typed));

    [Fact]
    public void A_choice_is_shown_and_typed_by_its_name()
    {
        var x = NativeParameter.Of(0, "Type", "type", "Low pass", "Band pass", "High pass");
        Assert.Equal((2, "Low pass", "Band pass", "High pass"), (x.Steps, x.Text(0), x.Text(1), x.Text(2)));
        Assert.Equal([0, 0, 1, 1, 2, 2], ((double[])[0, 0.24, 0.26, 0.74, 0.76, 1]).Select(x.Value));
        Assert.Equal([1.0, 2, null], ((string[])["band pass", "h", "x"]).Select(x.Parse));
        Assert.Equal([0, 0.5, 1], ((double[])[0, 1, 2]).Select(x.Normalized));
    }
}

/// <summary>
/// What the audio thread allocates. Alone: a garbage collection in the background, set off by another test, takes the
/// rest of the thread's 8 KB block away, and the runtime counts that as allocated.
/// </summary>
[Collection("Alone")]
public sealed class BuiltInEffectAllocationTests
{
    [Theory]
    [MemberData(nameof(BuiltInEffectTests.Effects), MemberType = typeof(BuiltInEffectTests))]
    public void Nothing_is_allocated_while_it_plays(string path)
    {
        var kind = BuiltInEffect.Of(path)!;
        var effect = kind.Create(kind.DefaultState, 48000);
        // The first time the runtime itself allocates, for code it had not run yet.
        long before = 0, after = 0;
        for (int round = 0; round < 2; round++)
        {
            var sound = Snare(48000);
            // No collection from here on, also none that an earlier test's leftovers set off.
            Assert.True(GC.TryStartNoGCRegion(16 << 20));
            before = GC.GetAllocatedBytesForCurrentThread();
            for (int at = 0, i = 0; at + 100 <= sound[0].Length; at += 100, i++)
            {
                effect.Set((uint)(i % kind.Parameters.Count), i % 17 / 16.0);
                effect.Process(sound[0].AsSpan(at, 100), sound[1].AsSpan(at, 100));
            }
            after = GC.GetAllocatedBytesForCurrentThread();
            GC.EndNoGCRegion();
        }
        Assert.Equal(0, after - before);
    }
}
