namespace HSAssist.Server;

/// <summary>
/// What the mute, solo and arm switches come to. A switch is kept by its track's key ("kick", "midi:m1",
/// "group:g1") and outlives the track, so that undoing a deletion brings the track back as it was; until then
/// a switch without its track counts for nothing.
/// </summary>
public static class TrackSwitches
{
    /// <summary>The tracks these keys stand for: a group's are its members, and a track or group that is gone has none.</summary>
    public static HashSet<string> On(IEnumerable<string> keys, IReadOnlyCollection<string> tracks, IReadOnlyList<TrackGroup> groups)
    {
        var there = new HashSet<string>(tracks, StringComparer.OrdinalIgnoreCase);
        return keys.SelectMany(k => groups.FirstOrDefault(g => g.Key.Equals(k, StringComparison.OrdinalIgnoreCase)) is { } g ? g.Members : [k])
                   .Where(there.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>What is left silent: the muted tracks, and every track not soloed while some track is.</summary>
    public static List<string> Silenced(IReadOnlyCollection<string> tracks, IReadOnlyList<TrackGroup> groups, IEnumerable<string> muted, IEnumerable<string> soloed)
    {
        var off = On(muted, tracks, groups);
        var solo = On(soloed, tracks, groups);
        return [.. tracks.Where(t => off.Contains(t) || (solo.Count > 0 && !solo.Contains(t)))];
    }

    /// <summary>
    /// The switches to forget once the tracks and groups are <paramref name="now"/>: a new track that got a deleted one's key starts
    /// with its switches off (<paramref name="undone"/>: it is the deleted one, back by undo or redo, and keeps them), and a project
    /// just opened (<paramref name="before"/> null) has no deletion left to undo.
    /// </summary>
    public static bool Forget(string key, IReadOnlySet<string>? before, IReadOnlySet<string> now, bool undone) =>
        before is null ? !now.Contains(key) : !undone && now.Contains(key) && !before.Contains(key);
}
