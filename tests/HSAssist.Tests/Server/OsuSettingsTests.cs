using HSAssist.Server;

namespace HSAssist.Tests.Server;

public sealed class OsuSettingsTests
{
    [Theory]
    [InlineData("""{ "volumeTolerance": 0 }""", 0)]
    [InlineData("""{ "volumeTolerance": 0.05 }""", 0.5)]
    [InlineData("""{ "volumeTolerance": 0.1 }""", 1)]
    [InlineData("""{ "volumeTolerance": 0.2 }""", 2)]
    [InlineData("""{ "volumeTolerance": 0.05, "levelStepDb": 2 }""", 2)]     // chosen since: that counts
    [InlineData("{}", 1)]
    public void The_volume_choice_of_an_older_project_is_kept(string saved, double step) =>
        Assert.Equal(step, OsuEndpoints.Read(saved).LevelStepDb);
}
