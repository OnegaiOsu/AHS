using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using AHS.Plugins;
using Xunit.Abstractions;

namespace AHS.Tests;

/// <summary>The lines of the plug-in host's pipe: the same as ever, and each is read once, straight into what it is.</summary>
[Collection("Alone")]
public sealed class ProtocolTests(ITestOutputHelper output)
{
    private static readonly LiveState State = new(true, true, 12.345678901, 31.7, 80.25, 48000, 480, 64, "FL Studio ASIO", null, false,
        Enumerable.Range(0, 12).ToDictionary(i => $"lane{i}/d", i => i / 7.0), Enumerable.Range(0, 12).ToDictionary(i => $"lane{i}", i => i / 3.0), 1, 2, 3.5, 4, 5);

    /// <summary>As events were written before.</summary>
    private static string ByTree(string name, object payload)
    {
        var node = JsonSerializer.SerializeToNode(payload, Protocol.Json)!.AsObject();
        node["event"] = name;
        return node.ToJsonString();
    }

    private static readonly (string Name, object Payload)[] Events =
    [
        (Ops.EditorClosed, new EditorKey(@"C:\Maps\Käse & <Brot> ""é"" 日本 🎵|kick|d1")),
        (Ops.EditorTouched, new EditorTouched("k", true)),
        (Ops.EditorMoved, new EditorPlace("k", -5, 1080)),
        (Ops.SettingsChanged, new DeviceSettings("a|b|c", "id", "VlNUMw+/==", true, long.MaxValue)),
        (Ops.SettingsChanged, new DeviceSettings("a|b|c", "id", null)),
        (Ops.OutputChanged, new LiveOutput("asio", "Ü-Phoria", 10, 256, 48000)),
        (Ops.Progress, new RenderedSoFar(Ops.LiveRender, 0.123)),
        (Ops.Stuck, new PluginStuck(StuckIn.Window, 10)),
        (Ops.Slow, new PluginSlow(HostStep.Load, "Serum 2", "kick", "d1", 30, true)),
        (Ops.KnobsSet, new KnobsSet("kick", "d", null)),
        (Ops.KnobMoved, new KnobMove("midi:t1", "d1", 77, "Cutoff\n", 0, true, true, false, true, 0.1, [new(null, 1 / 3.0), new(1e-9, 1)])),
        ("nothing", new { }),
    ];

    [Fact]
    public void An_event_is_written_as_before()
    {
        foreach (var (name, payload) in Events)
        {
            string line = Protocol.Event(name, payload);
            Assert.Equal(ByTree(name, payload), line);
            Assert.DoesNotContain('\n', line);
            Assert.Equal(name, PipeMessage.Read(line).Event);
        }
    }

    [Fact]
    public void Progress_is_the_message_it_was() =>
        Assert.Equal("{\"op\":\"liveRender\",\"fraction\":0.5,\"event\":\"progress\"}", Protocol.Event(Ops.Progress, new RenderedSoFar(Ops.LiveRender, 0.5)));

    [Fact]
    public void Each_kind_of_message_is_read_as_what_it_is()
    {
        var request = PipeMessage.Read(Protocol.Request(7, Ops.LivePlay, new LivePlayArgs(1.5)));
        Assert.Equal((7, Ops.LivePlay, null, new LivePlayArgs(1.5)), (request.Id, request.Op, request.Event, request.Body.As<LivePlayArgs>()));
        Assert.Null(PipeMessage.Read(Protocol.Request(8, Ops.LiveStop, null)).Body.As<LivePlayArgs>());
        Assert.Null(PipeMessage.Read("{\"id\":8,\"op\":\"liveStop\"}").Body.As<LivePlayArgs>());

        var answer = PipeMessage.Read(Protocol.Answer(9, State));
        Assert.Equal((9, true, null, null), (answer.Id, answer.Ok, answer.Error, answer.Event));
        var state = answer.Body.As<LiveState>()!;
        Assert.Equal(State.DeviceCpu, state.DeviceCpu);
        Assert.Equal(State.Meters, state.Meters);
        Assert.Equal(State, state with { DeviceCpu = State.DeviceCpu, Meters = State.Meters });
        Assert.Equal(44100, (int)PipeMessage.Read(Protocol.Answer(9, new { rate = 44100 })).Body.As<JsonNode>()!["rate"]!);

        var failure = PipeMessage.Read(Protocol.Failure(10, "\"Käse\"\nfailed"));
        Assert.Equal((10, false, "\"Käse\"\nfailed"), (failure.Id, failure.Ok, failure.Error));

        // An event may have anything in it that a request or an answer has, as something else.
        var told = PipeMessage.Read("{\"id\":\"x\",\"ok\":[1,{\"event\":2}],\"error\":{\"a\":1},\"args\":3,\"key\":\"k\",\"event\":\"editorClosed\"}");
        Assert.Equal((Ops.EditorClosed, "k"), (told.Event, told.Body.As<EditorKey>()!.Key));
        Assert.Null(PipeMessage.Read("{\"id\":3,\"event\":null}").Event);
        Assert.Equal("", PipeMessage.Read("{\"event\":5}").Event);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[1]")]
    [InlineData("Loading presets...")]
    [InlineData("{\"id\":1,\"op\":\"li")]
    [InlineData("{\"id\":1,\"args\":{\"a\":[}}")]
    [InlineData("{\"id\":1} and more")]
    public void A_line_that_is_no_message_is_told_apart(string line) => Assert.ThrowsAny<JsonException>(() => { PipeMessage.Read(line); });

    /// <summary>The state comes about 33 times a second while the song plays.</summary>
    [Fact]
    public void A_message_is_not_made_into_a_tree_on_its_way()
    {
        string state = Protocol.Answer(1, State);
        Less("state", () => PipeMessage.Read(state).Body.As<LiveState>(), () => JsonNode.Parse(state)!["result"].Deserialize<LiveState>(Protocol.Json));
        foreach (int size in new[] { 2_000, 400_000 })
        {
            var settings = new DeviceSettings("a|b|c", "id", new string('A', size));
            string told = Protocol.Event(Ops.SettingsChanged, settings);
            Less($"settings of {size} read", () => PipeMessage.Read(told).Body.As<DeviceSettings>(), () => JsonNode.Parse(told)!.Deserialize<DeviceSettings>(Protocol.Json));
            Less($"settings of {size} written", () => Protocol.Event(Ops.SettingsChanged, settings), () => ByTree(Ops.SettingsChanged, settings));
        }
    }

    private void Less(string what, Func<object?> now, Func<object?> before)
    {
        var (a, b) = (Cost(now), Cost(before));
        output.WriteLine($"{what}: {a.Bytes} bytes and {a.Microseconds:0.0} us, before {b.Bytes} bytes and {b.Microseconds:0.0} us");
        Assert.True(a.Bytes < b.Bytes, $"{what}: {a.Bytes} bytes, before {b.Bytes}");
    }

    /// <summary>What it takes of memory, and how long at best.</summary>
    private static (long Bytes, double Microseconds) Cost(Func<object?> work)
    {
        const int times = 30;
        for (int i = 0; i < times * 10; i++) work();
        long bytes = 0;
        double best = double.MaxValue;
        for (int round = 0; round < 20; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread(), began = Stopwatch.GetTimestamp();
            for (int i = 0; i < times; i++) work();
            best = Math.Min(best, Stopwatch.GetElapsedTime(began).TotalMicroseconds / times);
            bytes = (GC.GetAllocatedBytesForCurrentThread() - before) / times;
        }
        return (bytes, best);
    }
}
