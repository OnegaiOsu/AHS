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
    /// Level on osu!'s volume scale, 0 to 1 (1 = the file as rendered). The loudest sound of each
    /// moment moves into the green line and the others are mixed relative to it, so a single sound
    /// at any level costs no extra file.
    /// </summary>
    public double Volume { get; init; } = 1;
}
