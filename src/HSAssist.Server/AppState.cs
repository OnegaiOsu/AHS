using HSAssist.Core.IO;
using System.Diagnostics;
using HSAssist.Core;
using HSAssist.Core.Inference;
using HSAssist.Core.Packs;
using HSAssist.Core.Pipeline;
using HSAssist.Core.Platform;

namespace HSAssist.Server;

public sealed record StageState(string Name, double Fraction, string? Detail, double Seconds, bool Done);

/// <summary>Opening a song runs the pipeline in the background; the UI polls this for progress.</summary>
public sealed class OpenJob
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Dictionary<string, (Stopwatch Timer, StageState State)> _stages = new();
    private readonly object _gate = new();

    public OpenJob(string audioPath) => AudioPath = audioPath;

    public string AudioPath { get; }
    public string? Error { get; set; }
    public bool Finished { get; set; }
    /// <summary>Models ran for this song and they ran on the CPU (no usable NVIDIA GPU, or CPU asked for): a song takes several times longer.</summary>
    public bool RanOnCpu { get; set; }
    /// <summary>Why the GPU was not used, when it was tried and failed.</summary>
    public string? CpuReason { get; set; }
    public double Seconds => _clock.Elapsed.TotalSeconds;

    public void Report(PipelineProgress p)
    {
        lock (_gate)
        {
            if (!_stages.TryGetValue(p.Stage, out var entry))
                entry = (Stopwatch.StartNew(), new StageState(p.Stage, 0, null, 0, false));
            bool done = p.Fraction >= 1;
            if (done) entry.Timer.Stop();
            _stages[p.Stage] = (entry.Timer, new StageState(p.Stage, p.Fraction, p.Detail ?? entry.State.Detail, entry.Timer.Elapsed.TotalSeconds, done));
        }
    }

    public IReadOnlyList<StageState> Stages
    {
        get { lock (_gate) return _stages.Values.Select(v => v.State with { Seconds = v.Timer.Elapsed.TotalSeconds }).ToList(); }
    }
}

/// <summary>A saved project in the open screen's list.</summary>
/// <param name="Trouble">Why it does not open (null: it does).</param>
public sealed record SavedProject(string Folder, string? Song, string Name, string? Source, List<string>? Instruments, DateTime Saved, ProjectTrouble? Trouble = null);

/// <summary>The app's single-user state: models, the sample library, the open song and the running job.</summary>
public sealed class AppState
{
    private DrumPipeline? _pipeline;
    private string _pipelineKind = "";
    private readonly object _pipelineGate = new();

    public AppState(AppPaths paths, IReadOnlyList<string> libraryRoots)
    {
        Paths = paths;
        OutputRoot = paths.CacheDir;
        NativeLibrarySetup.AddGpuLibraryFolders(gpuPackFolders: paths.GpuDirs);
        NativeLibrarySetup.PreferGpuRuntime(paths.GpuDirs);
        Sessions = new OnnxSessionFactory(Environment.GetEnvironmentVariable("HSASSIST_CPU") is { Length: > 0 } ? InferenceDevice.Cpu : InferenceDevice.Cuda);
        Models = new ModelCatalog(paths.ModelDirs, Sessions);
        string manifest = Path.Combine(paths.InstallDir, PackManifest.FileName);
        Packs = File.Exists(manifest) ? PackManifest.Load(manifest) : new PackManifest(1, []);
        Library = new SampleLibrary(libraryRoots);
        Stems = new StemCache(Path.Combine(OutputRoot, "stems"));
        (long At, string[] Folders) known = (long.MinValue / 2, []);
        PathRule.UserFolders = () =>
        {
            var now = known;
            // osu!'s settings and the registry are read for it, and a project can have a thousand paths.
            if (Environment.TickCount64 - now.At < 2000) return now.Folders;
            var settings = AppSettings.Load();
            string[] folders = [ProjectsRoot, .. settings.SampleFolders, .. new[] { settings.OsuSongsFolder, HSAssist.Osu.OsuInstall.SongsFolder() }.OfType<string>()];
            known = (Environment.TickCount64, folders);
            return folders;
        };
    }

    public AppPaths Paths { get; }
    /// <summary>The downloadable components (packs.json beside the program).</summary>
    public PackManifest Packs { get; }
    public OnnxSessionFactory Sessions { get; }
    public ModelCatalog Models { get; }
    /// <summary>Where derived files that can be rebuilt live (stems, sample shapes).</summary>
    public string OutputRoot { get; }
    /// <summary>The samples in the folders of the settings: another one when other folders are picked.</summary>
    public SampleLibrary Library { get; private set; }

    /// <summary>Other sample folders. False: they are the same ones.</summary>
    public bool UseSampleFolders(IReadOnlyList<string> folders)
    {
        var library = new SampleLibrary(folders);
        if (library.Roots.SequenceEqual(Library.Roots, StringComparer.OrdinalIgnoreCase)) return false;
        Library = library;
        return true;
    }

    public StemCache Stems { get; }
    public ProjectSession? Session { get; internal set; }
    public OpenJob? Job { get; private set; }

    /// <summary>Where projects live, one folder each (the song's copy, its stems, the project files): Documents\HSAssist\Projects (out\app\projects from a checkout), or HSASSIST_PROJECTS_DIR (a test instance working on copies).</summary>
    public string ProjectsRoot => Paths.ProjectsDir;

    /// <summary>
    /// The pipeline for the models installed now: the drum ensemble is HTDemucs plus BS-RoFormer when the stem-cleaning
    /// pack has the latter, HTDemucs alone otherwise, and with no DrumSep the drum stem is not split into kit pieces.
    /// It is built again when a pack was installed since.
    /// </summary>
    private DrumPipeline PipelineNow()
    {
        lock (_pipelineGate)
        {
            if (Sessions.Device == InferenceDevice.Cuda) Models.ProbeDevice();
            // BS-RoFormer runs out of memory on the CPU (a 20 s clip fails with "bad allocation") and is slow there: CPU runs use HTDemucs alone.
            bool bs = Models.Has(ModelCatalog.BsRoformerSw) && Sessions.Device == InferenceDevice.Cuda, kit = Models.Has(ModelCatalog.DrumSep6);
            string kind = $"{bs}/{kit}/{Sessions.Device}";
            if (_pipeline is not null && kind == _pipelineKind) return _pipeline;
            _pipeline?.Dispose();
            var ensemble = new Dictionary<string, double> { [ModelCatalog.HtDemucsDrums] = 1 };
            if (bs) ensemble[ModelCatalog.BsRoformerSw] = 1;
            _pipelineKind = kind;
            return _pipeline = new DrumPipeline(Models, new DrumPipelineOptions(ensemble, KitSeparator: kit ? ModelCatalog.DrumSep6 : null));
        }
    }

    /// <summary>What a failed open says when a model file is not there: which pack to download, or to reinstall.</summary>
    public string MissingModelMessage(ModelMissingException e)
    {
        var pack = Packs.Packs.FirstOrDefault(p => p.Files.Any(f => f.Path.StartsWith(e.ModelId + "/", StringComparison.OrdinalIgnoreCase)));
        return pack is null
            ? $"A model ({e.ModelId}) is missing. Reinstall AHS to restore it."
            : $"{pack.Title} is not installed. Get it in Settings > Components.";
    }

    private static readonly string[] SongExtensions = [".flac", ".mp3", ".wav", ".ogg", ".m4a", ".aac"];

    /// <summary>
    /// Starts a new project from a song: the file is copied (never moved or changed) into a new folder
    /// under <see cref="ProjectsRoot"/>, the project starts with no instruments and an empty grid, and the
    /// song is processed in the background. A song imported before (same bytes) reuses its stems.
    /// </summary>
    public OpenJob NewProject(string sourcePath)
    {
        if (Job is { Finished: false }) throw new InvalidOperationException("A song is already being processed.");
        RequireSong(sourcePath);
        string hash;
        using (var stream = File.OpenRead(sourcePath)) hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
        string name = Safe(ProjectName(sourcePath));
        string folder = Path.Combine(ProjectsRoot, name);
        for (int n = 2; Directory.Exists(folder); n++) folder = Path.Combine(ProjectsRoot, $"{name} ({n})");
        Directory.CreateDirectory(folder);
        string song = Path.Combine(folder, Path.GetFileName(sourcePath));
        File.Copy(sourcePath, song);
        new HSAssist.Core.Refinement.RefineFile
        {
            SongPath = song, SourcePath = Path.GetFullPath(sourcePath), AudioHash = hash, InstrumentLanes = [], PlacedOnly = true, FormatVersion = ProjectFormat.Current,
            NoStems = !AppSettings.Load().SeparateStems,
        }.Save(Path.Combine(folder, HSAssist.Core.Refinement.RefineFile.DefaultName));
        return StartOpen(song, folder);
    }

    /// <summary>A file AHS can take as a song, or a message that it is none.</summary>
    internal static void RequireSong(string file)
    {
        if (!File.Exists(file)) throw new FileNotFoundException("Song not found.", file);
        if (!SongExtensions.Contains(Path.GetExtension(file).ToLowerInvariant()))
            throw new InvalidOperationException($"AHS opens {string.Join(", ", SongExtensions)} files.");
    }

    /// <summary>Opens a saved project folder (its own song copy, or the original song for older projects).</summary>
    public OpenJob OpenProject(string folder)
    {
        string file = Path.Combine(folder, HSAssist.Core.Refinement.RefineFile.DefaultName);
        if (!File.Exists(file)) throw new FileNotFoundException("No project in that folder.", file);
        var (parsed, song, trouble) = ProjectRepair.Look(folder);
        if (trouble is not null) throw new InvalidOperationException($"\"{Path.GetFileName(folder)}\" can't be opened. {trouble.Why}");
        ProjectFormat.RequireReadable(parsed!);
        return StartOpen(song!, folder);
    }

    /// <summary>
    /// A project's song: the saved path, or, when that is gone (the projects folder was moved or
    /// reached by another path), the file of the same name in the project's own folder.
    /// </summary>
    public static string? SongOf(string folder, HSAssist.Core.Refinement.RefineFile project)
    {
        if (project.SongPath is not { } saved) return null;
        if (PathRule.Allows(saved, folder) && File.Exists(saved)) return saved;
        string own = Path.Combine(folder, PathRule.NameOf(saved));
        return File.Exists(own) ? own : saved;
    }

    /// <summary>The saved projects, most recently changed first; one that does not open says why.</summary>
    public List<SavedProject> SavedProjects() => [.. ListProjects().Select(Look).OrderByDescending(p => p.Saved)];

    /// <summary>What <see cref="Look"/> found last, by the folder.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SavedProject> _looked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The saved projects without reading any of them, most recently changed first: their folders' names, or what was found the last time
    /// for one that was not saved since. <see cref="Look"/> has the rest.
    /// </summary>
    public List<SavedProject> ListProjects() =>
        ProjectFolders()
            .Select(dir =>
            {
                string file = Path.Combine(dir, HSAssist.Core.Refinement.RefineFile.DefaultName);
                var saved = File.Exists(file) ? File.GetLastWriteTimeUtc(file) : ProjectRepair.LastBackup(dir) ?? default;
                return _looked.TryGetValue(dir, out var known) && known.Saved == saved ? known : new SavedProject(dir, null, Path.GetFileName(dir), null, null, saved);
            })
            .OrderByDescending(p => p.Saved)
            .ToList();

    /// <summary>Reads a listed project's files: its name, its lanes, and why it does not open if it does not.</summary>
    public SavedProject Look(SavedProject listed)
    {
        string dir = listed.Folder;
        try
        {
            var (project, song, trouble) = ProjectRepair.Look(dir);
            string file = Path.Combine(dir, HSAssist.Core.Refinement.RefineFile.DefaultName);
            // Projects of osu! songs show "Artist - Title - Mapper" unless their folder was renamed by hand.
            return _looked[dir] = new SavedProject(dir, song, DisplayName(dir, project?.SourcePath ?? song), project?.SourcePath,
                project?.InstrumentLanes?.Select(TrackNames.Of).ToList() ?? project?.Instruments?.Select(TrackNames.OfId).ToList(),
                File.Exists(file) ? File.GetLastWriteTimeUtc(file) : trouble?.Backup?.Made.ToUniversalTime() ?? default, trouble);
        }
        // Paths that are none, and whatever else a damaged file can say: one project never keeps the others from the list.
        catch (Exception e) when (e is not OutOfMemoryException) { return listed with { Trouble = new($"Its project file can't be read now. {e.Message}") }; }
    }

    /// <summary>Every folder holding a project (under projects\), or what is left of one: its backups.</summary>
    public IEnumerable<string> ProjectFolders() =>
        new[] { ProjectsRoot }.Where(Directory.Exists).SelectMany(Directory.GetDirectories)
            .Where(d => File.Exists(Path.Combine(d, HSAssist.Core.Refinement.RefineFile.DefaultName)) || Directory.Exists(Path.Combine(d, ProjectFormat.BackupsFolder)));

    /// <summary>
    /// A new project's name: "Artist - Title - Mapper" for a song from an osu! mapset, else the
    /// song's file name (or its folder's, for a generic name such as audio.mp3).
    /// </summary>
    public static string ProjectName(string songPath) =>
        HSAssist.Osu.OsuTimingSource.MapsetName(songPath) ?? FileProjectName(songPath);

    /// <summary>
    /// The name shown for a project. While its folder still carries a name HSAssist gave it (the
    /// song's file name, "audio", the mapset folder, or for projects from before project folders
    /// the name of the folder the song sat in, such as an album folder; with or without " (2)"),
    /// it shows "Artist - Title - Mapper" for an osu! song, else the song's own file name. A folder
    /// the user renamed keeps its own name.
    /// </summary>
    /// <param name="songPath">Where the song was imported from, or for older projects the song itself.</param>
    public static string DisplayName(string projectFolder, string? songPath)
    {
        string folder = Path.GetFileName(Path.GetFullPath(projectFolder).TrimEnd('\\', '/'));
        if (songPath is null) return folder;
        songPath = PathRule.Look(songPath, projectFolder);
        string? mapset = HSAssist.Osu.OsuTimingSource.MapsetName(songPath);
        string own = mapset ?? FileProjectName(songPath);
        var match = System.Text.RegularExpressions.Regex.Match(folder, @"^(.*?)( \(\d+\))?$");
        string stem = match.Groups[1].Value, suffix = match.Groups[2].Value;
        string sits = Path.GetDirectoryName(Path.GetFullPath(songPath)) ?? "";
        // A song in the project's own folder says nothing about the folder's name.
        string songFolder = sits.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectFolder)), StringComparison.OrdinalIgnoreCase) ? "" : Path.GetFileName(sits);
        string[] generated =
        [
            Safe(own), Safe(FileProjectName(songPath)), Safe(Path.GetFileNameWithoutExtension(songPath)),
            songFolder.Length > 0 ? Safe(songFolder) : "", string.Concat(songFolder.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)),
        ];
        bool byHsAssist = generated.Contains(stem, StringComparer.OrdinalIgnoreCase) || GenericNames.Contains(stem);
        return byHsAssist ? own + suffix : folder;
    }

    /// <summary>The song's file name without a leading track number ("33. VOLTAGE" is "VOLTAGE").</summary>
    private static string FileProjectName(string songPath)
    {
        string name = Path.GetFileNameWithoutExtension(songPath);
        string dir = Path.GetDirectoryName(Path.GetFullPath(songPath)) ?? "";
        bool beatmap = Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*.osu").Any();
        if (!GenericNames.Contains(name.Trim()) || !beatmap)
        {
            string trimmed = System.Text.RegularExpressions.Regex.Replace(name, @"^\d{1,3}\s*[.\-_]\s*(?=\S)", "");
            return trimmed.Length > 0 ? trimmed : name;
        }
        string folder = Path.GetFileName(dir) ?? name;
        return System.Text.RegularExpressions.Regex.Replace(folder, @"^\d+\s+", "");
    }

    private static readonly HashSet<string> GenericNames = new(StringComparer.OrdinalIgnoreCase) { "audio", "song", "track", "music", "master", "mix" };

    /// <summary>A name as a folder can have it.</summary>
    public static string Safe(string name)
    {
        var safe = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim().TrimEnd('.');
        return safe.Length == 0 ? "song" : safe.Length > 80 ? safe[..80] : safe;
    }

    /// <summary>The open project is marked as open for other windows of the app.</summary>
    private ProjectHold? _hold;

    /// <summary>Saves the open project and lets it go: none is open then.</summary>
    public void Close()
    {
        if (Job is { Finished: false }) throw new InvalidOperationException("A song is already being processed.");
        Session?.Flush();
        Session = null;
        _hold?.Dispose();
        _hold = null;
    }

    /// <summary>Whether this folder's project is the open one.</summary>
    public bool IsOpen(string folder) =>
        Session is { } p && Path.TrimEndingDirectorySeparator(Path.GetFullPath(p.OutDir)).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), StringComparison.OrdinalIgnoreCase);

    /// <summary>Starts opening a song in the background; one at a time.</summary>
    public OpenJob StartOpen(string audioPath, string? projectFolder = null)
    {
        if (Job is { Finished: false }) throw new InvalidOperationException("A song is already being processed.");
        if (!File.Exists(audioPath)) throw new FileNotFoundException($"Song missing: {audioPath}. Put it back, or into the project folder as {Path.GetFileName(audioPath)}.", audioPath);
        var job = new OpenJob(audioPath);
        Job = job;
        string folder = Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(audioPath))) ?? "song";
        string outDir = projectFolder ?? Path.Combine(ProjectsRoot, Safe(folder));
        _ = Task.Run(() =>
        {
            int created = Sessions.SessionsCreated;
            try
            {
                string? before = Session?.OutDir;
                Session = ProjectSession.Open(audioPath, outDir, PipelineNow(), new SyncProgress<PipelineProgress>(job.Report),
                                              Stems, CancellationToken.None);
                // Another window of the app that opens the project left now has to find its last edit.
                try { if (before is not null) ChainEndpoints.Written(before); }
                catch (IOException) { /* it is told, and tried again */ }
                _hold?.Dispose();
                _hold = new ProjectHold(outDir);
            }
            catch (ModelMissingException ex)
            {
                job.Error = MissingModelMessage(ex);
            }
            catch (Exception ex)
            {
                job.Error = ex.Message;
            }
            finally
            {
                job.RanOnCpu = Sessions.SessionsCreated > created && Sessions.Device == InferenceDevice.Cpu;
                job.CpuReason = Sessions.FallbackReason;
                // The models (and their GPU memory) are only needed to open a song: let them go until the next one.
                lock (_pipelineGate) _pipeline?.ReleaseModels();
                job.Finished = true;
            }
        });
        return job;
    }

    /// <summary>
    /// The open project's mapset folders, for the browser's own place: the song's folder when it is one (it has a .osu file), and
    /// the one the project exports to.
    /// </summary>
    public IReadOnlyList<string> MapsetFolders()
    {
        if (Session is not { } p) return [];
        string? song = Path.GetDirectoryName(Path.GetFullPath(p.SourcePath ?? p.AudioPath)), export = OsuEndpoints.SettingsOf(p).MapsetFolder;
        bool Holds(string? folder)
        {
            try { return folder is not null && Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*.osu").Any(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }
        return [.. new[] { song, export }.Where(Holds).Select(f => Path.TrimEndingDirectorySeparator(Path.GetFullPath(f!))).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// Folders samples may also be read from besides the library and the mapset: the open song's own folder
    /// and the folder of every sample the user has assigned in this song.
    /// </summary>
    public IEnumerable<string> ExtraSampleFolders()
    {
        if (Session is null) return [];
        // Folders inside the library are already listed in its own order: only folders outside it
        // (the song's own, and those of samples picked from elsewhere) are added, so an auto-picked
        // library sample never pulls its folder to the top of the list or lists it twice.
        var assigned = Session.Refine.LaneSamples.Values.SelectMany(files => files).Where(f => PathRule.Allows(f, Session.OutDir))
            .Select(f => Path.GetDirectoryName(Path.GetFullPath(f))!);
        // The song's original folder (osu! hitsounds sit next to the song), never the project folder
        // itself, which holds the stems.
        string songFolder = Path.GetDirectoryName(Path.GetFullPath(Session.SourcePath ?? Session.AudioPath))!;
        string projectFolder = Path.GetFullPath(Session.OutDir);
        var mapsets = MapsetFolders();
        return assigned.Prepend(songFolder)
            .Where(folder => !Library.Contains(folder) && !mapsets.Contains(Path.TrimEndingDirectorySeparator(folder), StringComparer.OrdinalIgnoreCase) && !Path.GetFullPath(folder).Equals(projectFolder, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }
}
