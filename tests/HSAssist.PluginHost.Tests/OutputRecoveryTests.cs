using HSAssist.Plugins;
using HSAssist.PluginHost.Live;

namespace HSAssist.PluginHost.Tests;

public sealed class OutputRecoveryTests
{
    [Fact]
    public void The_first_trouble_reopens_the_same_output()
    {
        var plan = OutputRecovery.Decide(1, asio: true, asked: 128, preferred: 256, alreadyFellBack: false);
        Assert.Equal(OutputRecovery.Step.Reopen, plan.Action);
    }

    [Fact]
    public void A_second_reset_at_the_asked_size_falls_back_to_the_drivers_preferred_buffer()
    {
        var plan = OutputRecovery.Decide(2, true, 128, 256, false);
        Assert.Equal(OutputRecovery.Step.UsePreferredBuffer, plan.Action);
        Assert.Equal(256, plan.Buffer);
    }

    [Fact]
    public void No_fallback_when_the_asked_size_is_the_preferred_one_or_already_fallen_back()
    {
        Assert.Equal(OutputRecovery.Step.Reopen, OutputRecovery.Decide(2, true, 256, 256, false).Action);
        Assert.Equal(OutputRecovery.Step.Reopen, OutputRecovery.Decide(3, true, 128, 256, true).Action);
        Assert.Equal(OutputRecovery.Step.Reopen, OutputRecovery.Decide(2, false, 128, 256, false).Action);
    }

    [Fact]
    public void It_gives_up_instead_of_looping()
    {
        Assert.Equal(OutputRecovery.Step.GiveUp, OutputRecovery.Decide(4, true, 128, 256, true).Action);
    }

    [Fact]
    public void What_the_drivers_own_panel_changed_is_followed_and_nothing_else()
    {
        var choice = new LiveOutput("asio", "Card", 10, 256, 48000);
        Assert.Equal(choice, OutputRecovery.Follow(choice, 48000, 256, 48000, 256));
        Assert.Equal(choice with { SampleRate = 44100 }, OutputRecovery.Follow(choice, 48000, 256, 44100, 256));
        Assert.Equal(choice with { BufferFrames = 128 }, OutputRecovery.Follow(choice, 48000, 256, 48000, 128));
        Assert.Equal(choice, OutputRecovery.Follow(choice, 48000, 512, 48000, 512));      // another size than preferred, asked for on purpose
        var drivers = choice with { BufferFrames = 0, SampleRate = 0 };
        Assert.Equal(drivers, OutputRecovery.Follow(drivers, 48000, 256, 44100, 128));    // left to the driver: stays so
    }
}
