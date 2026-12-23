using HSAssist.Plugins;
using HSAssist.Server;

namespace HSAssist.Tests.Server;

/// <summary>Which control a track goes to when knobs are turned in a plug-in's window.</summary>
public sealed class KnobFocusTests
{
    private readonly KnobFocus _focus = new();
    private long _now = 10_000;

    private string? Move(uint id, bool began, bool ended, int steps = 0, bool byHand = true, bool automatable = true, int after = 0)
    {
        _now += after;
        return _focus.Moved(new("hat", "eq", id, $"Knob {id}", steps, automatable, began, ended, byHand, 0.5, [new(null, 0.6)]), _now)?.Key;
    }

    [Fact]
    public void A_hand_on_a_knob_goes_to_it_once()
    {
        Assert.Equal("eq:1", Move(1, true, false));
        Assert.Null(Move(1, false, false, after: 33));
        Assert.Null(Move(1, false, true, after: 33));
        Assert.Equal("eq:2", Move(2, true, true, after: 500));
        Assert.Equal("eq:1", Move(1, true, false, after: 500));
    }

    [Fact]
    public void What_automation_or_the_plug_in_moves_goes_nowhere()
    {
        Assert.Null(Move(1, true, false, byHand: false));
        Assert.Null(Move(1, false, true, byHand: false, after: 400));
        Assert.False(_focus.Pending);
        Assert.Null(_focus.Settle(_now + 1000));
        Assert.Null(Move(2, true, true, automatable: false, after: 500));
    }

    [Fact]
    public void Several_at_once_settle_on_the_first_that_slides()
    {
        Assert.Null(Move(50, true, false, steps: 1));
        Assert.Equal("eq:2", Move(2, true, false, after: 5));
        Assert.Null(Move(3, true, false, after: 5));
        Assert.Null(Move(2, false, true, after: 30));
        Assert.Null(Move(3, false, true));
        Assert.Null(Move(50, false, true));
        Assert.Null(_focus.Settle(_now + 1000));
        // Set one after the other, each let go of before the next: still one gesture.
        Assert.Equal("eq:4", Move(4, true, true, after: 1000));
        Assert.Null(Move(5, true, true, after: 10));
        Assert.Null(Move(6, true, true, after: 10));
    }

    [Fact]
    public void A_switch_alone_is_gone_to_after_a_moment()
    {
        Assert.Null(Move(50, true, true, steps: 1));
        Assert.True(_focus.Pending);
        Assert.Null(_focus.Settle(_now + KnobFocus.Wait - 1));
        Assert.Equal("eq:50", _focus.Settle(_now + KnobFocus.Wait)?.Key);
        Assert.False(_focus.Pending);
    }
}
