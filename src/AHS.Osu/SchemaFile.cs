using System.Globalization;
using System.Text.Json;
using HSAssist.Core.IO;
using Mapping_Tools.Core.HitsoundStuff;

namespace HSAssist.Osu;

/// <summary>
/// Saves and loads the sample schema (file name to the sounds mixed into it), so a later export
/// keeps the same custom index for the same mix. Only the fields HSAssist sets are stored.
/// </summary>
internal static class SchemaFile
{
    /// <param name="Level">How loud it is in the file (amplitude).</param>
    /// <param name="Volume">The same as it was kept up to 0.2.0, on Mapping Tools' curve.</param>
    private sealed record Source(string Path, double? Level = null, double? Volume = null)
    {
        public double Amplitude => Level ?? StandardExport.Kept(Volume is { } v ? 0.995 * Math.Pow(Math.Max(0, v), 1.5) + 0.005 : 1);
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        IgnoreReadOnlyProperties = true,
    };

    public static void Write(string path, SampleSchema schema)
    {
        var data = schema.OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .ToDictionary(entry => entry.Key, entry => entry.Value.Select(s => new Source(s.Path, s.Volume)).ToList());
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(data, Json));
    }

    /// <summary>The custom index a schema entry belongs to: the number its file name ends with, 1 without one.</summary>
    public static int IndexOf(string key)
    {
        int digits = key.Length;
        while (digits > 0 && char.IsAsciiDigit(key[digits - 1])) digits--;
        return int.TryParse(key.AsSpan(digits), CultureInfo.InvariantCulture, out int index) ? index : 1;
    }

    /// <summary>An entry that only says an index has no hitnormal file (<see cref="StandardExport.SkinHitnormal"/>).</summary>
    public static bool IsSkin(IEnumerable<SampleGeneratingArgs> sources) => sources.All(s => s.Path == StandardExport.SkinHitnormal);

    /// <summary>The saved entries. One whose name is not a plain file name is left out: files are written by these names.</summary>
    /// <param name="path">The saved schema.</param>
    /// <param name="keep">Only the entries of these indices are read (null: all of them).</param>
    public static SampleSchema Read(string path, IReadOnlySet<int>? keep = null)
    {
        var data = JsonSerializer.Deserialize<Dictionary<string, List<Source>>>(File.ReadAllText(path), Json)
                   ?? throw new InvalidDataException($"Empty sample schema: {path}");
        var schema = new SampleSchema();
        string folder = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!;
        foreach ((string key, var sources) in data.Where(entry => MapsetName.IsPlain(entry.Key) && (keep is null || keep.Contains(IndexOf(entry.Key)))))
            schema[key] = sources.Select(s => new SampleGeneratingArgs(s.Path == StandardExport.SkinHitnormal ? s.Path : PathRule.Look(s.Path, folder)) { Volume = s.Amplitude }).ToList();
        return schema;
    }
}
