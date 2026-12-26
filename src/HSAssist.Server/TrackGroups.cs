using System.Text.Json;

namespace HSAssist.Server;

/// <summary>
/// A group of tracks (as Live's group tracks): sample lanes and MIDI tracks under one head that
/// folds them, mutes or solos them together, and sets their volume together (its level key is
/// <c>group:id</c>, its mute and solo keys too).
/// </summary>
public sealed record TrackGroup(string Id, string Name, List<string> Members, bool Folded = false)
{
    public string Key => $"group:{Id}";
}

/// <summary>groups.json in the project folder.</summary>
public static class TrackGroups
{
    public const string FileName = "groups.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static string PathOf(ProjectSession p) => Path.Combine(p.OutDir, FileName);

    private static readonly HSAssist.Core.IO.FileCache<IReadOnlyList<TrackGroup>> Files = new(Read);

    public static List<TrackGroup> Load(ProjectSession p) => [.. Files.Get(PathOf(p))];

    private static List<TrackGroup> Read(string path) => HSAssist.Core.IO.DamagedFile.Read(path, Parse) ?? [];

    /// <summary>The file's groups, null without one; a damaged file throws a <see cref="JsonException"/>.</summary>
    internal static List<TrackGroup>? Parse(string path) => HSAssist.Core.IO.DamagedFile.Parse<List<TrackGroup>>(path, Json);

    public static void Save(ProjectSession p, List<TrackGroup> groups)
    {
        var before = Load(p);
        HSAssist.Core.IO.AtomicFile.WriteAllText(PathOf(p), JsonSerializer.Serialize(groups.Where(g => g.Members.Count > 0).ToList(), Json));
        // The devices of a group that is gone go with it (a later group of the same id starts empty). Not those of groups that only
        // their damaged file knows: made again, they have them back.
        lock (ChainEndpoints.Gate)
        {
            var chains = ChainEndpoints.Load(p);
            var gone = before.Select(g => g.Key).Where(k => chains.Lanes.ContainsKey(k) && !groups.Any(g => g.Members.Count > 0 && g.Key == k)).ToList();
            if (gone.Count == 0) return;
            foreach (string k in gone) chains.Lanes.Remove(k);
            chains.Save(ChainEndpoints.PathOf(p));
        }
    }

    /// <summary>The group a lane ("kick", "midi:m1") is in, or null.</summary>
    public static TrackGroup? Of(IEnumerable<TrackGroup> groups, string lane) =>
        groups.FirstOrDefault(g => g.Members.Contains(lane, StringComparer.OrdinalIgnoreCase));

    /// <summary>A lane into a group (out of any other): a new group when <paramref name="groupId"/> is null.</summary>
    public static List<TrackGroup> Add(List<TrackGroup> groups, string lane, string? groupId, string? name = null)
    {
        var rest = groups.Select(g => g with { Members = [.. g.Members.Where(m => !string.Equals(m, lane, StringComparison.OrdinalIgnoreCase))] }).ToList();
        if (groupId is null)
        {
            int n = 1;
            while (rest.Any(g => g.Id == $"g{n}")) n++;
            rest.Add(new TrackGroup($"g{n}", name ?? $"Group {n}", [lane]));
            return rest.Where(g => g.Members.Count > 0).ToList();
        }
        return rest.Select(g => g.Id == groupId ? g with { Members = [.. g.Members, lane] } : g).Where(g => g.Members.Count > 0).ToList();
    }

    /// <summary>
    /// The order's units from the top: a lane outside every group is one, a group (its members of this
    /// order, gathered at its first member) is one.
    /// </summary>
    public static List<(string Key, List<string> Lanes)> Units(IReadOnlyList<string> order, IReadOnlyList<TrackGroup> groups)
    {
        var units = new List<(string, List<string>)>();
        foreach (string lane in order)
        {
            var group = Of(groups, lane);
            if (group is null) { units.Add((lane, [lane])); continue; }
            if (units.FirstOrDefault(u => u.Item1 == group.Key) is { Item2: { } members } known) { members.Add(lane); continue; }
            units.Add((group.Key, [lane]));
        }
        return units;
    }

    /// <summary>
    /// A drag in the track list: <paramref name="subjects"/> (lanes, or groups' keys) move together, in their order, to place
    /// <paramref name="index"/> among the units that stay. A group moves whole, its tracks
    /// together and in their order; a lane outside any group lands between units, never inside a group;
    /// lanes of one group move among its tracks only (use the lane's menu to change its group).
    /// </summary>
    public static List<string> Move(IReadOnlyList<string> order, IReadOnlyList<TrackGroup> groups, IReadOnlyCollection<string> subjects, int index)
    {
        var units = Units(order, groups);
        var (inside, keys) = Moving(order, groups, subjects);
        if (inside is not null)
        {
            var lanes = units.First(u => u.Key == inside.Key).Lanes;
            var rest = lanes.Where(l => !keys.Contains(l)).ToList();
            rest.InsertRange(Math.Clamp(index, 0, rest.Count), lanes.Where(keys.Contains));
            return units.SelectMany(u => u.Key == inside.Key ? rest : u.Lanes).ToList();
        }
        var staying = units.Where(u => !keys.Contains(u.Key)).ToList();
        staying.InsertRange(Math.Clamp(index, 0, staying.Count), units.Where(u => keys.Contains(u.Key)));
        return staying.SelectMany(u => u.Lanes).ToList();
    }

    /// <summary>
    /// What moves when these are dragged: some tracks of one group (then the group, and the tracks), or whole units (null, and their
    /// keys: a track of a group stands for its group when it is dragged with others, or is all the group has).
    /// </summary>
    public static (TrackGroup? Inside, HashSet<string> Keys) Moving(IReadOnlyList<string> order, IReadOnlyList<TrackGroup> groups, IReadOnlyCollection<string> subjects)
    {
        var picked = new HashSet<string>(subjects, StringComparer.OrdinalIgnoreCase);
        var own = picked.Select(s => Of(groups, s)).Distinct().ToList();
        if (own is [{ } one] && order.Any(l => !picked.Contains(l) && one.Members.Contains(l, StringComparer.OrdinalIgnoreCase))) return (one, picked);
        return (null, new HashSet<string>(picked.Select(s => Of(groups, s)?.Key ?? s), StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// These tracks in one group (Ctrl+G): a new one, or, when all of an existing group's tracks are among them, that group with its
    /// devices and the others added. Its place is the first track's. Null, with why, when it cannot be done.
    /// </summary>
    /// <param name="groups">The groups now.</param>
    /// <param name="order">The tracks from the top.</param>
    /// <param name="picked">Tracks, and groups by their key (they stand for their tracks).</param>
    /// <param name="hasDevices">Whether a group (its key) has devices of its own.</param>
    public static (List<TrackGroup> Groups, List<string> Order, TrackGroup Group)? Together(List<TrackGroup> groups, IReadOnlyList<string> order, IReadOnlyCollection<string> picked,
                                                                                             Func<string, bool> hasDevices, out string? why)
    {
        var tracks = new HashSet<string>(picked.SelectMany(k => groups.FirstOrDefault(g => g.Key == k)?.Members ?? [k]), StringComparer.OrdinalIgnoreCase);
        var members = order.Where(tracks.Contains).ToList();
        var whole = groups.Where(g => g.Members.All(tracks.Contains)).ToList();
        var withDevices = whole.Where(g => hasDevices(g.Key)).ToList();
        why = members.Count == 0 ? "Select tracks first (Ctrl+click or Shift+click their heads)."
            : withDevices.Count > 1 ? $"{withDevices[0].Name} and {withDevices[1].Name} both have devices: groups do not nest, so ungroup one of them first."
            : whole.Count == 1 && whole[0].Members.Count == members.Count ? $"These are {whole[0].Name} already."
            : null;
        if (why is not null) return null;
        var kept = withDevices.FirstOrDefault() ?? whole.FirstOrDefault();
        int n = 1;
        while (groups.Any(g => g.Id == $"g{n}")) n++;
        var group = kept is not null ? kept with { Members = members, Folded = false } : new TrackGroup($"g{n}", $"Group {n}", members);
        var next = groups.Where(g => g.Id != group.Id).Select(g => g with { Members = [.. g.Members.Where(m => !tracks.Contains(m))] })
                         .Where(g => g.Members.Count > 0).Append(group).ToList();
        int at = order.TakeWhile(l => !tracks.Contains(l)).Count();
        List<string> arranged = [.. order.Take(at), .. members, .. order.Skip(at).Where(l => !tracks.Contains(l))];
        return (next, [.. Units(arranged, next).SelectMany(u => u.Lanes)], group);
    }

    public static List<string> Move(IReadOnlyList<string> order, IReadOnlyList<TrackGroup> groups, string subject, int index) => Move(order, groups, [subject], index);

    /// <summary>
    /// As a project opens, before there is anything to undo: tracks that an earlier version deleted leave their groups, and a group with none
    /// left goes. Not in a project with a damaged file: which tracks it has is not known then.
    /// </summary>
    public static void Tidy(ProjectSession p)
    {
        if (p.Damaged is { Count: > 0 }) return;
        var groups = Load(p);
        var tracks = p.Instruments.Concat(MidiTracks.Read(p).Tracks.Select(t => t.Lane)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (groups.Any(g => g.Members.Any(m => !tracks.Contains(m)))) Save(p, Without(groups, tracks));
    }

    /// <summary>The groups without members that are no longer tracks (a track was deleted); a group left empty goes.</summary>
    public static List<TrackGroup> Without(IEnumerable<TrackGroup> groups, IReadOnlySet<string> existing) =>
        groups.Select(g => g with { Members = [.. g.Members.Where(existing.Contains)] }).Where(g => g.Members.Count > 0).ToList();

    /// <summary>A lane out of its group (an empty group goes).</summary>
    public static List<TrackGroup> Remove(List<TrackGroup> groups, string lane) =>
        groups.Select(g => g with { Members = [.. g.Members.Where(m => !string.Equals(m, lane, StringComparison.OrdinalIgnoreCase))] })
              .Where(g => g.Members.Count > 0).ToList();
}
