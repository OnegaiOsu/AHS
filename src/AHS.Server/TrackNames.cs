using HSAssist.Core.Refinement;
using HSAssist.Server.Playback;

namespace HSAssist.Server;

/// <summary>What tracks are called wherever the app names one: the user's name, else its sound's. Never an id ("kick-2", "midi:m1", "kit_hh").</summary>
public static class TrackNames
{
    /// <summary>The sounds a lane can be made of, in the order the new-lane window shows them.</summary>
    public static readonly IReadOnlyList<(string Type, string Label)> Types =
        [("kick", "Kick"), ("snare", "Snare"), ("clap", "Clap"), ("hat", "Closed hat"), ("openhat", "Open hat"), ("tom", "Toms"), ("crash", "Crash"), ("ride", "Ride")];

    /// <summary>A lane without a name of its own, by its id: its sound, and its number from the second on (kick-2: "Kick 2").</summary>
    public static string OfId(string id)
    {
        int dash = id.LastIndexOf('-');
        bool numbered = dash > 0 && int.TryParse(id.AsSpan(dash + 1), out _);
        string type = numbered ? id[..dash] : id;
        string label = Types.FirstOrDefault(t => t.Type.Equals(type, StringComparison.OrdinalIgnoreCase)).Label ?? Capital(type);
        return numbered ? $"{label} {id[(dash + 1)..]}" : label;
    }

    public static string Of(InstrumentEntry lane) => string.IsNullOrWhiteSpace(lane.Name) ? OfId(lane.Id) : lane.Name;

    /// <summary>A stem ("drums", "kit_hh"): what it holds.</summary>
    public static string OfStem(string stem) => stem switch
    {
        "drums" => "Drum stem",
        "kit_hh" => "Hi-hat stem",
        _ => $"{Capital(stem.StartsWith("kit_", StringComparison.Ordinal) ? stem[4..] : stem)} stem",
    };

    /// <summary>Any track by its key: a lane, a MIDI track, a group, Main, the song or a stem.</summary>
    public static string Of(ProjectSession p, string key)
    {
        if (key.Equals(MainTrack.Id, StringComparison.OrdinalIgnoreCase)) return "Main";
        if (key == "song") return "Song";
        if (key.StartsWith("stem:", StringComparison.Ordinal)) return OfStem(key[5..]);
        if (key.StartsWith("group:", StringComparison.Ordinal)) return TrackGroups.Load(p).FirstOrDefault(g => g.Key == key)?.Name ?? "Group";
        if (key.StartsWith("midi:", StringComparison.Ordinal)) return MidiTracks.Read(p).Tracks.FirstOrDefault(t => t.Lane == key)?.Name ?? "MIDI track";
        return p.Lanes.FirstOrDefault(l => l.Id.Equals(key, StringComparison.OrdinalIgnoreCase)) is { } lane ? Of(lane) : OfId(key);
    }

    private static string Capital(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
