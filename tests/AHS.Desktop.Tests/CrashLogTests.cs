namespace HSAssist.Desktop.Tests;

public sealed class CrashLogTests
{
    [Fact]
    public void It_starts_again_past_a_size_and_keeps_the_one_before() => Ui.Run(() =>
    {
        string old = Path.ChangeExtension(App.CrashLog, ".old.log");
        if (File.Exists(App.CrashLog)) File.Delete(App.CrashLog);
        App.NoteCrash("the first " + new string('x', 2000), most: 1000);
        App.NoteCrash("the second", most: 1000);
        Assert.Contains("the first", File.ReadAllText(old));
        Assert.EndsWith("the second", File.ReadAllText(App.CrashLog).TrimEnd());
        Assert.DoesNotContain("the first", File.ReadAllText(App.CrashLog));
        App.NoteCrash("the third", most: 1000);
        Assert.Contains("the second", File.ReadAllText(App.CrashLog));
        File.Delete(old);
        if (File.Exists(App.CrashLog)) File.Delete(App.CrashLog);
    });
}
