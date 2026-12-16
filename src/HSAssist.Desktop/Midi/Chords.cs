namespace HSAssist.Desktop.Midi;

/// <summary>
/// The chord maker's chords: each a name and its intervals in semitones above the root, and the
/// inversions (the lowest notes moved up an octave, one per step).
/// </summary>
public static class Chords
{
    public const string Single = "Note";

    private static readonly (string Name, int[] Intervals)[] All =
    [
        (Single, [0]),
        ("Major", [0, 4, 7]),
        ("Minor", [0, 3, 7]),
        ("5 (power)", [0, 7, 12]),
        ("sus2", [0, 2, 7]),
        ("sus4", [0, 5, 7]),
        ("dim", [0, 3, 6]),
        ("aug", [0, 4, 8]),
        ("6", [0, 4, 7, 9]),
        ("m6", [0, 3, 7, 9]),
        ("7", [0, 4, 7, 10]),
        ("maj7", [0, 4, 7, 11]),
        ("m7", [0, 3, 7, 10]),
        ("m(maj7)", [0, 3, 7, 11]),
        ("m7b5", [0, 3, 6, 10]),
        ("dim7", [0, 3, 6, 9]),
        ("7sus4", [0, 5, 7, 10]),
        ("add9", [0, 4, 7, 14]),
        ("m(add9)", [0, 3, 7, 14]),
        ("9", [0, 4, 7, 10, 14]),
        ("maj9", [0, 4, 7, 11, 14]),
        ("m9", [0, 3, 7, 10, 14]),
        ("11", [0, 4, 7, 10, 14, 17]),
        ("m11", [0, 3, 7, 10, 14, 17]),
        ("13", [0, 4, 7, 10, 14, 21]),
    ];

    public static readonly string[] Names = [.. All.Select(c => c.Name)];
    public static readonly string[] Inversions = ["Root", "1st inv", "2nd inv", "3rd inv"];

    public static int Size(string name) => All.FirstOrDefault(c => c.Name == name).Intervals?.Length ?? 1;

    /// <summary>The chord's pitches on a root, inverted, kept inside 0-127 (moved down an octave when the top would not fit).</summary>
    public static List<int> Pitches(int root, string name, int inversion)
    {
        var intervals = All.FirstOrDefault(c => c.Name == name).Intervals ?? [0];
        var pitches = intervals.Select(i => root + i).ToList();
        for (int k = 0; k < Math.Min(inversion, pitches.Count - 1); k++)
        {
            pitches.Sort();
            pitches[0] += 12;
        }
        pitches.Sort();
        while (pitches[^1] > 127 && pitches[0] >= 12) pitches = pitches.Select(x => x - 12).ToList();
        return pitches.Where(x => x is >= 0 and <= 127).Distinct().ToList();
    }
}
