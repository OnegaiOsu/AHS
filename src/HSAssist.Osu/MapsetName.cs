namespace HSAssist.Osu;

/// <summary>
/// Which names a project's own lists (a backup's, the samples') may give to files: files are written, copied and deleted by them, so a
/// name with a folder in it, or of another kind of file, is never followed.
/// </summary>
internal static class MapsetName
{
    /// <summary>What an export writes into a mapset, and what a backup of one holds.</summary>
    private static readonly string[] Kinds = [".osu", ".wav", ".ogg", ".mp3"];

    /// <summary>A plain file name: no folder, no drive and no stream in it.</summary>
    public static bool IsPlain(string? name) => name is { Length: > 0 } && name.IndexOfAny(['/', '\\', ':']) < 0 && !name.Any(char.IsControl) && name.Trim('.', ' ').Length > 0;

    /// <summary>A plain name of a difficulty or a sound.</summary>
    public static bool IsOurs(string? name) => IsPlain(name) && Kinds.Contains(Path.GetExtension(name)!.ToLowerInvariant());
}
