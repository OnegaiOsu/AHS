namespace HSAssist.Core.Audio;

/// <summary>
/// What a pan knob does to the left and right channel, the same in playback and in the export (the plug-in
/// host compiles this file too): Ableton Live's law, constant power on a sine curve. The centre is unchanged and a
/// sound turned all the way to one side is 3 dB louder there, so it stays as loud as it moves.
/// </summary>
public static class PanLaw
{
    /// <summary>The gains for a pan from -1 (left) to 1 (right).</summary>
    public static (float Left, float Right) Gains(double pan)
    {
        pan = Math.Clamp(double.IsFinite(pan) ? pan : 0, -1, 1);
        if (pan == 0) return (1, 1);
        double angle = (pan + 1) * Math.PI / 4;
        // Exactly silent at the ends: the cosine of a right angle is not quite 0 in floating point.
        return ((float)(pan >= 1 ? 0 : Math.Sqrt(2) * Math.Cos(angle)), (float)(pan <= -1 ? 0 : Math.Sqrt(2) * Math.Sin(angle)));
    }
}
