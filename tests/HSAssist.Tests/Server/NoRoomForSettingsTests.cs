using HSAssist.Plugins;

namespace HSAssist.Tests.Server;

/// <summary>Very large settings while nothing can be written: all others share the folder that is taken away here, so none of them runs meanwhile.</summary>
[Collection("Alone")]
public sealed class NoRoomForSettingsTests
{
    [Fact]
    public void They_stay_text()
    {
        byte[] large = new byte[StateStore.Large];
        new Random(9).NextBytes(large);
        string folder = StateStore.Folder, blocked = Path.Combine(Path.GetTempPath(), $"hsassist-blocked-{Guid.NewGuid():N}");
        File.WriteAllText(blocked, "");         // a file where the folder would be: nothing can be written there
        try
        {
            StateStore.Folder = blocked;
            Assert.Equal(Convert.ToBase64String(large), StateStore.Keep(large));
        }
        finally
        {
            StateStore.Folder = folder;
            File.Delete(blocked);
        }
    }
}
