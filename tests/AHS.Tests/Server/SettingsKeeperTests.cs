using HSAssist.Plugins;
using HSAssist.Server;

namespace HSAssist.Tests.Server;

/// <summary>Settings that plug-ins in use hand over end up in their projects: in order, off the thread that hears them, and never lost.</summary>
public sealed class SettingsKeeperTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"hsassist-keeper-{Guid.NewGuid():N}");
    private readonly SettingsKeeper _keeper = new();
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(10);

    public SettingsKeeperTests() => Directory.CreateDirectory(_folder);
    public void Dispose() { _keeper.Flush(Long); Directory.Delete(_folder, recursive: true); }

    private string Chains(string project) => Path.Combine(_folder, project, ChainFile.DefaultName);
    private static ChainDevice Device(string id, string classId = "c") => new(id, @"C:\plug.vst3", classId, "Plug", "", "AAAA");

    /// <summary>A project with an instrument and an effect on one track, and an effect on another.</summary>
    private void Project(string name)
    {
        Directory.CreateDirectory(Path.Combine(_folder, name));
        var chains = ChainFile.Empty();
        chains.Lanes["midi:m1"] = new LaneChain([Device("fx")]) { Instrument = Device("instrument") };
        chains.Lanes["kick"] = new LaneChain([Device("fx")]);
        chains.Save(Chains(name));
    }

    private string StateOf(string project, string lane, string device) => ChainEndpoints.Find(ChainFile.Load(Chains(project)).Of(lane), device)!.State;
    private DeviceSettings Told(string project, string lane, string device, string? state, bool byApp = false, long at = 0, string classId = "c") =>
        new(PluginService.EditorKey(Path.Combine(_folder, project), lane, device), classId, state, byApp, at);

    [Fact]
    public void Settings_go_to_the_device_they_are_from()
    {
        Project("One");
        Project("Two");
        Assert.Null(_keeper.SavedAt(Told("One", "kick", "fx", null).Key));
        _keeper.Take(Told("One", "midi:m1", "instrument", "BBBB", at: 5));
        _keeper.Take(Told("One", "kick", "fx", "CCCC", at: 9));
        Assert.True(_keeper.Flush(Long));
        Assert.Equal(("BBBB", "AAAA", "CCCC"), (StateOf("One", "midi:m1", "instrument"), StateOf("One", "midi:m1", "fx"), StateOf("One", "kick", "fx")));
        Assert.Equal(9, _keeper.Taken);
        Assert.InRange(_keeper.SavedAt(Told("One", "kick", "fx", null).Key)!.Value, DateTime.UtcNow.AddSeconds(-10), DateTime.UtcNow);
        Assert.Null(_keeper.SavedAt(Told("One", "midi:m1", "fx", null).Key));
    }

    [Fact]
    public void A_device_that_is_gone_or_has_another_plugin_by_now_is_left_alone()
    {
        Project("One");
        byte[] before = File.ReadAllBytes(Chains("One"));
        _keeper.Take(Told("One", "midi:m1", "instrument", "BBBB", classId: "the one before", at: 3));
        _keeper.Take(Told("One", "midi:m1", "gone", "BBBB"));
        _keeper.Take(Told("One", "nowhere", "fx", "BBBB"));
        _keeper.Take(Told("Deleted", "kick", "fx", "BBBB"));
        Assert.True(_keeper.Flush(Long));
        Assert.Equal(before, File.ReadAllBytes(Chains("One")));
        Assert.False(Directory.Exists(Path.Combine(_folder, "Deleted")));
        // Taken all the same: an arrangement made from here on has them.
        Assert.Equal(3, _keeper.Taken);
    }

    [Fact]
    public void Of_several_that_wait_the_last_is_saved_and_one_by_hand_stays_one()
    {
        using var writing = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        var written = new List<string>();
        _keeper.Write = (_, all) =>
        {
            written.Add(string.Join(' ', all.Select(k => $"{k.Device}={k.State}{(k.ByApp ? " by the app" : "")}")));
            writing.Set();
            go.Wait(Long);
        };
        _keeper.Take(Told("One", "kick", "a", "1", at: 1));
        Assert.True(writing.Wait(Long));
        // All of this comes while the first is being written: it waits for nobody, and nobody waits for it.
        _keeper.Take(Told("One", "kick", "a", "2", at: 2));
        _keeper.Take(Told("One", "kick", "b", "3", byApp: true, at: 3));
        _keeper.Take(Told("One", "kick", "c", "4", at: 4));
        _keeper.Take(Told("One", "kick", "b", "5", byApp: true, at: 5));
        _keeper.Take(Told("One", "kick", "a", "6", byApp: true, at: 6));
        Assert.Equal(0, _keeper.Taken);
        Assert.False(_keeper.Flush(TimeSpan.FromMilliseconds(50)));
        go.Set();
        Assert.True(_keeper.Flush(Long));
        Assert.Equal(["a=1", "c=4 b=5 by the app a=6"], written);
        Assert.Equal(6, _keeper.Taken);
    }

    [Fact]
    public void A_file_that_cannot_be_written_is_tried_again_until_it_can()
    {
        var failures = new List<string?>();
        _keeper.Failed += failures.Add;
        int tries = 0;
        string? saved = null;
        _keeper.Write = (_, all) => { if (++tries < 3) throw new IOException("The disk is full."); saved = all.Single().State; };
        _keeper.Take(Told("One", "kick", "fx", "BBBB", at: 4));
        Assert.False(_keeper.Flush(TimeSpan.FromMilliseconds(300)));
        Assert.Equal((0, null), (_keeper.Taken, _keeper.SavedAt(Told("One", "kick", "fx", null).Key)));
        Assert.True(_keeper.Flush(Long));
        Assert.Equal((3, "BBBB", 4), (tries, saved, _keeper.Taken));
        Assert.Equal(["The disk is full.", null], failures);
        // Something that does not pass does not hold up what comes after it.
        _keeper.Write = (_, _) => throw new InvalidOperationException("no");
        _keeper.Take(Told("One", "kick", "fx", "CCCC", at: 5));
        Assert.True(_keeper.Flush(Long));
        Assert.Equal(["The disk is full.", null, "no"], failures);
        Assert.Equal(4, _keeper.Taken);
    }

    [Fact]
    public void A_plugin_that_does_not_hand_them_over_keeps_the_last_ones_and_is_named_once()
    {
        Project("One");
        var refused = new List<string>();
        _keeper.Refused += (folder, lane, device) => refused.Add($"{Path.GetFileName(folder)} {lane} {device}");
        _keeper.Take(Told("One", "kick", "fx", "BBBB"));
        _keeper.Take(Told("One", "kick", "fx", null));
        _keeper.Take(Told("One", "kick", "fx", null));
        Assert.True(_keeper.Flush(Long));
        Assert.Equal("BBBB", StateOf("One", "kick", "fx"));
        Assert.Equal(["One kick fx"], refused);
        _keeper.Take(Told("One", "kick", "fx", "CCCC"));
        _keeper.Take(Told("One", "kick", "fx", null));
        Assert.Equal(2, refused.Count);
    }

    [Fact]
    public void A_devices_name_is_made_of_its_folder_track_and_place()
    {
        Assert.Equal((@"D:\Songs\A - B", "midi:m1", "fx"), PluginService.PartsOf(PluginService.EditorKey(@"D:\Songs\A - B", "midi:m1", "fx")));
        Assert.Throws<ArgumentException>(() => PluginService.PartsOf("nothing"));
    }
}
