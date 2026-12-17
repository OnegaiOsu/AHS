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
}
