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

/// <summary>The piano roll's key: a root (0 = C) and a scale whose notes are highlighted.</summary>
public static class Scales
{
    public const string None = "No key";

    private static readonly (string Name, int[] Steps)[] All =
    [
        (None, []),
        ("Major", [0, 2, 4, 5, 7, 9, 11]),
        ("Minor", [0, 2, 3, 5, 7, 8, 10]),
        ("Harmonic minor", [0, 2, 3, 5, 7, 8, 11]),
        ("Melodic minor", [0, 2, 3, 5, 7, 9, 11]),
        ("Dorian", [0, 2, 3, 5, 7, 9, 10]),
        ("Phrygian", [0, 1, 3, 5, 7, 8, 10]),
        ("Lydian", [0, 2, 4, 6, 7, 9, 11]),
        ("Mixolydian", [0, 2, 4, 5, 7, 9, 10]),
        ("Locrian", [0, 1, 3, 5, 6, 8, 10]),
        ("Major pentatonic", [0, 2, 4, 7, 9]),
        ("Minor pentatonic", [0, 3, 5, 7, 10]),
        ("Blues", [0, 3, 5, 6, 7, 10]),
    ];

    public static readonly string[] Names = [.. All.Select(s => s.Name)];
    public static readonly string[] Roots = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];

    /// <summary>Whether a pitch is in the key ("C# Minor"); every pitch is when there is no key.</summary>
    public static bool InKey(string? key, int pitch) => Of(key) is not { } k || k.Steps.Contains(((pitch - k.Root) % 12 + 12) % 12);

    public static bool IsRoot(string? key, int pitch) => Of(key) is { } k && ((pitch - k.Root) % 12 + 12) % 12 == 0;

    /// <summary>A key's root and scale steps (null: no key).</summary>
    public static (int Root, int[] Steps)? Of(string? key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        int space = key.IndexOf(' ');
        if (space < 0) return null;
        int root = Array.IndexOf(Roots, key[..space]);
        var scale = All.FirstOrDefault(s => s.Name == key[(space + 1)..]);
        return root < 0 || scale.Steps is not { Length: > 0 } ? null : (root, scale.Steps);
    }
}
