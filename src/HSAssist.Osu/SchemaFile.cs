using System.Text.Json;
using Mapping_Tools.Core.HitsoundStuff;

namespace HSAssist.Osu;

/// <summary>
/// Saves and loads the sample schema (file name to the sounds mixed into it), so a later export
/// keeps the same custom index for the same mix. Only the fields HSAssist sets are stored.
/// </summary>
internal static class SchemaFile
{
    private sealed record Source(string Path, double Volume);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static void Write(string path, SampleSchema schema)
    {
        var data = schema.OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .ToDictionary(entry => entry.Key, entry => entry.Value.Select(s => new Source(s.Path, s.Volume)).ToList());
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
        File.WriteAllText(path, JsonSerializer.Serialize(data, Json));
    }

    public static SampleSchema Read(string path)
    {
        var data = JsonSerializer.Deserialize<Dictionary<string, List<Source>>>(File.ReadAllText(path), Json)
                   ?? throw new InvalidDataException($"Empty sample schema: {path}");
        var schema = new SampleSchema();
        foreach ((string key, var sources) in data)
            schema[key] = sources.Select(s => new SampleGeneratingArgs(s.Path) { Volume = s.Volume }).ToList();
        return schema;
    }
}
