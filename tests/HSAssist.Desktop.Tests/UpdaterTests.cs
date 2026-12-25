using HSAssist.Core.Updates;

namespace HSAssist.Desktop.Tests;

/// <summary>The app's side of an update.</summary>
public sealed class UpdaterTests
{
    [Fact]
    public void A_small_update_is_not_started_over_other_models()
    {
        // This copy has no models beside it at all.
        var version = AppVersion.TryParse("9.9.9")!;
        var small = new AppUpdate(version, "", "", "", UpdateFeed.SmallName(version, "0a1b2c3d"), "", 1, "");
        Assert.True(small.IsSmall);
        Assert.Contains("models", Assert.ThrowsAny<Exception>(() => Updater.Launch(small)).Message);
        // The whole one is not held up by that; here it is only not there.
        var whole = small with { FileName = "AHS-9.9.9-setup.exe" };
        Assert.False(whole.IsSmall);
        Assert.IsAssignableFrom<IOException>(Record.Exception(() => Updater.Launch(whole)));
    }
}
