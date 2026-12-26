using HSAssist.Core.Audio;
using HSAssist.Core.Automation;
using HSAssist.Osu;

namespace HSAssist.Tests.Osu;

public sealed class AutomationTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "hsassist-auto-" + Guid.NewGuid().ToString("N"));

    public AutomationTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void Save_replaces_the_file_whole_and_leaves_no_temporary_file()
    {
        string path = Path.Combine(_folder, "atomic.json");
        var file = new AutomationFile();
        file.Set("kick", AutomationParameter.Volume, new AutomationCurve([new(0, 50), new(1, 60)], 0));
        file.Save(path);
        file.Set("kick", AutomationParameter.Volume, new AutomationCurve([new(0, 10)], 0));
        file.Save(path);                                   // over an existing file
        Assert.Equal([path], Directory.GetFiles(_folder));
        Assert.Equal([10.0], AutomationFile.Load(path).Lanes["kick"][AutomationParameter.Volume].Points.Select(p => p.Value));
    }

    [Fact]
    public void Points_sharing_a_time_keep_their_order_through_saves_and_make_a_step()
    {
        // A vertical step at 2 s: 80 then 20. Saved, loaded and saved again, the order holds, and
        // the curve is 80 up to the step and 20 after it.
        string path = Path.Combine(_folder, "step.json");
        var file = new AutomationFile();
        file.Set("kick", AutomationParameter.Volume, new AutomationCurve([new(0, 80), new(2, 80), new(2, 20), new(4, 20)], 0));
        file.Save(path);
        for (int round = 0; round < 3; round++)
        {
            var again = AutomationFile.Load(path);
            var curve = again.Lanes["kick"][AutomationParameter.Volume];
            Assert.Equal([80.0, 80, 20, 20], curve.Points.Select(p => p.Value));
            again.Set("kick", AutomationParameter.Volume, curve);      // what an edit's save does
            again.Save(path);
        }
        var loaded = AutomationFile.Load(path);
        Assert.Equal(80, loaded.At("kick", 1.99).Volume, 3);
        Assert.Equal(20, loaded.At("kick", 2.01).Volume, 3);
        // A device curve too.
        file.SetDevice("kick", "dev:1", new DeviceCurve([new(1, 0.9), new(1, 0.1)], 0, "x", 0.5));
        file.Save(path);
        Assert.Equal([0.9, 0.1], AutomationFile.Load(path).Devices["kick"]["dev:1"].Points.Select(p => p.Value));
    }

    [Fact]
    public void A_device_curve_is_saved_once()
    {
        string path = Path.Combine(_folder, "once.json");
        var file = new AutomationFile();
        file.SetDevice("kick", "dev:1", new DeviceCurve([new(1, 0.9), new(2, 0.1)], 0.01, "Gain", 0.5));
        file.Save(path);
        using var saved = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        var curve = saved.RootElement.GetProperty("devices").GetProperty("kick").GetProperty("dev:1");
        Assert.Equal(["default", "label", "points", "step"], curve.EnumerateObject().Select(p => p.Name).Order());
    }

    [Fact]
    public void Hits_take_the_curve_value_at_their_start_rounded_to_the_step()
    {
        var file = new AutomationFile();
        file.Set("hat", AutomationParameter.Pan, new AutomationCurve([new(1, -1), new(3, 1)], 0.5));
        file.Set("hat", AutomationParameter.Pitch, new AutomationCurve([new(1, 0, Hold: true), new(2, 5)], 1));
        file.Set("hat", AutomationParameter.Volume, new AutomationCurve([new(0, 200)], 0));   // clamped to 100

        Assert.Equal(AutomationValues.Neutral, file.At("kick", 2));
        Assert.Equal(-1, file.At("hat", 0).Pan);                 // held before the first point
        Assert.Equal(0, file.At("hat", 2).Pan);                  // halfway on the slide
        Assert.Equal(-0.5, file.At("hat", 1.6).Pan);             // -0.4 rounds to the 0.5 step
        Assert.Equal(0, file.At("hat", 1.99).Pitch);             // a step holds until the next point
        Assert.Equal(5, file.At("hat", 2).Pitch);
        Assert.Equal(100, file.At("hat", 5).Volume);

        file.Set("hat", AutomationParameter.Pan, new AutomationCurve([], 0.5));
        Assert.Equal(0, file.At("hat", 2).Pan);                  // an empty curve is cleared

        string path = Path.Combine(_folder, AutomationFile.DefaultName);
        file.Save(path);
        Assert.Equal(5, AutomationFile.Load(path).At("HAT", 2).Pitch);
    }

    [Fact]
    public void Pan_knob_adds_to_the_curve_and_an_override_silences_the_curve_until_re_enabled()
    {
        var file = new AutomationFile();
        file.SetPan("kick", -14 / 50.0);
        Assert.Equal(-0.28, file.At("kick", 1).Pan, 6);                  // a knob alone
        file.Set("kick", AutomationParameter.Pan, new AutomationCurve([new(0, 0.5)], 0.5));
        file.Set("kick", AutomationParameter.Volume, new AutomationCurve([new(0, 40)], 0));
        Assert.Equal(0.22, file.At("kick", 1).Pan, 6);                   // knob + curve
        Assert.Equal(40, file.At("kick", 1).Volume);

        file.SetOverride("kick", AutomationParameter.Volume, true);      // a hand on the volume box
        Assert.Equal(100, file.At("kick", 1).Volume);                    // the curve is kept but not played
        Assert.True(file.Has("kick", AutomationParameter.Volume));
        Assert.Equal(0.22, file.At("kick", 1).Pan, 6);                   // the other curve plays on

        string path = Path.Combine(_folder, AutomationFile.DefaultName);
        file.Save(path);
        var loaded = AutomationFile.Load(path);
        Assert.True(loaded.IsOverridden("KICK", AutomationParameter.Volume));    // saved with the project
        loaded.SetOverride("kick", AutomationParameter.Volume, false);    // right-click > Re-enable Automation
        Assert.Equal(40, loaded.At("kick", 1).Volume);
    }

    [Fact]
    public void A_hit_on_a_step_gets_the_new_value()
    {
        var curve = new AutomationCurve([new(0, 0.2, Hold: true), new(1, 0.8, Hold: true), new(2, 0.5), new(2, 0.1), new(3, 0.3)], 0);
        Assert.Equal([0.2, 0.2, 0.8, 0.8, 0.1, 0.2, 0.3, 0.3], new[] { -1, 0.999, 1, 1.5, 2, 2.5, 3, 9 }.Select(t => Math.Round(curve.At(t, 0), 6)));
        Assert.Equal([1.0, 2.0], curve.Jumps().Distinct());
        Assert.Equal(0.75, (curve with { Step = 0.25 }).DeviceAt(1, 0));
    }

    [Fact]
    public void A_device_parameter_moves_during_a_sound_only_when_that_is_heard()
    {
        var file = new AutomationFile();
        file.SetDevice("kick", "d:1", new DeviceCurve([new(0, 0), new(10, 1)], 0.01, "", 0));        // 0.1 a second
        file.SetDevice("kick", "d:2", new DeviceCurve([new(0, 0.25, Hold: true), new(1.05, 0.5)], 0.01, "", 0));
        var brief = file.DeviceMotionAt("kick", 1, 0.2).ToDictionary(m => m.Key);
        Assert.Equal((0.1, 0), (brief["d:1"].Start, brief["d:1"].Moves.Count));                     // 0.02 in the whole sound
        Assert.Equal([(0, 0.25), (0.05, 0.5)], brief["d:2"].Moves);
        var ringing = file.DeviceMotionAt("kick", 1, 1).Single(m => m.Key == "d:1").Moves;
        Assert.Equal((0, 0.1), ringing[0]);
        Assert.Equal(0.2, ringing[^1].Value, 6);
        Assert.Equal(11, ringing.Count);
    }

    [Fact]
    public void Built_in_device_curves_set_its_settings_and_an_override_leaves_the_device_its_own()
    {
        string utility = HSAssist.Osu.Effects.NativeDevices.UtilityPath;
        var gain = HSAssist.Osu.Effects.NativeDevices.Parameters(utility).Single(x => x.Title == "Gain");
        var file = new AutomationFile();
        file.SetDevice("main", "u1:0", new DeviceCurve([new(0, gain.Normalized(-12))], 0, "Utility: Gain", gain.Normalized(0)));
        var values = file.DeviceValuesAt("main", 1).ToDictionary(kv => uint.Parse(kv.Key.Split(':')[1]), kv => kv.Value);
        string state = HSAssist.Osu.Effects.NativeDevices.WithParameters(utility, HSAssist.Osu.Effects.NativeDevices.DefaultState(utility), values);
        Assert.Equal(-12, HSAssist.Osu.Effects.NativeDevices.ValueOf(utility, state, 0), 6);

        // The rendered sound is 12 dB down: a quarter of the amplitude.
        var effect = HSAssist.Osu.Effects.NativeDevices.Create(utility, state);
        var tone = new AudioBuffer(44100, [[0.8f, -0.8f], [0.8f, -0.8f]]);
        Assert.Equal(0.8 * Math.Pow(10, -12 / 20.0), effect.Process(tone).Channels[0][0], 4);

        file.SetOverride(AutomationFile.DeviceKeyOf("main", "u1:0"), true);
        Assert.Empty(file.DeviceValuesAt("main", 1));                    // overridden: the device's own gain plays
    }

    [Fact]
    public void Bounce_bakes_pitch_and_pan_once_per_sound()
    {
        string source = Path.Combine(_folder, "hat.wav");
        var data = new float[4410];
        for (int i = 0; i < data.Length; i++) data[i] = (float)(0.5 * Math.Sin(2 * Math.PI * 1000 * i / 44100.0));
        AudioFile.WriteWav(source, new AudioBuffer(44100, [data]));
        string cache = Path.Combine(_folder, "bounce");

        Assert.Equal(source, SampleBouncer.Bounce(source, 0, 0, cache));
        string up = SampleBouncer.Bounce(source, 0.5, 12, cache);
        Assert.Equal(up, SampleBouncer.PathFor(source, 0.5, 12, cache));
        var audio = AudioFile.Read(up);
        Assert.Equal(44100, audio.SampleRate);
        Assert.InRange(audio.Length, 2200, 2210);                  // an octave up plays twice as fast
        Assert.Equal(2, audio.ChannelCount);
        Assert.True(audio.Channels[0].Max(Math.Abs) < audio.Channels[1].Max(Math.Abs));   // panned right

        // The sample box: start 20 ms, end 70 ms, -6 dB is its own cached sound, 50 ms long.
        string boxed = SampleBouncer.Bounce(source, 0, 0, cache, new SampleTrim(20, 70, -6));
        Assert.NotEqual(source, boxed);
        var box = AudioFile.Read(boxed);
        Assert.InRange(box.Length, 2200, 2210);
        Assert.InRange(box.Channels[0].Max(Math.Abs), 0.24f, 0.26f);

        var written = File.GetLastWriteTimeUtc(PackedSound.FileOf(up)!);
        Assert.Equal(up, SampleBouncer.Bounce(source, 0.5, 12, cache));
        Assert.Equal(written, File.GetLastWriteTimeUtc(PackedSound.FileOf(up)!));     // cached, not rendered again
    }
}

public sealed class DeviceAutomationTests
{
    [Fact]
    public void Plugin_parameter_curves_round_to_their_step_per_hit()
    {
        var file = new AutomationFile();
        file.SetDevice("kick", "a1b2:7", new DeviceCurve([new(0, 0), new(4, 1)], 0.25, "Pro-Q 3: Output Level", 0.5));
        Assert.Equal(0.25, file.DeviceValuesAt("kick", 1.2)["a1b2:7"]);       // 0.3 rounds to 0.25
        Assert.Equal(0.5, file.DeviceValuesAt("kick", 2.1)["a1b2:7"]);        // 0.525 rounds to 0.5
        Assert.Equal(1, file.DeviceValuesAt("kick", 9)["a1b2:7"]);            // held after the last point
        Assert.Empty(file.DeviceValuesAt("snare", 1));
        file.SetDevice("kick", "a1b2:7", new DeviceCurve([], 0.25, "", 0.5));
        Assert.Empty(file.Devices);
    }

    [Fact]
    public void Plugin_parameter_curves_survive_a_save()
    {
        string path = Path.Combine(Path.GetTempPath(), $"hsassist-devauto-{Guid.NewGuid():N}.json");
        try
        {
            var file = new AutomationFile();
            file.SetDevice("Kick", "dev:3", new DeviceCurve([new(1, 2)], 0.125, "Saturn 2: Drive", 0.1));    // clamped to 1
            file.Save(path);
            var back = AutomationFile.Load(path);
            var curve = back.Devices["kick"]["dev:3"];
            Assert.Equal(1, curve.Points[0].Value);
            Assert.Equal("Saturn 2: Drive", curve.Label);
        }
        finally { File.Delete(path); }
    }
}
