namespace HSAssist.Core.Audio;

/// <summary>
/// What osu!'s volume line cannot carry: a moment louder than 100 % (a track turned up above 0 dB), or quieter than the quietest
/// line. The export makes its sounds' files louder or quieter in steps, and the line has the rest. Playback needs it for a
/// hitnormal that has only the line (the plug-in host compiles this file too).
/// </summary>
public static class LineBoost
{
    /// <summary>The steps, in dB: a volume curve out there does not make a file per hit.</summary>
    public const double StepDb = 3;

    /// <summary>How much louder (over 1) or quieter (under 1) the files of a moment are, by its loudest sound (amplitude); 1 for one that a line can carry.</summary>
    public static double Of(double loudest) =>
        loudest > 1 ? Steps(20 * Math.Log10(loudest))
        : loudest is > 0 and < OsuVolume.Floor ? 1 / Steps(20 * Math.Log10(OsuVolume.Floor / loudest))
        : 1;

    private static double Steps(double db) => Math.Pow(10, Math.Ceiling(db / StepDb - 0.02) * StepDb / 20);      // 0.06 dB over a step still counts as that step

    /// <summary>What is left for the line.</summary>
    public static double Line(double loudest) => Math.Clamp(loudest / Of(loudest), OsuVolume.Floor, 1);
}
