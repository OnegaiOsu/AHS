namespace HSAssist.Core.Beats;

/// <summary>
/// What a grid step is called: its part of a beat, as osu!'s editor has it. 1/1 is a beat, 1/4 four to
/// the beat, 1/3 three. A step of more than a beat is counted in beats, or in bars when it fills them.
/// </summary>
public static class GridNames
{
    /// <summary>A grid with this many steps in a beat.</summary>
    public static string PerBeat(int steps) => $"1/{Math.Max(1, steps)}";

    /// <summary>A step this many whole beats long.</summary>
    public static string Beats(int beats, int beatsPerBar) =>
        beats <= 1 ? PerBeat(1)
        : beatsPerBar > 0 && beats % beatsPerBar == 0 ? beats == beatsPerBar ? "1 bar" : $"{beats / beatsPerBar} bars"
        : $"{beats} beats";

    /// <summary>The steps in a beat once triplets are on: three where there were two (a whole beat stays one).</summary>
    public static int Steps(int division, bool triplets) => triplets ? Math.Max(1, division * 3 / 2) : division;
}
