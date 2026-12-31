namespace AHS.Core.Audio;

/// <summary>
/// The fade in of a sound whose start is cut away, the same in playback and in the export: cut in the middle of a wave it would begin
/// with a click.
/// </summary>
public static class CutFade
{
    /// <summary>
    /// How many frames it takes for the part from <paramref name="from"/> to <paramref name="to"/>: half a millisecond. Where the sound is
    /// still quiet at the cut, no longer than to its attack, which stays as it is.
    /// </summary>
    public static int In(float[][] channels, int from, int to, int rate)
    {
        float peak = 0, first = 0;
        foreach (var data in channels)
        {
            int end = Math.Min(to, data.Length);
            for (int i = from; i < end; i++) peak = Math.Max(peak, Math.Abs(data[i]));
            if (from < end) first = Math.Max(first, Math.Abs(data[from]));
        }
        int longest = Math.Max(1, Math.Min(rate / 2000, to - from));
        if (first >= peak / 10) return longest;
        for (int i = 1; i < longest; i++)
            foreach (var data in channels)
                if (from + i < data.Length && Math.Abs(data[from + i]) >= peak / 2) return i;
        return longest;
    }
}
