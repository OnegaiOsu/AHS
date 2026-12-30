namespace HSAssist.Core.IO;

/// <summary>
/// Which of the paths that stand in a project's or a mapset's files AHS looks at. One on a share counts only where the user has a folder of
/// their own on that very share; anywhere else it is a file that is missing. Every path out of such a file goes through here before the disk
/// is asked about it. A path the user picks is their own.
/// </summary>
public static class PathRule
{
    /// <summary>The user's own folders (those in Settings, osu!'s Songs): set by the app. A project's own folder is one as well.</summary>
    public static Func<IEnumerable<string>> UserFolders { get; set; } = () => [];

    /// <summary>Names Windows keeps for devices, with any ending.</summary>
    private static readonly HashSet<string> Devices = new(
        [.. new[] { "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$" }, .. "0123456789¹²³".SelectMany(n => new[] { $"COM{n}", $"LPT{n}" })], StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether the disk may be asked about a path from a project's files.</summary>
    /// <param name="path">The path as it stands there.</param>
    /// <param name="project">The project's folder (or one in it).</param>
    public static bool Allows(string? path, string? project) => Allows(path, project, UserFolders);

    internal static bool Allows(string? path, string? project, Func<IEnumerable<string>> userFolders)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl)) return false;
        string p = Plain(path.Trim());
        if (Share(p) is { } share) return share.Length > 0 && (project is not null && Same(share, project) || userFolders().Any(f => Same(share, f))) && !NamesDevice(p);
        // A drive's letter is the user's own, whatever it stands for. No other colon belongs into a path: "file:", "http:", a file's streams.
        int after = p.Length > 1 && p[1] == ':' && char.IsAsciiLetter(p[0]) ? 2 : 0;
        return p.IndexOf(':', after) < 0 && !NamesDevice(p);
    }

    /// <summary>
    /// The file AHS looks for where a project names this one: itself, or, where it does not look, one of that name in the project's own folder.
    /// The user can put it there. An empty path names no file and stays empty.
    /// </summary>
    public static string Look(string path, string project) => string.IsNullOrWhiteSpace(path) || Allows(path, project) ? path : Path.Combine(project, NameOf(path));

    /// <summary>
    /// A path written out in full, to compare it with others; as it stands where AHS does not look. To write out one with a ~ in it, Windows
    /// asks the disk for the long name.
    /// </summary>
    public static string Full(string path, string project) => Allows(path, project) ? Path.GetFullPath(path) : path;

    /// <summary>The last part of a path of any kind, as a name that can be a file's.</summary>
    public static string NameOf(string path)
    {
        string name = path.Replace('/', '\\').TrimEnd('\\', ' ');
        name = string.Concat(name[(name.LastIndexOfAny(['\\', ':']) + 1)..].Select(c => char.IsControl(c) || "<>\"|?*".Contains(c) ? '_' : c)).Trim();
        return name.Trim('.', ' ').Length == 0 || NamesDevice(name) ? "_" + name.Trim('.', ' ') : name;
    }

    /// <summary>With one kind of slash, and without what only says that a path is written in full (<c>\\?\C:\</c> and <c>\\?\UNC\</c>).</summary>
    private static string Plain(string path)
    {
        string p = path.Replace('/', '\\');
        if (!(p.StartsWith(@"\\?\", StringComparison.Ordinal) || p.StartsWith(@"\\.\", StringComparison.Ordinal) || p.StartsWith(@"\??\", StringComparison.Ordinal))) return p;
        string rest = p[4..];
        if (rest.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + rest[4..];
        // Anything else behind them is a device.
        return p[2] == '?' && rest.Length > 2 && char.IsAsciiLetter(rest[0]) && rest[1] == ':' && rest[2] == '\\' ? rest : @"\\";
    }

    /// <summary>The computer and its share that a path is on ("" when it names none in full). Null: it is on none.</summary>
    private static string? Share(string plain)
    {
        if (!plain.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        var parts = plain.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length < 2 || parts[0] is "." or "?" || parts[..2].Any(x => x.Trim('.', ' ').Length == 0) ? "" : $@"{parts[0]}\{parts[1]}";
    }

    private static bool Same(string share, string folder) => string.Equals(Share(Plain(folder.Trim())), share, StringComparison.OrdinalIgnoreCase);

    private static bool NamesDevice(string plain) => plain.Split('\\').Any(part => Devices.Contains(part.Split('.', ':')[0].Trim()));
}
