using HSAssist.Core.Automation;

namespace HSAssist.Tests;

public class AutomationSliceTests
{
    [Fact]
    public void A_copied_range_pastes_its_shape_and_leaves_the_rest_of_the_curve()
    {
        var file = new AutomationFile();
        file.Set("kick", AutomationParameter.Volume, new AutomationCurve([new(0, 100), new(2, 50), new(4, 100)], 5));
        file.Set("snare", AutomationParameter.Volume, new AutomationCurve([new(0, 80), new(20, 80)], 5));
        var slice = AutomationSlice.Of(file, ["kick"], 1, 3);
        Assert.Equal(1, slice.CurveCount);
        int pasted = slice.PasteInto(file, 10, new Dictionary<string, string> { ["kick"] = "snare" });
        Assert.Equal(1, pasted);
        var snare = file.Lanes["snare"][AutomationParameter.Volume];
        Assert.Equal(75, AutomationFile.Evaluate(snare, 10, 100), 3);      // the kick's value 1 s in
        Assert.Equal(50, AutomationFile.Evaluate(snare, 11, 100), 3);      // its dip
        Assert.Equal(75, AutomationFile.Evaluate(snare, 12 - 1e-6, 100), 2);
        Assert.Equal(80, AutomationFile.Evaluate(snare, 5, 100), 3);       // before: untouched
        Assert.Equal(80, AutomationFile.Evaluate(snare, 15, 100), 3);      // after: untouched
    }
}
