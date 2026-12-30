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

    [Theory]
    [InlineData("{}")]
    [InlineData("""{ "hitnormal": null }""")]
    public void An_older_project_has_no_hitnormal_of_its_own(string saved) => Assert.Equal(new(), OsuEndpoints.Read(saved).Hitnormal);

    /// <summary>MP3 went after 0.2.0 (its files start with silence): such a project opens, and exports OGG.</summary>
    [Theory]
    [InlineData("""{ "format": { "kind": "mp3", "sampleRate": 0, "mono": true, "mp3Kbps": 128, "oggQuality": 0.6 } }""", "ogg", true, 0.6)]
    [InlineData("""{ "format": { "kind": "mp3", "mp3Kbps": 320 } }""", "ogg", false, 0.4)]
    [InlineData("""{ "format": { "kind": "ogg", "sampleRate": 22050, "mp3Kbps": 192, "oggQuality": 0.2 } }""", "ogg", false, 0.2)]
    [InlineData("""{ "format": { "kind": "wav", "mono": true } }""", "wav", true, 0.4)]
    [InlineData("""{ "format": null }""", "wav", false, 0.4)]
    [InlineData("{}", "wav", false, 0.4)]
    public void An_older_projects_sample_format_is_one_there_still_is(string saved, string kind, bool mono, double quality)
    {
        var format = OsuEndpoints.Read(saved).Format;
        Assert.Equal((kind, mono, quality), (format.Kind, format.Mono, format.OggQuality));
    }
}
