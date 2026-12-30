namespace HSAssist.Core.Audio;

/// <summary>
/// How loud osu! plays a hitsound: its file at the volume line in effect, in a straight line (50 % is half the amplitude), times a
/// level each kind of sound has. Measured in osu! stable, on two recordings of a test map. (The plug-in host compiles this file too.)
/// </summary>
public static class OsuVolume
{
    /// <summary>The quietest line: a hit on a lower one plays as if it were this one (a slider tick does not).</summary>
    public const double Floor = 0.08;

    /// <summary>What each kind of sound plays at on a 100 % line, next to a song at 100 %.</summary>
    public const double Normal = 0.80, Whistle = 0.85, Finish = 1, Clap = 0.85, Tick = 1;
}
