using AHS.Plugins;
using AHS.Server;

namespace AHS.Tests.Server;

/// <summary>
/// Chains with very large settings in them count at once and are written on a thread of their own. Nobody ever reads something older
/// than the last edit, and nothing older than it ends up in the file. The app keeps the chains of the few projects read last, so other
/// tests would push these out.
/// </summary>
[Collection("Alone")]
public sealed class ChainSavesTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"ahs-late-{Guid.NewGuid():N}");
    private readonly List<(string File, string? Why)> _told = [];
    private readonly TimeSpan _again = ChainSaves.Again;
    private string ChainsPath => Path.Combine(_folder, ChainFile.DefaultName);

    public ChainSavesTests() { Directory.CreateDirectory(_folder); ChainSaves.Failed += Told; }
    private void Told(string file, string? why) { if (file == ChainsPath) lock (_told) _told.Add((file, why)); }

    public void Dispose()
    {
        ChainSaves.Failed -= Told;
        ChainSaves.Again = _again;
        ChainEndpoints.Written(_folder);
        // A late save whose place a newer one took may still be on its way out, with its file open.
        SpinWait.SpinUntil(() => Directory.GetFiles(_folder, "*.tmp").Length == 0, TimeSpan.FromSeconds(20));
        Directory.Delete(_folder, recursive: true);
    }

    private static readonly Lazy<string[]> Large = new(() => [.. Enumerable.Range(80, 3).Select(seed => { byte[] all = new byte[StateStore.Large]; new Random(seed).NextBytes(all); return StateStore.Keep(all); })]);

    private static ChainFile With(string state, string other = "AAAA") => new(new(StringComparer.OrdinalIgnoreCase)
    {
        ["kick"] = new([new ChainDevice("d1", "synth.vst3", "c", "Synth", "", state)]),
        ["snare"] = new([new ChainDevice("d2", "small.vst3", "c", "Small", "", other)]),
    });

    private (string, string) Now() { var chains = ChainSaves.Read(ChainsPath); return (chains.Of("kick").Devices[0].State, chains.Of("snare").Devices[0].State); }
    private (string, string) OnDisk() { var chains = ChainFile.Load(ChainsPath); return (chains.Of("kick").Devices[0].State, chains.Of("snare").Devices[0].State); }

    [Fact]
    public void An_edit_counts_at_once_and_the_file_has_it_whole_after_it()
    {
        ChainSaves.Save(ChainsPath, With("BBBB"));
        long count = ChainEndpoints.Saves(ChainsPath);
        ChainSaves.Save(ChainsPath, With(Large.Value[0]));
        Assert.Equal((Large.Value[0], "AAAA"), Now());
        Assert.True(ChainEndpoints.Saves(ChainsPath) > count);
        ChainEndpoints.Written(_folder);
        string late = File.ReadAllText(ChainsPath);
        With(Large.Value[0]).Save(ChainsPath);
        Assert.Equal(File.ReadAllText(ChainsPath), late);
        Assert.Equal([ChainsPath], Directory.GetFiles(_folder));
    }

    [Fact]
    public void Of_many_edits_in_a_row_the_last_is_in_the_file()
    {
        for (int i = 0; i < 60; i++)
        {
            ChainSaves.Save(ChainsPath, With(Large.Value[i % 3], $"{i:0000}"));
            Assert.Equal((Large.Value[i % 3], $"{i:0000}"), Now());
            if (i % 20 == 0) Thread.Sleep(350);          // one of them is being written now
        }
        ChainEndpoints.Written(_folder);
        Assert.Equal((Large.Value[2], "0059"), OnDisk());
        Assert.Equal((Large.Value[2], "0059"), Now());
        Assert.Equal([ChainsPath], Directory.GetFiles(_folder));
    }

    /// <summary>The device with the large settings is deleted, or an undo goes back to before it: that file is small, and written at once.</summary>
    [Fact]
    public void A_late_save_never_replaces_a_later_one()
    {
        for (int i = 0; i < 8; i++)
        {
            ChainSaves.Save(ChainsPath, With(Large.Value[0]));
            Thread.Sleep(280 + i * 10);         // before, while and after it is written
            if (i % 2 == 0) ChainSaves.Save(ChainsPath, With("BBBB", $"{i}")); else ChainSaves.PutBack(ChainsPath, temp => With("BBBB", $"{i}").Save(temp));
            Assert.Equal(("BBBB", $"{i}"), OnDisk());
            Assert.Equal(("BBBB", $"{i}"), Now());
            Thread.Sleep(100);
            Assert.Equal(("BBBB", $"{i}"), OnDisk());
        }
        ChainSaves.PutBack(ChainsPath, null);
        Assert.False(File.Exists(ChainsPath));
        Assert.Empty(ChainSaves.Read(ChainsPath).Lanes);
    }

    [Fact]
    public void What_goes_by_the_file_sees_one_change_for_an_edit()
    {
        ChainSaves.Save(ChainsPath, With("BBBB"));
        var small = ChainEndpoints.Stamp(ChainsPath);
        ChainSaves.Save(ChainsPath, With(Large.Value[0]));
        var waiting = ChainEndpoints.Stamp(ChainsPath);
        Assert.NotEqual(small, waiting);
        var read = ChainSaves.Read(ChainsPath);
        ChainEndpoints.Written(_folder);
        Assert.Equal(waiting, ChainEndpoints.Stamp(ChainsPath));
        Assert.Same(read, ChainSaves.Read(ChainsPath));           // and the file is not read again
        // Changed by another program after that: it is.
        File.WriteAllText(ChainsPath, """{ "lanes": {} }""");
        Assert.NotEqual(waiting, ChainEndpoints.Stamp(ChainsPath));
        Assert.Empty(ChainSaves.Read(ChainsPath).Lanes);
    }

    [Fact]
    public void What_cannot_be_written_is_told_once_kept_and_tried_again()
    {
        ChainSaves.Again = TimeSpan.FromMilliseconds(50);
        string away = _folder + "-away";
        Directory.Move(_folder, away);
        ChainSaves.Save(ChainsPath, With(Large.Value[1]));
        Assert.Throws<IOException>(() => ChainEndpoints.Written(_folder));
        Assert.False(ChainEndpoints.AllWritten(TimeSpan.FromSeconds(5)));
        ChainSaves.Save(ChainsPath, With(Large.Value[1], "CCCC"));
        Thread.Sleep(400);
        Assert.Equal((Large.Value[1], "CCCC"), Now());
        lock (_told) Assert.NotNull(Assert.Single(_told).Why);
        Directory.Move(away, _folder);
        ChainEndpoints.Written(_folder);
        Assert.Equal((Large.Value[1], "CCCC"), OnDisk());
        Assert.True(SpinWait.SpinUntil(() => { lock (_told) return _told.Count == 2; }, 5000));
        lock (_told) Assert.Null(_told[1].Why);
    }

    /// <summary>The edit after it needs no late save, and fails: the one before it is not lost with it.</summary>
    [Fact]
    public void An_edit_that_fails_leaves_the_one_before_it_to_be_saved()
    {
        ChainSaves.Again = TimeSpan.FromMilliseconds(50);
        string away = _folder + "-away";
        Directory.Move(_folder, away);
        ChainSaves.Save(ChainsPath, With(Large.Value[1]));
        Assert.ThrowsAny<IOException>(() => ChainSaves.Save(ChainsPath, With("BBBB")));
        Assert.Equal(Large.Value[1], Now().Item1);
        Directory.Move(away, _folder);
        ChainEndpoints.Written(_folder);
        Assert.Equal(Large.Value[1], OnDisk().Item1);
    }

    [Fact]
    public void Settings_that_are_gone_are_refused_at_once()
    {
        byte[] all = new byte[StateStore.Large];
        new Random(90).NextBytes(all);
        string gone = StateStore.Keep(all);
        ChainSaves.Save(ChainsPath, With("BBBB"));
        File.Delete(Path.Combine(StateStore.Folder, ChainFile.StateDigest(gone) + ".state"));
        Assert.Throws<InvalidOperationException>(() => ChainSaves.Save(ChainsPath, With(gone)));
        Assert.Equal("BBBB", Now().Item1);
        Assert.Equal("BBBB", OnDisk().Item1);
    }

    /// <summary>A copy of the project's files has every edit.</summary>
    [Fact]
    public void A_backup_waits_for_it()
    {
        ChainSaves.Save(ChainsPath, With("BBBB"));
        ChainSaves.Save(ChainsPath, With(Large.Value[2]));
        string backup = ProjectFormat.Backup(_folder, "test")!;
        Assert.Equal(Large.Value[2], ChainFile.Load(Path.Combine(backup, ChainFile.DefaultName)).Of("kick").Devices[0].State);
    }

    /// <summary>While a small file takes the place of one that is still to be written, a reader has one or the other: never the file from before both.</summary>
    [Fact]
    public void A_reader_never_goes_back_before_the_last_edit()
    {
        ChainSaves.Save(ChainsPath, With("BBBB"));
        for (int i = 0; i < 40; i++)
        {
            ChainSaves.PutBack(ChainsPath, temp => With("BBBB").Save(temp));
            ChainSaves.Save(ChainsPath, With(Large.Value[0]));
            ChainSaves.PutBack(ChainsPath, temp =>
            {
                Assert.Equal(Large.Value[0], Now().Item1);
                With("CCCC").Save(temp);
                Assert.Equal(Large.Value[0], Now().Item1);
            });
            Assert.Equal("CCCC", Now().Item1);
        }
    }

    [Fact]
    public void A_project_that_is_renamed_right_after_an_edit_takes_it_along()
    {
        File.WriteAllText(Path.Combine(_folder, AHS.Core.Refinement.RefineFile.DefaultName), "{}");
        ChainSaves.Save(ChainsPath, With(Large.Value[1]));
        string moved = ProjectFolders.Rename(_folder, Path.GetFileName(_folder) + "-new");
        try
        {
            Assert.Equal(Large.Value[1], ChainFile.Load(Path.Combine(moved, ChainFile.DefaultName)).Of("kick").Devices[0].State);
            Assert.False(Directory.Exists(_folder));
        }
        finally { Directory.Move(moved, _folder); }
    }

    /// <summary>Deleted with an edit that could not be saved: nothing goes on trying.</summary>
    [Fact]
    public void A_deleted_project_is_not_written_any_more()
    {
        ChainSaves.Again = TimeSpan.FromMilliseconds(50);
        File.WriteAllText(Path.Combine(_folder, AHS.Core.Refinement.RefineFile.DefaultName), "{}");
        Directory.CreateDirectory(Path.Combine(ChainsPath, "in the way"));
        ChainSaves.Save(ChainsPath, With(Large.Value[1]));
        ProjectFolders.Delete(_folder, folder => { Directory.Delete(folder, recursive: true); return null; });
        ChainEndpoints.Written(_folder);
        Directory.CreateDirectory(_folder);
        Thread.Sleep(500);
        Assert.Empty(Directory.GetFiles(_folder));
        Assert.Empty(ChainSaves.Read(ChainsPath).Lanes);
    }

    [Fact]
    public void Text_with_names_in_it_reads_back_as_the_same_chains()
    {
        ChainSaves.Save(ChainsPath, With(Large.Value[0], "CCCC"));
        var (text, states) = ChainEndpoints.NamedText(_folder)!.Value;
        Assert.InRange(text.Length, 200, 2000);
        Assert.Equal([Large.Value[0]], states);
        ChainSaves.Save(ChainsPath, With("BBBB"));
        Assert.Null(ChainEndpoints.NamedText(_folder));
        ChainEndpoints.PutBack(_folder, text);
        Assert.Equal((Large.Value[0], "CCCC"), Now());
        ChainEndpoints.Written(_folder);
        Assert.Equal((Large.Value[0], "CCCC"), OnDisk());
    }
}
