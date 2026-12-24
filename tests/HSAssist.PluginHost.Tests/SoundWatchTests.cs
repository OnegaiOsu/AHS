using System.Collections.Concurrent;
using HSAssist.Plugins;

namespace HSAssist.PluginHost.Tests;

/// <summary>A plug-in that hangs in a block of sound is told about; one that only works hard is not.</summary>
public sealed class SoundWatchTests
{
    [Fact]
    public void The_same_block_seen_too_often_is_told_once()
    {
        var block = new SoundWatch.Block(3);
        Assert.Equal([false, false, false, true, false, false], Enumerable.Range(0, 6).Select(_ => block.Look((4, 11))));
        Assert.Equal([false, false, false, true], Enumerable.Range(0, 4).Select(_ => block.Look((4, 13))));       // it came back, and hangs again
    }

    [Fact]
    public void Another_block_of_the_same_plug_in_and_none_at_all_are_no_hang()
    {
        var block = new SoundWatch.Block(3);
        Assert.DoesNotContain(true, Enumerable.Range(0, 50).Select(i => block.Look((4, 2 * i + 1))));
        Assert.DoesNotContain(true, Enumerable.Range(0, 50).Select(_ => block.Look((-1, 100))));
        Assert.DoesNotContain(true, new[] { (4, 7), (4, 7), (4, 7), (-1, 8), (4, 9), (4, 9), (4, 9) }.Select(block.Look));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void It_follows_what_the_record_says(bool render)
    {
        var record = HostRecord.InMemory();
        var told = new ConcurrentQueue<SoundStuck>();
        using var watch = new SoundWatch(record, told.Enqueue, everyMs: 1);
        void Run(int plugin) { if (render) record.Rendering(plugin); else record.Playing(plugin); }
        for (int i = 0; i < 400; i++) { Run(2); Thread.Sleep(1); Run(-1); }
        Assert.Empty(told);
        Run(2);
        Assert.True(SpinWait.SpinUntil(() => !told.IsEmpty, 20_000));
        Assert.Equal([new(render, render ? 60 : 5)], told);
    }
}
