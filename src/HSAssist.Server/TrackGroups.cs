using System.Text.Json;

namespace HSAssist.Server;

/// <summary>
/// A group of tracks (as Live's group tracks): sample lanes or MIDI tracks under one head that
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

    private static List<TrackGroup> Read(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<List<TrackGroup>>(HSAssist.Core.IO.AtomicFile.ReadAllText(path), Json) ?? [] : [];
        }
        catch (JsonException) { return []; }
    }

    public static void Save(ProjectSession p, List<TrackGroup> groups)
    {
        HSAssist.Core.IO.AtomicFile.WriteAllText(PathOf(p), JsonSerializer.Serialize(groups.Where(g => g.Members.Count > 0).ToList(), Json));
        // The devices of a group that is gone go with it (a later group of the same id starts empty).
        lock (ChainEndpoints.Gate)
        {
            var chains = ChainEndpoints.Load(p);
            var gone = chains.Lanes.Keys.Where(k => k.StartsWith("group:", StringComparison.Ordinal) && !groups.Any(g => g.Members.Count > 0 && g.Key == k)).ToList();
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
    /// A drag in the track list: <paramref name="subject"/> (a lane, or a group's key) moves to place
    /// <paramref name="index"/> among the other units of the list. A group moves whole, its tracks
    /// together and in their order; a lane outside any group lands between units, never inside a group;
    /// a lane of a group moves among its group's tracks only (use the lane's menu to change its group).
    /// </summary>
    public static List<string> Move(IReadOnlyList<string> order, IReadOnlyList<TrackGroup> groups, string subject, int index)
    {
        var units = Units(order, groups);
        var own = Of(groups, subject);
        if (own is not null && units.FirstOrDefault(u => u.Key == own.Key) is var unit && unit.Lanes is { Count: > 1 } && subject != own.Key)
        {
            var rest = unit.Lanes.Where(l => !string.Equals(l, subject, StringComparison.OrdinalIgnoreCase)).ToList();
            rest.Insert(Math.Clamp(index, 0, rest.Count), unit.Lanes.First(l => string.Equals(l, subject, StringComparison.OrdinalIgnoreCase)));
            return units.SelectMany(u => u.Key == own.Key ? rest : u.Lanes).ToList();
        }
        int at = units.FindIndex(u => string.Equals(u.Key, own is not null && subject != own.Key ? own.Key : subject, StringComparison.OrdinalIgnoreCase));
        if (at < 0) return [.. order];
        var moving = units[at];
        units.RemoveAt(at);
        units.Insert(Math.Clamp(index, 0, units.Count), moving);
        return units.SelectMany(u => u.Lanes).ToList();
    }

    /// <summary>The groups without members that are no longer tracks (a track was deleted); a group left empty goes.</summary>
    public static List<TrackGroup> Without(IEnumerable<TrackGroup> groups, IReadOnlySet<string> existing) =>
        groups.Select(g => g with { Members = [.. g.Members.Where(existing.Contains)] }).Where(g => g.Members.Count > 0).ToList();

    /// <summary>A lane out of its group (an empty group goes).</summary>
    public static List<TrackGroup> Remove(List<TrackGroup> groups, string lane) =>
        groups.Select(g => g with { Members = [.. g.Members.Where(m => !string.Equals(m, lane, StringComparison.OrdinalIgnoreCase))] })
              .Where(g => g.Members.Count > 0).ToList();
}
