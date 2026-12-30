namespace AHS.Core.Platform;

/// <summary>
/// The app's own folders in the user's: AHS, or HSAssist where an earlier version made one (the app's name up to 0.2.3). That one stays in
/// use and is never moved: projects and rendered sounds have its path in them, and an earlier version may still be on the computer.
/// </summary>
internal static class UserFolders
{
    private const string Name = "AHS", OldName = "HSAssist";
    // Looked up once: it stays the same as long as the app runs.
    private static readonly Lazy<string> OfThisUser = new(() => Data(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));

    /// <summary>%LocalAppData%\AHS.</summary>
    public static string Own => OfThisUser.Value;

    /// <summary>The same, or AHS_SETTINGS_DIR (a test instance's own settings and caches).</summary>
    public static string Settings => Given("SETTINGS_DIR") ?? Own;

    public static string Data(string localAppData) => Of(localAppData, "");

    public static string Projects(string documents) => Of(documents, "Projects");

    /// <summary>A folder a test instance was given (AHS_...). The old name counts too: a script that has it must not end up in the user's own files.</summary>
    public static string? Given(string what) =>
        new[] { "AHS_", "HSASSIST_" }.Select(start => Environment.GetEnvironmentVariable(start + what)).FirstOrDefault(folder => folder is { Length: > 0 });

    private static string Of(string parent, string inside) =>
        Path.Combine(parent, OldName, inside) is var old && Used(old) ? old : Path.Combine(parent, Name, inside);

    private static bool Used(string folder)
    {
        try { return Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }       // there, if not readable now
    }
}
