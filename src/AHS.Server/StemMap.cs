namespace HSAssist.Server;

/// <summary>Which of a song's stems each lane is heard in.</summary>
public static class StemMap
{
    /// <summary>The kit stem a lane type is heard in (perc and other types: the whole drum stem); null when the song has none for it.</summary>
    public static string? StemOf(ProjectSession p, string laneType)
    {
        string[] wanted = laneType switch
        {
            "kick" => ["kick"],
            "snare" or "clap" => ["snare"],
            "hat" or "openhat" => ["hh", "hihat", "hat"],
            "tom" => ["toms", "tom"],
            "ride" => ["ride", "cymbals"],
            "crash" => ["crash", "cymbals"],
            _ => [],
        };
        return wanted.FirstOrDefault(w => p.Kit.Names.Contains(w, StringComparer.OrdinalIgnoreCase)) ?? (wanted.Length == 0 ? "drums" : null);
    }

    /// <summary>The name of the audio behind the sample lane of this type in the waveform overlay.</summary>
    public const string Song = "song", WithoutDrums = "nodrums", Drums = "drums";

    /// <summary>
    /// The audio a lane's waveform overlay is drawn from: its own kit stem (kick lane: the kick stem; snare and
    /// clap: snare; hats: hh; toms; ride; crash), else the whole drum stem (perc and other lanes, or a song
    /// that has no stem for the type), else the song itself when it was imported without stems.
    /// </summary>
    public static string OverlayOfLane(ProjectSession p, string laneType)
    {
        if (!p.Kit.Names.Any()) return Song;
        return StemOf(p, laneType) switch
        {
            null or "drums" => Drums,
            { } stem => "kit_" + stem,
        };
    }

    /// <summary>A MIDI track's overlay: the song without its drums (the song itself when it has no stems).</summary>
    public static string OverlayOfMidiTrack(ProjectSession p) => p.Kit.Names.Any() ? WithoutDrums : Song;
}
