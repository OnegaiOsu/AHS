using System.Text;
using System.Text.Json;
using HSAssist.Plugins;
using HSAssist.Server;

namespace HSAssist.Tests.Server;

/// <summary>A synth that keeps its samples in its settings (114 MB in one preset): they are once on the disk, not many times in memory.</summary>
public sealed class LargeSettingsTests : IDisposable
{
    private const int Size = 114 << 20;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"hsassist-large-{Guid.NewGuid():N}");
    private string ChainsPath => Path.Combine(_folder, ChainFile.DefaultName);

    public LargeSettingsTests() => Directory.CreateDirectory(_folder);
    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static byte[] Settings(int seed, int size)
    {
        byte[] processor = new byte[size];
        new Random(seed).NextBytes(processor);
        "V3ST"u8.CopyTo(processor);
        BitConverter.TryWriteBytes(processor.AsSpan(4), 1);
        BitConverter.TryWriteBytes(processor.AsSpan(8), size - 16);
        BitConverter.TryWriteBytes(processor.AsSpan(size - 4), 0);
        return processor;
    }

    private static ChainFile With(params string[] states)
    {
        var chains = ChainFile.Empty();
        for (int i = 0; i < states.Length; i++) chains.Lanes[$"lane{i}"] = new([new ChainDevice("d1", "synth.vst3", "c", "Synth", "", states[i])]);
        return chains;
    }

    [Fact]
    public void They_are_a_short_name_that_says_what_is_in_them()
    {
        byte[] one = Settings(1, StateStore.Large), other = Settings(2, StateStore.Large);
        string name = StateStore.Keep(one);
        Assert.True(StateStore.IsKept(name));
        Assert.True(name.Length < 100);
        Assert.Equal(one, StateStore.Bytes(name));
        Assert.Equal(name, StateStore.Keep([.. one]));
        Assert.NotEqual(name, StateStore.Keep(other));
        Assert.True(PluginState.Same(name, StateStore.Keep(one)));
        Assert.False(PluginState.Same(name, StateStore.Keep(other)));
        Assert.Null(PluginState.Places(name, StateStore.Keep(other)));
        Assert.False(PluginState.IsEmpty(name));
        // The sounds rendered with them before are still theirs.
        Assert.Equal(ChainFile.StateDigest(Convert.ToBase64String(one)), ChainFile.StateDigest(name));
    }

    [Fact]
    public void Smaller_ones_stay_text()
    {
        byte[] small = Settings(1, StateStore.Large - 1);
        Assert.Equal(Convert.ToBase64String(small), StateStore.Keep(small));
        Assert.Equal(small, StateStore.Bytes(StateStore.Keep(small)));
    }

    [Fact]
    public void A_projects_file_has_them_whole_as_it_always_did()
    {
        byte[] large = Settings(3, StateStore.Large + 1000);
        // A file of a version before this one.
        string old = JsonSerializer.Serialize(new
        {
            lanes = new Dictionary<string, object> { ["lane0"] = new { devices = new[] { new { id = "d1", path = "synth.vst3", classId = "c", name = "Synth", vendor = "", state = Convert.ToBase64String(large), bypass = false } }, roll = 0 } },
        });
        File.WriteAllText(ChainsPath, old, new UTF8Encoding(true));
        var chains = ChainFile.Load(ChainsPath);
        string name = chains.Of("lane0").Devices[0].State;
        Assert.Equal(StateStore.Keep(large), name);

        chains.Save(ChainsPath);
        string text = File.ReadAllText(ChainsPath);
        Assert.DoesNotContain("@state", text);
        using (var file = JsonDocument.Parse(text))
            Assert.Equal(large, file.RootElement.GetProperty("lanes").GetProperty("lane0").GetProperty("devices")[0].GetProperty("state").GetBytesFromBase64());
        Assert.Equal(name, ChainFile.Load(ChainsPath).Of("lane0").Devices[0].State);
    }

    [Fact]
    public void A_message_about_them_is_short()
    {
        string name = StateStore.Keep(Settings(4, StateStore.Large));
        Assert.True(Protocol.Event(Ops.SettingsChanged, new DeviceSettings("a|b|c", "x", name)).Length < 500);
    }

    [Fact]
    public void Ones_that_are_gone_are_an_error_and_never_a_name_in_the_file()
    {
        string name = StateStore.Keep(Settings(5, StateStore.Large));
        With("AAAA").Save(ChainsPath);
        foreach (string file in Directory.GetFiles(StateStore.Folder, $"{ChainFile.StateDigest(name)}*")) File.Delete(file);
        Assert.Throws<InvalidOperationException>(() => With(name).Save(ChainsPath));
        Assert.Equal("AAAA", ChainFile.Load(ChainsPath).Of("lane0").Devices[0].State);
        Assert.Equal([ChainsPath], Directory.GetFiles(_folder));
    }

    [Fact]
    public void Two_copies_of_the_app_leave_each_other_alone_and_what_a_dead_one_left_goes()
    {
        string all = Path.Combine(_folder, "states");
        using var other = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ping", "-n 60 127.0.0.1") { CreateNoWindow = true, RedirectStandardOutput = true })!;
        try
        {
            string running = Path.Combine(all, $"{other.Id}"), dead = Path.Combine(all, $"{int.MaxValue}"), ours = Path.Combine(all, $"{Environment.ProcessId}");
            foreach (string folder in new[] { running, dead, ours }) File.WriteAllText(Path.Combine(Directory.CreateDirectory(folder).FullName, "a.state"), "x");
            Assert.Equal(ours, StateStore.Own(all));
            Assert.False(Directory.Exists(ours));
            Directory.CreateDirectory(ours);
            StateStore.Tidy(all);
            Assert.True(File.Exists(Path.Combine(running, "a.state")));
            Assert.False(Directory.Exists(dead));
            Assert.True(Directory.Exists(ours));
            // The other program has the number of a copy of the app that crashed before it was started.
            Directory.SetLastWriteTimeUtc(running, DateTime.UtcNow.AddHours(-1));
            StateStore.Tidy(all);
            Assert.False(Directory.Exists(running));
        }
        finally { other.Kill(); }
    }

    [Fact]
    public void One_cut_short_is_never_saved_and_the_project_stays_as_it_was()
    {
        string name = StateStore.Keep(Settings(8, StateStore.Large));
        With("AAAA").Save(ChainsPath);
        string file = Path.Combine(StateStore.Folder, ChainFile.StateDigest(name) + ".state");
        using (var cut = new FileStream(file, FileMode.Open)) cut.SetLength(1000);
        Assert.False(StateStore.Has(name));
        Assert.Throws<InvalidOperationException>(() => StateStore.Bytes(name));
        Assert.Throws<InvalidOperationException>(() => With(name).Save(ChainsPath));
        Assert.Equal("AAAA", ChainFile.Load(ChainsPath).Of("lane0").Devices[0].State);
        // Handed over once more, it is whole again.
        Assert.Equal(name, StateStore.Keep(Settings(8, StateStore.Large)));
        Assert.True(StateStore.Has(name));
    }

    [Fact]
    public void Without_room_on_the_disk_they_stay_text()
    {
        byte[] large = Settings(9, StateStore.Large);
        string folder = StateStore.Folder, blocked = Path.Combine(_folder, "blocked");
        File.WriteAllText(blocked, "");         // a file where the folder would be: nothing can be written there
        try
        {
            StateStore.Folder = blocked;
            Assert.Equal(Convert.ToBase64String(large), StateStore.Keep(large));
        }
        finally { StateStore.Folder = folder; }
    }

    [Fact]
    public void Saving_a_project_with_114_MB_of_them_makes_no_copy_in_memory()
    {
        var chains = With(StateStore.Keep(Settings(10, Size)));
        chains.Save(ChainsPath);
        long before = GC.GetAllocatedBytesForCurrentThread();
        chains.Save(ChainsPath);
        long made = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(made < 8L << 20, $"{made >> 20} MB");
        // Once: a track's effects are not in the file a second time, as those that are installed or missing.
        Assert.InRange(new FileInfo(ChainsPath).Length, Size / 3 * 4L, Size / 3 * 4L + 10_000);
    }

    /// <summary>An export renders in hosts of its own; each finds the settings by their name.</summary>
    [Fact]
    public async Task Every_host_is_told_where_they_are()
    {
        string name = StateStore.Keep(Settings(41, StateStore.Large));
        using var host = new PluginHostClient(Path.Combine(AppContext.BaseDirectory, "HSAssist.StandInHost.exe"));
        Assert.Equal(StateStore.Large, await host.CallAsync<int>("lengthOf", new StateBlob(0, name), TimeSpan.FromSeconds(20)));
    }

    /// <summary>What a preset dragged onto the synth does in the app: the settings are saved, and read again.</summary>
    [Fact]
    public void Ten_changes_of_114_MB_take_little_memory()
    {
        With("").Save(ChainsPath);
        GC.Collect();
        long before = GC.GetTotalMemory(true), most = 0;
        for (int i = 0; i < 10; i++)
        {
            // Two presets in turn, so the test needs little of the disk.
            string name = StateStore.Keep(Settings(10 + i % 2, Size));
            ChainEndpoints.SetStates(_folder, [new("lane0", "d1", null, name)]);
            ChainEndpoints.Written(_folder);
            Assert.Equal(name, ChainFile.Load(ChainsPath).Of("lane0").Devices[0].State);
            most = Math.Max(most, GC.GetTotalMemory(true) - before);
        }
        Assert.True(most < 700L << 20, $"{most >> 20} MB stayed");
    }
}
