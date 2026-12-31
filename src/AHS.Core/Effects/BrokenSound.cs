namespace AHS.Core.Effects;

/// <summary>
/// Sound with something in it that is no number (or one far beyond any sound), as a plug-in may give that has gone wrong. One such
/// sample breaks everything after it that remembers what it heard, so the block it is in is silenced on both sides, where it is found.
/// </summary>
public static class BrokenSound
{
    /// <summary>120 dB over full scale: no sound is louder.</summary>
    private const float Most = 1e6f;
    /// <summary>How much of a whole sound goes with a broken sample.</summary>
    private const int Block = 512;

    public static bool Is(float sample) => !(Math.Abs(sample) <= Most);

    public static bool In(ReadOnlySpan<float> sound)
    {
        foreach (float x in sound) if (Is(x)) return true;
        return false;
    }

    /// <summary>Silences a block when one of its sides is broken, and says whether. Allocates nothing: it runs in the audio callback.</summary>
    public static bool Silence(Span<float> left, Span<float> right)
    {
        if (!In(left) && !In(right)) return false;
        left.Clear();
        right.Clear();
        return true;
    }

    /// <summary>A copy of a whole sound with its broken blocks silent (null: none is).</summary>
    public static float[][]? Silenced(IReadOnlyList<float[]> channels)
    {
        if (!channels.Any(c => In(c))) return null;
        float[][] copy = [.. channels.Select(c => (float[])c.Clone())];
        for (int at = 0; at < copy[0].Length; at += Block)
        {
            int n = Math.Min(Block, copy[0].Length - at);
            if (copy.Any(c => In(c.AsSpan(at, n)))) foreach (var c in copy) c.AsSpan(at, n).Clear();
        }
        return copy;
    }
}
