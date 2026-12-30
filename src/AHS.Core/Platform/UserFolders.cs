namespace AHS.Core.Platform;

/// <summary>
/// The app's own folders in the user's: AHS, or HSAssist where only an earlier version has data (the app's name up to 0.2.3). That one stays
/// in use and is never moved: projects and rendered sounds have its path in them, and an earlier version may still be on the computer.
/// Once there is data under the new name, nothing that appears under the old one takes its place.
/// </summary>
internal static class UserFolders
{
    private const string Name = "AHS", OldName = "HSAssist";
    // Looked up once: it stays the same as long as the app runs.
    private static readonly Lazy<string> OfThisUser = new(() => DataIn(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));

    /// <summary>%LocalAppData%\AHS.</summary>
    public static string Own => OfThisUser.Value;

    /// <summary>The same, or AHS_SETTINGS_DIR (a test instance's own settings and caches).</summary>
    public static string Settings => Given("SETTINGS_DIR") ?? Own;

    /// <summary>Of this user it is what <see cref="Own"/> says, however late it is asked for.</summary>
    public static string Data(string localAppData) =>
        localAppData == Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) ? Own : DataIn(localAppData);

    /// <param name="isProject">Whether a folder is a project's.</param>
    public static string Projects(string documents, Func<string, bool> isProject) =>
        Of(documents, "Projects", folder => Directory.EnumerateDirectories(folder).Any(isProject));

    /// <summary>A folder a test instance was given (AHS_...). The old name counts too: a script that has it must not end up in the user's own files.</summary>
    public static string? Given(string what) =>
        new[] { "AHS_", "HSASSIST_" }.Select(start => Environment.GetEnvironmentVariable(start + what)).FirstOrDefault(folder => folder is { Length: > 0 });

    private static string DataIn(string localAppData) => Of(localAppData, "", HasData);

    /// <summary>The settings or a downloaded component. Logs, caches and empty folders are none: a plug-in host or a test makes those too.</summary>
    private static bool HasData(string folder) =>
        // The ending: while the settings are being replaced, only the file that takes their place is there.
        Directory.EnumerateFiles(folder, "settings.json*").Any()
        || new[] { "models", "gpu" }.Select(part => Path.Combine(folder, part)).Where(Directory.Exists)
            .SelectMany(part => Directory.EnumerateFiles(part, "*", SearchOption.AllDirectories)).Any(file => !IsOfWindows(file));

    /// <summary>Files that Windows puts into a folder by itself.</summary>
    private static bool IsOfWindows(string file) =>
        Path.GetFileName(file) is var name && (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) || name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase));

    private static string Of(string parent, string inside, Func<string, bool> hasData)
    {
        string now = Path.Combine(parent, Name, inside), old = Path.Combine(parent, OldName, inside);
        return !Used(now, hasData) && Used(old, hasData) ? old : now;
    }

    private static bool Used(string folder, Func<string, bool> hasData)
    {
        try { return Directory.Exists(folder) && hasData(folder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }       // there, if not readable now
    }
}
