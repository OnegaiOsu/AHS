namespace HSAssist.Core.Drums;

/// <summary>
/// The lane types a project's lanes are made of (kick, snare, clap, hat, openhat, crash, ride, tom)
/// and how they map to the MIDI drum lanes. Used for naming in export, playback and automation.
/// </summary>
public static class LaneTypes
{
    private static readonly Dictionary<string, DrumLane[]> Covers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["kick"] = [DrumLane.Kick],
        ["snare"] = [DrumLane.Snare],
        ["clap"] = [DrumLane.Clap, DrumLane.Snare],
        ["hat"] = [DrumLane.ClosedHat, DrumLane.OpenHat],
        ["openhat"] = [DrumLane.OpenHat],
        ["crash"] = [DrumLane.Crash],
        ["ride"] = [DrumLane.Ride],
        ["tom"] = [DrumLane.MidTom, DrumLane.LowTom, DrumLane.HighTom],
    };

    public static IReadOnlyCollection<string> LaneNames => Covers.Keys;

    /// <summary>The drum lanes a lane type covers (e.g. "hat" covers closed and open hats).</summary>
    public static IReadOnlyList<DrumLane> DrumLanesOf(string lane) =>
        Covers.TryGetValue(lane, out var lanes) ? lanes : throw new ArgumentException($"Unknown lane '{lane}'.");

    /// <summary>The lane type a drum lane belongs to when nothing more specific is set.</summary>
    public static string SampleLaneOf(DrumLane lane) => lane switch
    {
        DrumLane.Kick => "kick",
        DrumLane.Snare => "snare",
        DrumLane.Clap => "clap",
        DrumLane.ClosedHat => "hat",
        DrumLane.OpenHat => "openhat",
        DrumLane.Crash => "crash",
        DrumLane.Ride => "ride",
        _ => "tom",
    };
}
