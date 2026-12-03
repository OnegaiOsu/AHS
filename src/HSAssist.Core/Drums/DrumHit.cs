namespace HSAssist.Core.Drums;

/// <summary>The drum lanes of the editor, in display order.</summary>
public enum DrumLane
{
    Kick,
    Snare,
    Clap,
    ClosedHat,
    OpenHat,
    LowTom,
    MidTom,
    HighTom,
    Crash,
    Ride,
}

public static class DrumLanes
{
    /// <summary>General MIDI percussion note for each lane (what Ableton and most drum racks expect).</summary>
    public static int GeneralMidiNote(this DrumLane lane) => lane switch
    {
        DrumLane.Kick => 36,
        DrumLane.Snare => 38,
        DrumLane.Clap => 39,
        DrumLane.ClosedHat => 42,
        DrumLane.OpenHat => 46,
        DrumLane.LowTom => 45,
        DrumLane.MidTom => 47,
        DrumLane.HighTom => 50,
        DrumLane.Crash => 49,
        DrumLane.Ride => 51,
        _ => throw new ArgumentOutOfRangeException(nameof(lane)),
    };
}

/// <summary>
/// One transcribed drum hit. <see cref="Time"/> is where the hit was heard; the grid-snapped
/// time is kept separately so quantising never loses the original timing.
/// </summary>
/// <param name="Velocity">Loudness on a 0 to 1 scale, relative to the lane's loud hits.</param>
/// <param name="Confidence">0 to 1: how clearly the hit stood out from the stem's background.</param>
public sealed record DrumHit(DrumLane Lane, double Time, double Velocity, double Confidence)
{
    /// <summary>Time after snapping to the beat grid, or null if the hit was left unsnapped.</summary>
    public double? SnappedTime { get; init; }

    /// <summary>Set when a later check thinks the hit may be wrong (shown first for review).</summary>
    public string? Flag { get; init; }

    /// <summary>The sample that plays this hit, when one was chosen for it alone (a sound group's sample).</summary>
    public string? Sample { get; init; }

    /// <summary>
    /// The hit is written to MIDI but plays no sample: the second lane of a sound group named for two
    /// drums at once, whose one sample already sounds both.
    /// </summary>
    public bool Silent { get; init; }

    /// <summary>
    /// The user stands behind this hit: they placed it, confirmed a detected one, or named its sound
    /// group. Autofill learns only from confirmed hits; detected ones are suggestions.
    /// </summary>
    public bool Confirmed { get; init; }

    /// <summary>The project lane this hit belongs to (kick, or a second kick lane "kick-2"); null outside the editor.</summary>
    public string? Instrument { get; init; }

    /// <summary>The MIDI note to write, when the lane has its own (else the drum lane's General MIDI note).</summary>
    public int? Note { get; init; }

    public double OutputTime => SnappedTime ?? Time;
}
