using System.Collections.Concurrent;

namespace HSAssist.Core.IO;

/// <summary>
/// Writes a file whole or not at all: into a temporary file of its own beside it, then moved over it. A reader on
/// another thread never sees half a file, a crash mid-write keeps the old one, and two writers never share a
/// temporary file. Every write is counted, so an edit is noticed even when the file's time and size did not move.
/// </summary>
public static class AtomicFile
{
    private static readonly ConcurrentDictionary<string, long> Versions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How many times this program has written the file.</summary>
    public static long Version(string path) => Versions.TryGetValue(Path.GetFullPath(path), out long n) ? n : 0;

    public static void WriteAllText(string path, string text) => Write(path, temp => File.WriteAllText(temp, text));

    /// <summary>Makes the file with <paramref name="write"/> (given the temporary path) and puts it in place.</summary>
    public static void Write(string path, Action<string> write)
    {
        string full = Path.GetFullPath(path), temp = $"{full}.{Guid.NewGuid():N}.tmp";
        try
        {
            write(temp);
            Replace(temp, full);
            Versions.AddOrUpdate(full, 1, (_, n) => n + 1);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* left behind, never read */ }
        }
    }

    /// <summary>
    /// How long a save waits for a file others hold. Windows does not replace a file while it is open, not even for reading,
    /// and a file read all the time is free only for moments: the wait is many short looks, not a few long ones.
    /// </summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    // Saves of one file go one after another: two at once refuse each other on Windows. Each file has its own turn: a save may wait
    // seconds for its file, and whoever looks for another one does not wait with it.
    private static readonly ConcurrentDictionary<string, object> Turns = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Moves a finished file over another; whoever holds the old one for a moment (a reader, a virus scanner) is waited for.</summary>
    public static void Replace(string from, string to) => Replace(from, to, static (a, b) => File.Move(a, b, overwrite: true));

    internal static void Replace(string from, string to, Action<string, string> move)
    {
        string full = Path.GetFullPath(to);
        lock (Turns.GetOrAdd(full, static _ => new object()))
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                try { move(from, full); return; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException && clock.Elapsed < Patience && File.Exists(from) && !Fixed(full))
                {
                    Thread.Sleep(Random.Shared.Next(1, clock.ElapsedMilliseconds < 200 ? 4 : 12));
                }
            }
        }
    }

    /// <summary>
    /// Whether the file is there. In the instant one is replaced Windows says it is not: whoever takes that for "nothing saved yet"
    /// goes on with nothing. So a file that seems to be missing is looked for again once no save of it is under way.
    /// </summary>
    public static bool Exists(string path)
    {
        if (File.Exists(path)) return true;
        string full = Path.GetFullPath(path);
        // Never saved by this program, so not being replaced either.
        if (!Turns.TryGetValue(full, out var turn)) return false;
        lock (turn) return File.Exists(full);
    }

    /// <summary>Marked read-only: waiting does not help.</summary>
    private static bool Fixed(string path)
    {
        try { return File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>What a file holds, also when it is being replaced this very moment. Null: there is no such file. One that others hold throws at once.</summary>
    public static byte[]? ReadIfThere(string path)
    {
        for (int attempt = 0; Exists(path); attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                byte[] all = new byte[stream.Length];
                stream.ReadExactly(all);
                return all;
            }
            catch (FileNotFoundException) when (attempt < 40) { /* it went just now: there again, or deleted */ }
        }
        return null;
    }

    /// <summary>A file's text, waited for when it is being replaced this very moment. A missing file throws, as with <see cref="File.ReadAllText(string)"/>.</summary>
    public static string ReadAllText(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                // Shared with everyone: reading never stands in the way of another program or a save that can work around it.
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
            catch (FileNotFoundException) when (attempt < 40 && Exists(path)) { /* there again */ }
            catch (Exception e) when (e is IOException and not (FileNotFoundException or DirectoryNotFoundException) or UnauthorizedAccessException && attempt < 40)
            {
                Thread.Sleep(Random.Shared.Next(1, 8));
            }
        }
    }
}

/// <summary>
/// A file parsed again only when it changed (its time, its size, or a write by this program). What it returns is
/// shared: read it, never change it. Holds the few files used last.
/// </summary>
/// <param name="stamp">What says whether a file is still the same, where it is not those three.</param>
public sealed class FileCache<T>(Func<string, T> read, int keep = 4, Func<string, FileStamp>? stamp = null) where T : class
{
    private readonly object _gate = new();
    private readonly List<(string Path, FileStamp Stamp, T Value)> _files = [];

    public T Get(string path)
    {
        var stamp = Of(path);
        lock (_gate)
        {
            int at = _files.FindIndex(f => f.Path == path);
            if (at >= 0 && _files[at].Stamp == stamp) return _files[at].Value;
        }
        return Get(path, read);
    }

    /// <summary>Reads the file whatever is known of it. What the reader throws, this throws.</summary>
    public T Get(string path, Func<string, T> read)
    {
        var stamp = Of(path);
        var value = read(path);
        lock (_gate)
        {
            _files.RemoveAll(f => f.Path == path);
            // Written while it was read: what was read may be the older one, so the next reader looks again.
            if (Of(path) == stamp) _files.Insert(0, (path, stamp, value));
            if (_files.Count > keep) _files.RemoveAt(_files.Count - 1);
        }
        return value;
    }

    /// <summary>What the file holds now, as this program just saved it.</summary>
    public void Put(string path, T value) => Get(path, _ => value);

    private FileStamp Of(string path) => stamp?.Invoke(path) ?? FileStamp.Of(path, AtomicFile.Version(path));
}

/// <summary>A file's time, its size and how many times this program wrote it: another one once it changed.</summary>
public readonly record struct FileStamp(long Ticks, long Length, long Writes)
{
    /// <summary>No such file: the length is -1. One that is being replaced this very moment is there.</summary>
    /// <param name="exists">Whether a file that seems to be missing is there, where another than <see cref="AtomicFile"/> saves it.</param>
    public static FileStamp Of(string path, long writes, Func<string, bool>? exists = null)
    {
        do
        {
            if (new FileInfo(path) is { Exists: true } info) return new(info.LastWriteTimeUtc.Ticks, info.Length, writes);
        } while ((exists ?? AtomicFile.Exists)(path));
        return new(0, -1, writes);
    }
}
