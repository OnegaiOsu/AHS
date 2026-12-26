using System.Security.Cryptography;
using HSAssist.Plugins;

namespace HSAssist.Desktop;

/// <summary>
/// The very large pieces of the steps to undo, each once, in files beside the plug-ins' own large settings (<see cref="StateStore"/>):
/// they last as long as the app runs, and go when no step has them any more.
/// </summary>
internal static class HistoryFiles
{
    /// <summary>A piece by its content: two of the same text are equal.</summary>
    internal sealed record Kept(string Digest, long Bytes);

    private static readonly HashSet<Kept> There = [];
    private static readonly object Gate = new();

    /// <summary>There are some.</summary>
    public static bool Any { get { lock (Gate) return There.Count > 0; } }

    private static string FileOf(Kept kept) => Path.Combine(StateStore.Folder, kept.Digest + ".step");

    /// <summary>Keeps a piece. Null when the disk has no room for it.</summary>
    public static Kept? Keep(ReadOnlySpan<byte> piece)
    {
        var kept = new Kept(Convert.ToHexString(SHA256.HashData(piece)), piece.Length);
        lock (Gate)
        {
            string file = FileOf(kept);
            if (There.TryGetValue(kept, out var same) && File.Exists(file)) return same;
            try
            {
                Directory.CreateDirectory(StateStore.Folder);
                using (var to = File.Create(file)) to.Write(piece);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
            There.Add(kept);
            return kept;
        }
    }

    public static void CopyTo(Kept kept, Stream to)
    {
        using var from = File.OpenRead(FileOf(kept));
        from.CopyTo(to);
    }

    /// <summary>It is there and whole.</summary>
    public static bool Has(Kept kept) => new FileInfo(FileOf(kept)) is { Exists: true } file && file.Length == kept.Bytes;

    /// <summary>Those no step has any more go.</summary>
    public static void KeepOnly(IEnumerable<Kept> used)
    {
        lock (Gate)
        {
            var stay = used.ToHashSet();
            foreach (var old in There.Where(k => !stay.Contains(k)).ToList())
                try { File.Delete(FileOf(old)); There.Remove(old); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* another time */ }
        }
    }
}
