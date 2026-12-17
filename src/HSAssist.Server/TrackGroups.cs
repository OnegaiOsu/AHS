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

    public static List<TrackGroup> Load(ProjectSession p)
    {
        try
        {
            string path = PathOf(p);
            return File.Exists(path) ? JsonSerializer.Deserialize<List<TrackGroup>>(File.ReadAllText(path), Json) ?? [] : [];
        }
        catch (JsonException) { return []; }
    }

    public static void Save(ProjectSession p, List<TrackGroup> groups)
    {
        string path = PathOf(p), temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(groups.Where(g => g.Members.Count > 0).ToList(), Json));
        File.Move(temp, path, overwrite: true);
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

    /// <summary>A lane out of its group (an empty group goes).</summary>
    public static List<TrackGroup> Remove(List<TrackGroup> groups, string lane) =>
        groups.Select(g => g with { Members = [.. g.Members.Where(m => !string.Equals(m, lane, StringComparison.OrdinalIgnoreCase))] })
              .Where(g => g.Members.Count > 0).ToList();
}
