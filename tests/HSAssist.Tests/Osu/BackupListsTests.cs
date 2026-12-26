using HSAssist.Core.IO;
using HSAssist.Osu;

namespace HSAssist.Tests.Osu;

/// <summary>The app keeps the lists of one project: tests that look into others' backups at the same moment would push them out.</summary>
[CollectionDefinition(nameof(BackupListsTests), DisableParallelization = true)]
public sealed class OneProjectsBackups;

/// <summary>A backup's list is read once, and again only when there is something new in it.</summary>
[Collection(nameof(BackupListsTests))]
public sealed class BackupListsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hsassist-lists-" + Guid.NewGuid().ToString("N"));
    private string Work => Path.Combine(_root, "osu");
    private readonly List<string> _read = [];

    public BackupListsTests() => MapsetApply.ListRead += Count;

    public void Dispose()
    {
        MapsetApply.ListRead -= Count;
        Directory.Delete(_root, recursive: true);
    }

    private void Count(string folder) { if (folder.StartsWith(_root, StringComparison.Ordinal)) lock (_read) _read.Add(Path.GetFileName(folder)); }

    private string ListOf(string name) => Path.Combine(Work, "backups", name, "manifest.json");

    private void Put(string name, int day, params string[] created)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ListOf(name))!);
        File.WriteAllText(ListOf(name), $$"""{"mapsetFolder":"C:\\Songs\\1 a","time":"2026-01-{{day:00}}T12:00:00","created":[{{string.Join(',', created.Select(c => $"\"{c}\""))}}],"replaced":[],"removed":[],"complete":true,"restored":false}""");
    }

    /// <summary>What the backups are, newest first, and which of their lists were read for it.</summary>
    private (string Backups, string Read) Look()
    {
        _read.Clear();
        string backups = string.Join(' ', MapsetApply.Backups(Work, out var unreadable).Select(b => $"{Path.GetFileName(b.Folder)}:{b.Manifest.Created.Count}"));
        return ($"{backups}{(unreadable.Count > 0 ? $" damaged {string.Join(' ', unreadable.Select(Path.GetFileName))}" : "")}", string.Join(' ', _read.Order()));
    }

    [Fact]
    public void A_list_is_read_once_until_its_backup_changes()
    {
        Assert.Throws<DirectoryNotFoundException>(() => File.ReadAllText(ListOf("a")));
        Assert.Equal(("", ""), Look());
        Put("a", 1, "x.wav");
        Put("b", 2, "x.wav", "y.wav");
        Assert.Equal(("b:2 a:1", "a b"), Look());
        for (int i = 0; i < 5; i++) Assert.Equal(("b:2 a:1", ""), Look());

        // A new one: only that one.
        Put("c", 3);
        Assert.Equal(("c:0 b:2 a:1", "c"), Look());
        // One that went is not there any more, and is read when it is back.
        Directory.Move(Path.Combine(Work, "backups", "b"), Path.Combine(_root, "away"));
        Assert.Equal(("c:0 a:1", ""), Look());
        Directory.Move(Path.Combine(_root, "away"), Path.Combine(Work, "backups", "b"));
        Assert.Equal(("c:0 b:2 a:1", "b"), Look());
    }

    [Fact]
    public void Another_time_another_size_and_a_write_by_the_app_are_changes()
    {
        Put("a", 1, "x.wav");
        Put("b", 2, "x.wav");
        Look();
        var time = File.GetLastWriteTimeUtc(ListOf("a"));
        // Another size at the same time.
        Put("a", 1, "x.wav", "y.wav");
        File.SetLastWriteTimeUtc(ListOf("a"), time);
        Assert.Equal(("b:1 a:2", "a"), Look());
        // Another time at the same size.
        Put("a", 9, "x.wav", "y.wav");
        File.SetLastWriteTimeUtc(ListOf("a"), time.AddSeconds(1));
        Assert.Equal(("a:2 b:1", "a"), Look());
        // The app's own write counts by itself, whatever the clock and the size say.
        string text = File.ReadAllText(ListOf("a")).Replace("2026-01-09", "2026-01-01");
        AtomicFile.Write(ListOf("a"), temp => { File.WriteAllText(temp, text); File.SetLastWriteTimeUtc(temp, time.AddSeconds(1)); });
        Assert.Equal(("b:1 a:2", "a"), Look());
        Assert.Equal(("b:1 a:2", ""), Look());
    }

    [Fact]
    public void A_damaged_list_is_told_of_every_time_and_read_again_once_it_is_whole()
    {
        Put("a", 1, "x.wav");
        Directory.CreateDirectory(Path.Combine(Work, "backups", "none"));
        Directory.CreateDirectory(Path.GetDirectoryName(ListOf("b"))!);
        File.WriteAllText(ListOf("b"), "{ half");
        Assert.Equal("a:1 damaged b none", Sorted(Look().Backups));
        Assert.Equal("a:1 damaged b none", Sorted(Look().Backups));
        Assert.DoesNotContain("b", _read);
        Put("b", 2);
        Assert.Equal("b:0 a:1 damaged none", Look().Backups);

        static string Sorted(string text) => text.Split(" damaged ") is [var backups, var damaged] ? $"{backups} damaged {string.Join(' ', damaged.Split(' ').Order())}" : text;
    }

    [Fact]
    public void Each_project_sees_its_own_backups()
    {
        Put("a", 1, "x.wav");
        string other = Path.Combine(_root, "other");
        Assert.Equal(("a:1", "a"), Look());
        Assert.Empty(MapsetApply.Backups(other));
        Assert.Equal("a:1", Look().Backups);
    }
}
