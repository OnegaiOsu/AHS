using System.Text.Json;

namespace HSAssist.Core.IO;

/// <summary>
/// A project's files as they are read when one may be damaged (cut off or emptied by a power cut, changed by hand). Such a file counts
/// as a missing one, and a copy of it is kept first: the next edit writes over the file itself.
/// </summary>
public static class DamagedFile
{
    private static readonly object Turn = new();

    /// <summary>What a JSON file holds; null: there is no such file. A damaged one throws a <see cref="JsonException"/>, also when it holds nothing at all.</summary>
    public static T? Parse<T>(string path, JsonSerializerOptions json) where T : class =>
        AtomicFile.Exists(path) ? JsonSerializer.Deserialize<T>(AtomicFile.ReadAllText(path), json) ?? throw new JsonException("The file holds nothing.") : null;

    /// <summary>A file through its own reader; null when there is none or it is damaged (then it is kept, see <see cref="Keep"/>).</summary>
    public static T? Read<T>(string path, Func<string, T?> parse) where T : class
    {
        try { return parse(path); }
        catch (JsonException) { Keep(path); return null; }
    }

    /// <summary>
    /// Keeps a copy of a damaged file beside it: "midi.json.damaged", and "midi.json.damaged-2" and so on for one with something else in
    /// it. A copy is never written over, and the same content is kept once. Returns the copy; null when none could be made.
    /// </summary>
    public static string? Keep(string path)
    {
        try
        {
            lock (Turn)
            {
                byte[] damaged = File.ReadAllBytes(path);
                for (int n = 1; ; n++)
                {
                    string copy = n == 1 ? $"{path}.damaged" : $"{path}.damaged-{n}";
                    if (!File.Exists(copy))
                    {
                        AtomicFile.Write(copy, temp => File.WriteAllBytes(temp, damaged));
                        return copy;
                    }
                    if (new FileInfo(copy).Length == damaged.Length && File.ReadAllBytes(copy).AsSpan().SequenceEqual(damaged)) return copy;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
}
