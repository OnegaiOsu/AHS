using HSAssist.Core.Beats;

namespace HSAssist.Server;

/// <summary>What a view shows by itself: which clip, and how high the tracks are when they are to fit.</summary>
public static class ViewChoices
{
    /// <summary>
    /// The clip the clip view shows for a MIDI track: the selected one, else the one it shows already (it does not change
    /// under the hands while the song plays), else the one at the playhead, else the first. Null: the track has none.
    /// </summary>
    public static MidiClip? ClipToShow(MidiTrack track, string? selected, string? shown, double playhead)
    {
        var clips = track.Clips ?? [];
        return clips.FirstOrDefault(c => c.Id == selected) ?? clips.FirstOrDefault(c => c.Id == shown)
            ?? clips.LastOrDefault(c => playhead >= c.Start && playhead < c.Start + c.Length) ?? clips.MinBy(c => c.Start);
    }

    /// <summary>A time as the transport counts it: bar, beat and sixteenth, from 1.</summary>
    public static string BarText(BeatGrid grid, double seconds)
    {
        double beat = Math.Max(0, grid.BeatPosition(Math.Max(0, seconds))) + 1e-6;
        return $"{(int)(beat / grid.BeatsPerBar) + 1}.{(int)(beat % grid.BeatsPerBar) + 1}.{(int)((beat - Math.Floor(beat)) * 4) + 1}";
    }

    /// <summary>
    /// The greatest height for each track with which they all fit in <paramref name="room"/>, in whole pixels.
    /// <paramref name="total"/> says how high everything is at a height. Null: not even at <paramref name="min"/>.
    /// </summary>
    public static double? TrackHeight(double room, double min, double max, Func<double, double> total)
    {
        for (double h = max; h >= min; h--) if (total(h) <= room) return h;
        return null;
    }
}
