using HSAssist.Core.Audio;

namespace HSAssist.Osu;

/// <summary>An osu! sample set (the bank a hitsound file name starts with).</summary>
public enum OsuSampleSet
{
    Normal,
    Soft,
    Drum,
}

/// <summary>An osu! hitsound slot: hitnormal or one of the three additions.</summary>
public enum OsuHitsound
{
    Normal,
    Whistle,
    Finish,
    Clap,
}

public static class OsuHitsounds
{
    /// <summary>What osu! plays the slot's files at on a 100 % line (amplitude).</summary>
    public static double Level(this OsuHitsound slot) => slot switch
    {
        OsuHitsound.Whistle => OsuVolume.Whistle, OsuHitsound.Finish => OsuVolume.Finish, OsuHitsound.Clap => OsuVolume.Clap, _ => OsuVolume.Normal,
    };
}

/// <summary>
/// One sound and every time it plays: what HSAssist hands to the export. A lane becomes one layer
/// per distinct rendered file (and per distinct volume), with its times in milliseconds.
/// </summary>
/// <param name="Name">Shown in reports only.</param>
/// <param name="SampleSet">The sample set this sound plays as.</param>
/// <param name="Hitsound">The slot this sound plays as.</param>
/// <param name="SamplePath">The rendered audio file (wav, ogg, mp3; anything else is converted to WAV).</param>
/// <param name="TimesMs">Start times in milliseconds of the song (rounded to whole milliseconds on export, as osu! stores them).</param>
public sealed record OsuLayer(
    string Name,
    OsuSampleSet SampleSet,
    OsuHitsound Hitsound,
    string SamplePath,
    IReadOnlyList<double> TimesMs)
{
    /// <summary>
    /// Lower wins when several layers sound at once: the highest-priority hitnormal layer picks the
    /// moment's sample set, the highest-priority addition layer its addition set. Use lane order.
    /// </summary>
    public int Priority { get; init; } = int.MaxValue;

    /// <summary>
    /// Level as an amplitude, which is osu!'s volume scale (1 = the file as rendered, a 100 % line). The loudest sound of each
    /// moment moves into the green line and the others are mixed relative to it, so a single sound
    /// at any level up to 1 costs no extra file. Over 1 (a track turned up above 0 dB) the boost goes into the file.
    /// </summary>
    public double Volume { get; init; } = 1;

    /// <summary>The tracks whose sound it is, by key (several: the devices of a group or Main made one sound of theirs).</summary>
    public IReadOnlyList<string> Tracks { get; init; } = [];

    /// <summary>Only MIDI tracks play it: a click on which nothing else plays has no drum.</summary>
    public bool Synth { get; init; }

    /// <summary>The file it is without the tracks' length limits, when they cut it (null: they do not).</summary>
    public string? Uncut { get; init; }

    /// <summary>The highest <see cref="Volume"/> (+18 dB: a track, its group and Main all the way up).</summary>
    public const double MaxVolume = 8;
}
