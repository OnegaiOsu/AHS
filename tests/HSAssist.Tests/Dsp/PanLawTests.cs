using HSAssist.Core.Audio;

namespace HSAssist.Tests.Dsp;

public sealed class PanLawTests
{
    [Fact]
    public void The_centre_is_unchanged_and_one_side_is_3_dB_up_with_the_other_silent()
    {
        Assert.Equal((1f, 1f), PanLaw.Gains(0));
        var (left, right) = PanLaw.Gains(-1);
        Assert.Equal(Math.Sqrt(2), left, 5);
        Assert.Equal(0f, right);
        Assert.Equal((0f, left), PanLaw.Gains(1));
        // The power stays the same all the way across.
        for (double pan = -1; pan <= 1; pan += 0.1)
        {
            var (l, r) = PanLaw.Gains(pan);
            Assert.Equal(2, l * l + r * r, 5);
        }
    }
}
