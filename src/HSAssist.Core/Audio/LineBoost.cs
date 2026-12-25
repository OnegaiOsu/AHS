namespace HSAssist.Core.Audio;

/// <summary>
/// A moment louder than osu!'s loudest volume line (a track turned up above 0 dB): the export makes its sounds' files louder in
/// steps, and the line takes back what that is too much. Playback needs it for the hitnormal osu! adds by itself, which has only
/// the line (the plug-in host compiles this file too).
/// </summary>
public static class LineBoost
{
    /// <summary>The steps, in dB: a volume curve above 0 dB does not make a file per hit.</summary>
    public const double StepDb = 3;

    /// <summary>How much louder (amplitude) the files of a moment are, by its loudest sound; 1 for one that a line can carry.</summary>
    public static double Of(double loudest) =>
        loudest <= 1 ? 1 : Math.Pow(10, Math.Ceiling(20 * Math.Log10(loudest) / StepDb - 0.02) * StepDb / 20);      // 0.06 dB over a step still counts as that step

    /// <summary>What is left for the line.</summary>
    public static double Line(double loudest) => Math.Min(1, loudest / Of(loudest));
}
