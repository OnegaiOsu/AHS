namespace AHS.Core.Platform;

/// <summary>
/// Where the app finds its files. Installed, the program folder is read-only: models and the plug-in host
/// ship in it, everything the app writes goes to %LocalAppData%\AHS (caches, settings, downloaded
/// packs) and Documents\AHS\Projects (the user's projects), or to the folders under the app's old name
/// where only an earlier version has data (<see cref="UserFolders"/>). Run from the repository (an AHS.sln
/// above the executable) it keeps using the repository's models\ and out\app\, so a development build
/// still sees the projects made so far.
/// </summary>
public sealed record AppPaths
{
    /// <summary>The folder holding the executable.</summary>
    public required string InstallDir { get; init; }
    /// <summary>The folder the app writes to (settings, caches, downloaded packs).</summary>
    public required string DataDir { get; init; }
    /// <summary>Folders searched for model files, in order: the program's own, then the downloaded packs.</summary>
    public required IReadOnlyList<string> ModelDirs { get; init; }
    /// <summary>Folders searched for the CUDA and cuDNN DLLs the GPU pack carries.</summary>
    public required IReadOnlyList<string> GpuDirs { get; init; }
    /// <summary>Stem caches and other derived files that can be rebuilt.</summary>
    public required string CacheDir { get; init; }
    /// <summary>One folder per project.</summary>
    public required string ProjectsDir { get; init; }
    /// <summary>The folder downloaded model packs go to.</summary>
    public string DownloadedModelsDir => Path.Combine(DataDir, "models");
    /// <summary>The folder the downloaded GPU pack goes to.</summary>
    public string DownloadedGpuDir => Path.Combine(DataDir, "gpu");
    /// <summary>Run from a repository checkout.</summary>
    public bool IsDevelopment { get; init; }

    /// <summary>Where the settings and what goes with them are: %LocalAppData%\AHS, or AHS_SETTINGS_DIR (a test instance's own settings and caches).</summary>
    public static string SettingsDir => UserFolders.Settings;

    /// <summary>AHS_PROJECTS_DIR (a test instance working on copies) still overrides the projects folder.</summary>
    public static AppPaths Resolve(string? baseDirectory = null, string? localAppData = null, string? documents = null)
    {
        baseDirectory ??= AppContext.BaseDirectory;
        var paths = FindRepository(baseDirectory) is { } repo
            ? ForRepository(repo, baseDirectory)
            : ForInstall(baseDirectory,
                localAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                documents ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        return UserFolders.Given("PROJECTS_DIR") is { } own ? paths with { ProjectsDir = own } : paths;
    }

    /// <summary>The development layout: models\ and out\app\ of the repository.</summary>
    public static AppPaths ForRepository(string repositoryRoot, string? baseDirectory = null)
    {
        string data = Path.Combine(repositoryRoot, "out", "app");
        return new()
        {
            InstallDir = baseDirectory ?? repositoryRoot,
            DataDir = data,
            ModelDirs = [Path.Combine(repositoryRoot, "models")],
            GpuDirs = [Path.Combine(repositoryRoot, ".deps", "cudnn")],
            CacheDir = data,
            ProjectsDir = Path.Combine(data, "projects"),
            IsDevelopment = true,
        };
    }

    /// <summary>The installed layout.</summary>
    public static AppPaths ForInstall(string installDirectory, string localAppData, string documents)
    {
        string data = UserFolders.Data(localAppData);
        return new()
        {
            InstallDir = installDirectory,
            DataDir = data,
            ModelDirs = [Path.Combine(installDirectory, "models"), Path.Combine(data, "models")],
            GpuDirs = [Path.Combine(installDirectory, "gpu"), Path.Combine(data, "gpu")],
            CacheDir = Path.Combine(data, "cache"),
            ProjectsDir = UserFolders.Projects(documents, IsProject),
        };
    }

    /// <summary>The folder in a project's that has the backups of its files.</summary>
    public const string BackupsFolder = "backups";

    /// <summary>A folder holding a project, or what is left of one: its backups.</summary>
    public static bool IsProject(string folder) =>
        File.Exists(Path.Combine(folder, Refinement.RefineFile.DefaultName)) || Directory.Exists(Path.Combine(folder, BackupsFolder));

    /// <summary>The folder holding AHS.sln, searched upwards, or null when installed.</summary>
    public static string? FindRepository(string from)
    {
        for (var dir = new DirectoryInfo(from); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "AHS.sln"))) return dir.FullName;
        return null;
    }
}
