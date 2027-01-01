using System.Diagnostics;
using AHS.PluginHost.Live;
using AHS.Plugins;

namespace AHS.PluginHost.Tests;

/// <summary>The delay of the output that the playhead goes by: what the device really has, not what was asked for.</summary>
public sealed class OutputDelayTests
{
    private const int Rate = 48000;
    private static readonly long Second = Stopwatch.Frequency;

    /// <summary>
    /// The clock of a device: after each callback so much is on its way to the speakers, however much was asked for. The looks come
    /// at any time between two callbacks.
    /// </summary>
    private static OutputClock Clock(double afterCallback, int buffer, double offMs = 0)
    {
        int look = 0;
        long frames = 0, at = 0;
        OutputSource.Given? given = null;
        return new(Rate, () =>
        {
            long now = at + Second * (look * 37 % 100) / 100 * buffer / Rate;
            double error = look == 3 ? offMs / 1000 : 0;
            return ((frames - afterCallback) / Rate + (now - at) / (double)Second + error, now);
        }, () =>
        {
            // Asked twice for each look.
            if (given is { } same) { given = null; return same; }
            look++;
            frames = 24000L * look; at = Second * look / 2;
            return given = new(frames, buffer, at);
        });
    }

    private static int? Found(OutputClock clock) { while (!clock.Done) clock.Look(); return clock.Delay; }

    [Theory]
    [InlineData(1056, 480), InlineData(288, 144), InlineData(9600, 4800), InlineData(12000, 480)]
    public void What_the_device_has_counts_with_every_buffer_in_it_once(int afterCallback, int buffer)
    {
        Assert.InRange(Found(Clock(afterCallback, buffer))!.Value, afterCallback - buffer / 2 - 2, afterCallback - buffer / 2 + 2);
        // One look that is far off changes nothing.
        Assert.InRange(Found(Clock(afterCallback, buffer, offMs: 80))!.Value, afterCallback - buffer / 2 - 2, afterCallback - buffer / 2 + 2);
    }

    [Theory]
    [InlineData(-500), InlineData(0), InlineData(100000)]
    public void A_clock_that_says_nonsense_is_not_believed(int afterCallback) => Assert.Null(Found(Clock(afterCallback, 480)));

    /// <summary>What is found with a clock that says this, by the look and the time (s). 40 ms are on the way after a callback in truth.</summary>
    private static int? Told(Func<int, double, double> clock)
    {
        const int buffer = 480;
        int look = 0;
        OutputSource.Given? given = null;
        double Now() => look * 0.25;
        return Found(new(Rate, () => (clock(look, Now()), (long)(Now() * Second)), () =>
        {
            if (given is { } same) { given = null; return same; }
            look++;
            long blocks = (long)(Now() * Rate / buffer);
            return given = new(blocks * buffer, buffer, blocks * buffer * Second / Rate);
        }));
    }

    [Fact]
    public void A_clock_that_runs_wrong_is_not_believed()
    {
        Assert.InRange(Told((_, t) => t - 0.04)!.Value, 1678, 1682);
        var random = new Random(1);
        (string, Func<int, double, double>)[] wrong =
        [
            ("stands still", (_, _) => 0.01), ("stands still from the second look on", (_, t) => Math.Min(t, 0.25) - 0.04),
            ("44.1 taken for 48 kHz", (_, t) => (t - 0.04) * 44.1 / 48), ("48 taken for 44.1 kHz", (_, t) => (t - 0.04) * 48 / 44.1),
            ("half as fast", (_, t) => (t - 0.04) / 2), ("twice as fast", (_, t) => (t - 0.04) * 2),
            ("steps of 100 ms", (_, t) => Math.Floor((t - 0.04) / 0.1) * 0.1),
            ("no number", (_, _) => double.NaN), ("jumps", (_, t) => t - 0.04 - random.NextDouble() * 0.3),
        ];
        foreach (var (what, clock) in wrong) Assert.True(Told(clock) is null, $"{what}: {Told(clock) * 1000 / Rate} ms");
    }

    [Fact]
    public void Looks_that_come_all_at_once_prove_nothing()
    {
        // A busy window: a clock that stands still agrees with itself for a moment.
        int look = 0;
        var clock = new OutputClock(Rate, () => (0.5, Second + look++ * Second / 1000), () => new(Rate, 480, Second));
        for (int i = 0; i < 20; i++) clock.Look();
        Assert.Null(clock.Delay);
    }

    [Fact]
    public void A_device_that_never_starts_is_not_asked_for_ever()
    {
        int asked = 0;
        var clock = new OutputClock(Rate, () => { asked++; return (0, 0); }, () => new(480, 480, 0));
        for (int i = 0; i < 100; i++) clock.Look();
        Assert.True(clock.Done);
        Assert.Null(clock.Delay);
        Assert.Equal(20, asked);
    }

    [Fact]
    public void Until_it_is_measured_it_is_what_was_asked_for_or_more()
    {
        // The player names one period of the 10 ms it runs at, and there is more on the way.
        Assert.Equal(1440, OutputDelay.Opened(10, 30, Rate));
        Assert.Equal(480, OutputDelay.Opened(10, 3, Rate));
        Assert.Equal(9600, OutputDelay.Opened(0, 200, Rate));
        Assert.Equal(9600, OutputDelay.Opened(-3, 200, Rate));
        Assert.Equal(1440, OutputDelay.Opened(5000, 30, Rate));
    }

    [Fact]
    public void Asio_goes_by_the_driver_and_by_a_buffer_when_that_says_nonsense()
    {
        Assert.Equal(300 + 64, OutputDelay.Asio(300, 128, Rate));
        Assert.Equal(128 + 64, OutputDelay.Asio(0, 128, Rate));
        Assert.Equal(128 + 64, OutputDelay.Asio(-1, 128, Rate));
        Assert.Equal(128 + 64, OutputDelay.Asio(int.MaxValue, 128, Rate));
    }

    [Fact]
    public void The_playhead_shows_what_is_heard()
    {
        // A song that says where it is, on a device with 10 ms at a time and 45 ms on the way after each.
        const int buffer = 480, after = 2160;
        float[] song = [.. Enumerable.Range(0, 4 * Rate).Select(i => i / (4f * Rate) * 0.8f)];
        var mixer = new LiveMixer(Rate);
        mixer.Load(new LivePrepared { Rate = Rate, Song = [song, song], SongSeconds = 4 });
        mixer.SetMix(new(1, 1, 1, [], [], [], null, false));
        mixer.Play(0);
        var source = new OutputSource(mixer);
        var given = new List<float>();
        var block = new float[2 * buffer];
        int delay = OutputDelay.Measured(after, buffer, Rate)!.Value;
        for (int i = 0; i < 200; i++)
        {
            source.Read(block);
            for (int k = 0; k < buffer; k++) given.Add(block[2 * k]);
            if (i < 20) continue;
            // From right after this callback to right before the next one.
            double from = given[^(after + 1)] / 0.8 * 4, to = given[^(after - buffer + 1)] / 0.8 * 4;
            Assert.InRange(mixer.Position(delay), from, to);
        }
        Assert.Equal(200 * buffer, source.Last!.Value.Frames);
        Assert.Equal(buffer, source.Last!.Value.Buffer);
    }

    [Fact]
    public void Another_delay_while_playing_never_takes_the_playhead_back()
    {
        long at = 5 * Second;
        var before = new OutputDelay(480, 480, 0, Rate);
        var longer = before.To(9600, Rate, playing: true, at);
        double last = 0;
        for (int ms = 0; ms <= 1000; ms++)
        {
            double shown = 5 + ms / 1000.0 - longer.At(at + Second * ms / 1000) / (double)Rate;
            Assert.True(ms == 0 || shown > last, $"back after {ms} ms");
            last = shown;
        }
        Assert.Equal(9600, longer.At(at + Second));
        // A change on the way goes on from there.
        var again = longer.To(12000, Rate, true, at + Second / 10);
        Assert.InRange(again.At(at + Second / 10), 480 + 2399, 480 + 2401);
        // A shorter one, another rate, and one while nothing plays hold at once.
        Assert.Equal(480, longer.To(480, Rate, true, at).At(at));
        Assert.Equal(9600, before.To(9600, 44100, true, at).At(at));
        Assert.Equal(9600, before.To(9600, Rate, false, at).At(at));
    }

    [Fact]
    public void The_chosen_rate_is_tried_first()
    {
        Assert.Equal([96000, 48000, 44100, 88200, 192000, 176400], LiveEngine.RatesToTry(96000, 44100));
        Assert.Equal([48000, 44100, 96000, 88200, 192000, 176400], LiveEngine.RatesToTry(0, 44100));
    }
}
