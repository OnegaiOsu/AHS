using Mapping_Tools.Core.BeatmapHelper.Serialization;

namespace HSAssist.Osu;

/// <summary>A line that only one side of a round trip has, with the section it sits in.</summary>
public sealed record RoundTripLine(string Section, string Text);

/// <summary>The result of decoding a .osu file with Mapping Tools and encoding it again.</summary>
/// <param name="Path">The file checked.</param>
/// <param name="Lines">Non-empty lines in the original.</param>
/// <param name="Removed">Original lines the re-encoded file does not have.</param>
/// <param name="Added">Re-encoded lines the original does not have.</param>
/// <param name="Error">Set when the file could not be decoded or encoded.</param>
public sealed record RoundTripResult(
    string Path,
    int Lines,
    IReadOnlyList<RoundTripLine> Removed,
    IReadOnlyList<RoundTripLine> Added,
    string? Error)
{
    public bool Identical => Error is null && Removed.Count == 0 && Added.Count == 0;
}

/// <summary>
/// Read-only check that Mapping Tools' beatmap codec writes a map back as it read it, before
/// HSAssist is allowed to write into any mapset. Lines are compared per section as multisets, so
/// a changed line shows as one removed and one added and blank lines and order are ignored.
/// </summary>
public static class OsuRoundTrip
{
    public static RoundTripResult Check(string path)
    {
        string original;
        string encoded;
        try
        {
            original = File.ReadAllText(path);
            encoded = new BeatmapEncoder().Encode(new BeatmapDecoder().Decode(original));
        }
        catch (Exception ex)
        {
            return new RoundTripResult(path, 0, [], [], $"{ex.GetType().Name}: {ex.Message}");
        }

        var before = Sectioned(original);
        var after = Sectioned(encoded);
        var removed = new List<RoundTripLine>();
        var added = new List<RoundTripLine>();
        foreach (var line in Subtract(before, after)) removed.Add(line);
        foreach (var line in Subtract(after, before)) added.Add(line);
        return new RoundTripResult(path, before.Count, removed, added, null);
    }

    private static List<RoundTripLine> Sectioned(string text)
    {
        var lines = new List<RoundTripLine>();
        string section = "(header)";
        foreach (string raw in text.Split(["\r\n", "\n", "\r"], StringSplitOptions.None))
        {
            // A UTF-8 byte order mark and trailing spaces are not content.
            string line = raw.TrimStart('﻿').TrimEnd();
            if (line.Length == 0) continue;
            if (line.StartsWith('[') && line.EndsWith(']')) section = line;
            lines.Add(new RoundTripLine(section, line));
        }
        return lines;
    }

    private static IEnumerable<RoundTripLine> Subtract(List<RoundTripLine> from, List<RoundTripLine> other)
    {
        var counts = new Dictionary<RoundTripLine, int>();
        foreach (var line in other)
            counts[line] = counts.GetValueOrDefault(line) + 1;
        foreach (var line in from)
        {
            if (counts.TryGetValue(line, out int n) && n > 0)
                counts[line] = n - 1;
            else
                yield return line;
        }
    }
}
