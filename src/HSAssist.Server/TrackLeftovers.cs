namespace HSAssist.Server;

/// <summary>
/// A deleted track's devices, automation, level, hits and samples stay saved under its key, so that undo brings it back whole.
/// A new track must not get such a key: it would start with the deleted one's instrument, level and automation.
/// </summary>
public static class TrackLeftovers
{
    /// <summary>Every key ("kick-2", "midi:m1") the project has something saved under, whether its track is there or not.</summary>
    public static HashSet<string> Keys(ProjectSession p)
    {
        var automation = AutomationEndpoints.Read(p);
        var keys = new HashSet<string>(ChainEndpoints.Read(p).Lanes.Keys, StringComparer.OrdinalIgnoreCase);
        keys.UnionWith(automation.Lanes.Keys);
        keys.UnionWith(automation.Devices.Keys);
        keys.UnionWith(automation.Pans.Keys);
        keys.UnionWith(automation.Overridden.Select(k => k.Split('/')[0]));
        keys.UnionWith(p.Refine.Levels?.Keys ?? Enumerable.Empty<string>());
        keys.UnionWith(p.Refine.Corrections.Keys);
        keys.UnionWith(p.Refine.LaneSamples.Keys);
        keys.UnionWith(p.Refine.AutoSamples.Keys);
        keys.UnionWith(ClipEndpoints.Load(p).Keys);
        var export = OsuEndpoints.SettingsOf(p);
        keys.UnionWith(export.Slots.Keys);
        keys.UnionWith(export.Limits.Keys);
        // A frozen track's audio is a file by its id; undo can bring back a track that plays it.
        string frozen = Path.GetDirectoryName(MidiTracks.FrozenPath(p, "m1"))!;
        if (Directory.Exists(frozen)) keys.UnionWith(Directory.EnumerateFiles(frozen, "*.wav").Select(f => $"midi:{Path.GetFileName(f).Split('.')[0]}"));
        return keys;
    }

    /// <summary>The id of a new MIDI track: the first of m1, m2, ... that no track has and nothing is saved under.</summary>
    public static string NewMidiId(ProjectSession p, IReadOnlyCollection<MidiTrack> tracks)
    {
        var left = Keys(p);
        int n = 1;
        while (tracks.Any(t => t.Id == $"m{n}") || left.Contains($"midi:m{n}")) n++;
        return $"m{n}";
    }
}
