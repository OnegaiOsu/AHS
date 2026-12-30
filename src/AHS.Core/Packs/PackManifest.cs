using System.Text.Json;
using System.Text.Json.Serialization;

namespace HSAssist.Core.Packs;

/// <summary>
/// One file of a pack: where it goes (relative to the pack kind's folder), how big, its SHA-256, and either mirrors
/// in order (<c>Urls</c>) or the archive it is unpacked from (<c>Archive</c> = a <see cref="PackArchive"/> id,
/// <c>Entry</c> = its path inside the archive, relative to that source's <see cref="PackSource.Root"/>).
/// Size and SHA-256 are always those of the file as it ends up on disk.
/// </summary>
public sealed record PackFile(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("urls")] IReadOnlyList<string> Urls,
    [property: JsonPropertyName("archive")] string? Archive = null,
    [property: JsonPropertyName("entry")] string? Entry = null);

/// <summary>One place an archive can be fetched from: its URL, the size and SHA-256 of that zip, and the folder inside it that <see cref="PackFile.Entry"/> paths are relative to.</summary>
public sealed record PackSource(
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("root")] string Root = "");

/// <summary>A zip downloaded once (from the first source that works), checked, and unpacked into the pack's files. Sources are tried in order.</summary>
public sealed record PackArchive(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("sources")] IReadOnlyList<PackSource> Sources);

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
    [property: JsonPropertyName("disabled")] string? Disabled = null,
    [property: JsonPropertyName("archives")] IReadOnlyList<PackArchive>? Archives = null)
{
    public const string Models = "models";
    public const string Gpu = "gpu";

    /// <summary>Size of the pack's files on disk.</summary>
    public long TotalBytes => Files.Sum(f => f.Size);

    /// <summary>What downloading the pack's files costs: plain files at their size, each archive they come from once at the size of its first source.</summary>
    public long DownloadBytes(IEnumerable<PackFile> files)
    {
        var list = files.ToList();
        return list.Where(f => f.Archive is null).Sum(f => f.Size)
            + list.Where(f => f.Archive is not null).Select(f => f.Archive!).Distinct(StringComparer.OrdinalIgnoreCase)
                  .Sum(id => FindArchive(id)?.Sources.FirstOrDefault()?.Size ?? 0);
    }

    public long TotalDownloadBytes => DownloadBytes(Files);

    public PackArchive? FindArchive(string id) => Archives?.FirstOrDefault(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
}

/// <summary>The packs.json shipped with the app. Version 2 added archives (zips that several files are unpacked from); version 1 files still load.</summary>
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
