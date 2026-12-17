using System.Text.Json;
using System.Text.Json.Serialization;

namespace HSAssist.Core.Packs;

/// <summary>One file of a pack: where it goes (relative to the pack kind's folder), how big, its SHA-256, and mirrors in order.</summary>
public sealed record PackFile(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("urls")] IReadOnlyList<string> Urls);

/// <summary>
/// A downloadable component: the kit-split models, the GPU libraries.
/// <c>Disabled</c> says why a pack cannot be downloaded yet (no cleared source for its files); it is shown instead of a button.
/// </summary>
public sealed record PackInfo(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("files")] IReadOnlyList<PackFile> Files,
    [property: JsonPropertyName("disabled")] string? Disabled = null)
{
    public const string Models = "models";
    public const string Gpu = "gpu";

    public long TotalBytes => Files.Sum(f => f.Size);
}

/// <summary>The packs.json shipped with the app.</summary>
public sealed record PackManifest(
    [property: JsonPropertyName("version")] int Version,
    [property: JsonPropertyName("packs")] IReadOnlyList<PackInfo> Packs)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public const string FileName = "packs.json";

    public static PackManifest Parse(string json) =>
        JsonSerializer.Deserialize<PackManifest>(json, Options) ?? throw new InvalidDataException("The pack list is empty.");

    public static PackManifest Load(string path) => Parse(File.ReadAllText(path));

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    public PackInfo? Find(string id) => Packs.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
}
