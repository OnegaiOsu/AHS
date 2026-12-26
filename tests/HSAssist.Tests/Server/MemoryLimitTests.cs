using HSAssist.Plugins;

namespace HSAssist.Tests.Server;

/// <summary>A plug-in that takes more and more memory ends its host, and the message says so.</summary>
public sealed class MemoryLimitTests
{
    [Fact]
    public void It_is_half_of_the_memory_but_leaves_room_for_a_large_project()
    {
        Assert.Equal(16L << 30, MemoryLimit.For(32L << 30));
        Assert.Equal(32L << 30, MemoryLimit.For(64L << 30));
        Assert.Equal(8L << 30, MemoryLimit.For(8L << 30));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_host_that_takes_too_much_ends_and_it_is_said_why(bool tooMuch)
    {
        MemoryLimit.Instead = 512L << 20;
        try
        {
            using var host = new PluginHostClient(Path.Combine(AppContext.BaseDirectory, "HSAssist.StandInHost.exe"));
            var crashed = new TaskCompletionSource<HostCrash>();
            host.HostCrashed += crash => crashed.TrySetResult(crash);
            await Assert.ThrowsAnyAsync<Exception>(() => host.CallAsync("allocate", new { megabytes = tooMuch ? 1000 : 100 }, TimeSpan.FromSeconds(20)));
            var said = await crashed.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(tooMuch ? 512L << 20 : 0, said.MemoryLimit);
            if (tooMuch) Assert.StartsWith("The plug-ins used all the memory AHS lets them have (0.5 GB) and were ended.", said.Say(x => x));
            else Assert.DoesNotContain("memory", said.Say(x => x));
        }
        finally { MemoryLimit.Instead = null; }
    }
}
