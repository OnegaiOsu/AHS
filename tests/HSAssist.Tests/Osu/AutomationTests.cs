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

        var written = File.GetLastWriteTimeUtc(up);
        Assert.Equal(up, SampleBouncer.Bounce(source, 0.5, 12, cache));
        Assert.Equal(written, File.GetLastWriteTimeUtc(up));     // cached, not rendered again
    }
}
