using System.Collections.Concurrent;
using System.Diagnostics;
using HSAssist.Core.IO;
using HSAssist.Plugins;

namespace HSAssist.Server;

/// <summary>
/// The saves of chains.json, and which chains a project has now. A synth may keep its samples in its settings (<see cref="StateStore"/>): the
/// file is hundreds of megabytes then, and every edit of a device writes all of it. Such an edit counts at once, and the file follows on a
/// thread of its own, the last of several edits in a row only. Whoever needs the file itself waits for it (<see cref="Wait"/>).
/// </summary>
internal static class ChainSaves
{
    /// <summary>A project's file.</summary>
    private sealed class Chains(string path)
    {
        public string Path => path;
        /// <summary>What is not in the file yet (null: the file has everything).</summary>
        public volatile ChainFile? Waiting;
        /// <summary>The same while a newer save takes its place: until that is in the file, this is what the project has.</summary>
        public volatile ChainFile? Leaving;
        /// <summary>The file as the last late save left it: its time and size.</summary>
        public (long Ticks, long Length)? Left;
        /// <summary>The late saves asked for, and those that failed.</summary>
        public long Asked, Failures;
        /// <summary>Why the last one failed (null: it did not).</summary>
        public string? Why;
        public bool Working, Hurry;
    }

    private static readonly ConcurrentDictionary<string, Chains> All = new(StringComparer.OrdinalIgnoreCase);
    private static readonly FileCache<ChainFile> Files = new(path => DamagedFile.Read(path, ChainFile.Load) ?? ChainFile.Empty(), stamp: Stamp);

    /// <summary>Edits that come so soon after each other are one save.</summary>
    private static readonly TimeSpan Soon = TimeSpan.FromMilliseconds(300);
    /// <summary>One that failed (a full disk, a file held by another program) is tried again after this.</summary>
    internal static TimeSpan Again { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>A project's file cannot be written (its path, and why): once, and it goes on trying. Null: now it was.</summary>
    public static event Action<string, string?>? Failed;

    private static Chains Of(string path) => All.GetOrAdd(Path.GetFullPath(path), static p => new(p));

    /// <summary>How many times this program has saved the file, late saves as they are asked for.</summary>
    public static long Count(string path)
    {
        var file = Of(path);
        return AtomicFile.Version(path) + ChainFile.Saves(path) + Interlocked.Read(ref file.Asked);
    }

    /// <summary>What a copy of the chains goes by: another one after every edit and undo, and the same while a late save is written and after it.</summary>
    public static FileStamp Stamp(string path)
    {
        var file = Of(path);
        (long, long)? left;
        long count = Count(path);
        lock (file)
        {
            if (file.Waiting is not null) return new(0, -2, count);
            left = file.Left;
        }
        var stamp = FileStamp.Of(path, count, ChainFile.Exists);
        return left == (stamp.Ticks, stamp.Length) ? new(0, -2, count) : stamp;
    }

    /// <summary>The project's chains (shared: read them, never change them). A damaged file has none, and a copy of it is kept.</summary>
    public static ChainFile Read(string path)
    {
        if (NotThere(path) is { } waiting) return waiting;
        var chains = Files.Get(path);
        // Very large settings that were cleared away meanwhile are in the project's file: reading it puts them back.
        return chains.Kept.All(StateStore.Has) ? chains : Files.Get(path, p => DamagedFile.Read(p, ChainFile.Load) ?? ChainFile.Empty());
    }

    /// <summary>The same as a project is opened, on that job's thread: read anew, and a damaged file throws a <see cref="System.Text.Json.JsonException"/>.</summary>
    public static ChainFile Open(string path) => NotThere(path) ?? Files.Get(path, ChainFile.Load);

    /// <summary>What the project has and its file has not (null: the file has everything).</summary>
    private static ChainFile? NotThere(string path) { var file = Of(path); lock (file) return file.Waiting ?? file.Leaving; }

    /// <summary>Saves a project's chains: at once, or late when there are very large settings in them.</summary>
    /// <param name="toDisk">Waits until the disk has it (a late one always does).</param>
    public static void Save(string path, ChainFile chains, bool toDisk = false)
    {
        // Whoever made them may go on changing theirs.
        chains = new(new Dictionary<string, LaneChain>(chains.Lanes, StringComparer.OrdinalIgnoreCase));
        if (chains.Kept.Any())
        {
            // Said now and not later: the edit is refused, and the file stays as it was.
            if (!chains.Kept.All(StateStore.Has)) throw new InvalidOperationException("A plug-in's settings are missing from AHS's files.");
            Later(Of(path), chains);
        }
        else Now(path, () => chains.Save(path, toDisk));
        Files.Put(path, chains);
    }

    /// <summary>Puts a file without very large settings back as it was.</summary>
    /// <param name="write">Writes it to the path it is given. Null: there was none.</param>
    public static void PutBack(string path, Action<string>? write) => Now(path, () => ChainFile.Save(path, write));

    private static void Now(string path, Action save)
    {
        var file = Of(path);
        ChainFile? before;
        // From here on a late save that is being written does not replace the file any more.
        lock (file) (before, file.Leaving, file.Waiting) = (file.Waiting, file.Waiting, null);
        try { save(); }
        catch when (before is not null) { Later(file, before); throw; }
        finally { file.Leaving = null; }
        bool failed;
        lock (file)
        {
            (failed, file.Why) = (file.Why is not null, null);
            Monitor.PulseAll(file);
        }
        if (failed) Failed?.Invoke(file.Path, null);
    }

    private static void Later(Chains file, ChainFile chains)
    {
        lock (file)
        {
            file.Waiting = chains;
            Interlocked.Increment(ref file.Asked);
            if (file.Working) return;
            file.Working = true;
        }
        _ = Task.Factory.StartNew(() => Work(file), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private static void Work(Chains file)
    {
        while (true)
        {
            ChainFile? now;
            lock (file)
            {
                if (!file.Hurry && file.Waiting is not null) Monitor.Wait(file, Soon);
                now = file.Waiting;
                if (now is null) { file.Working = file.Hurry = false; Monitor.PulseAll(file); return; }
            }
            try
            {
                now.SaveLate(file.Path, wanted: () => ReferenceEquals(file.Waiting, now), done: () =>
                {
                    var there = FileStamp.Of(file.Path, 0);
                    lock (file)
                    {
                        if (!ReferenceEquals(file.Waiting, now)) return;
                        (file.Waiting, file.Left) = (null, (there.Ticks, there.Length));
                        Monitor.PulseAll(file);
                    }
                });
                if (Interlocked.Exchange(ref file.Why, null) is not null) Failed?.Invoke(file.Path, null);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                bool first;
                lock (file)
                {
                    first = file.Why is null;
                    file.Why = e.Message;
                    file.Failures++;
                    file.Hurry = false;
                    Monitor.PulseAll(file);
                }
                if (first) Failed?.Invoke(file.Path, e.Message);
                lock (file) if (file.Waiting is not null && !file.Hurry) Monitor.Wait(file, Again);
            }
        }
    }

    /// <summary>Waits until the file has everything. Throws an <see cref="IOException"/> with the reason when it cannot be written, or not in this time.</summary>
    public static void Wait(string path, TimeSpan? most = null)
    {
        var file = Of(path);
        var clock = Stopwatch.StartNew();
        lock (file)
        {
            if (file.Waiting is null) return;
            long failures = file.Failures;
            file.Hurry = true;
            Monitor.PulseAll(file);
            while (file.Waiting is not null)
            {
                if (file.Failures > failures) throw new IOException($"Plug-in settings can't be saved: {file.Why}");
                var left = (most ?? TimeSpan.FromMinutes(5)) - clock.Elapsed;
                if (left <= TimeSpan.Zero || !Monitor.Wait(file, left)) throw new IOException("Plug-in settings take too long to save.");
            }
        }
    }

    /// <summary>The project was deleted: what its file does not have yet is not written any more.</summary>
    public static void Forget(string path)
    {
        var file = Of(path);
        lock (file) { (file.Waiting, file.Why) = (null, null); Monitor.PulseAll(file); }
    }

    /// <summary>Waits for every project's file, as the app closes. False: one could not be written in this time.</summary>
    public static bool WaitForAll(TimeSpan most)
    {
        var clock = Stopwatch.StartNew();
        bool all = true;
        foreach (string path in All.Keys)
            try { Wait(path, most - clock.Elapsed); }
            catch (IOException) { all = false; }
        return all;
    }
}
