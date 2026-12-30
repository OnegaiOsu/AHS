using System.Text.Json.Nodes;
using HSAssist.Plugins;
using HSAssist.PluginHost.Live;
using NAudio.Wave;

namespace HSAssist.PluginHost.Tests;

/// <summary>Reading decoded files in the host, and the messages between it and the app.</summary>
public sealed class AudioCacheTests
{
    [Theory]
    [InlineData(1), InlineData(2)]
    public void A_wav_is_read_whole_into_one_array_per_channel(int channels)
    {
        string path = Path.Combine(Path.GetTempPath(), $"hsassist-read-{Guid.NewGuid():N}.wav");
        try
        {
            const int frames = 10_001;                    // not a whole number of blocks
            using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(44100, channels)))
            {
                var samples = Enumerable.Range(0, frames * channels).Select(i => i / 100_000f).ToArray();
                writer.WriteSamples(samples, 0, samples.Length);
            }
            var (rate, audio) = ChainRenderer.Read(path);
            Assert.Equal(44100, rate);
            Assert.Equal(channels, audio.Length);
            for (int c = 0; c < channels; c++)
            {
                Assert.Equal(frames, audio[c].Length);
                for (int i = 0; i < frames; i += 997) Assert.Equal((i * channels + c) / 100_000f, audio[c][i]);
                Assert.Equal(((frames - 1) * channels + c) / 100_000f, audio[c][^1]);
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void A_request_and_an_answer_are_the_same_json_as_before()
    {
        var request = JsonNode.Parse(Protocol.Request(7, Ops.LivePlay, new LivePlayArgs(1.5)))!;
        Assert.Equal(7, (int)request["id"]!);
        Assert.Equal(Ops.LivePlay, (string)request["op"]!);
        Assert.Equal(1.5, (double)request["args"]!["from"]!);
        Assert.Null(JsonNode.Parse(Protocol.Request(8, Ops.LiveStop, null))!["args"]);
        var answer = JsonNode.Parse(Protocol.Answer(7, new { maxLatency = 3 }))!;
        Assert.True((bool)answer["ok"]!);
        Assert.Equal(3, (int)answer["result"]!["maxLatency"]!);
        Assert.DoesNotContain('\n', Protocol.Answer(7, new { text = "two\nlines" }));
    }

    [Fact]
    public void A_lanes_stamp_follows_its_plugins_state()
    {
        LiveLane Lane(string state) => new("kick", [new LiveDevice("d", "p.vst3", "c", state, false)]);
        string state = new string('A', 100_000);
        long first = ArrangementDelta.LaneStamp(Lane(state), []);
        Assert.Equal(first, ArrangementDelta.LaneStamp(Lane(state), []));
        Assert.Equal(first, ArrangementDelta.LaneStamp(Lane(new string('A', 100_000)), []));      // the same text in another string
        Assert.NotEqual(first, ArrangementDelta.LaneStamp(Lane(state + "B"), []));
    }
}
