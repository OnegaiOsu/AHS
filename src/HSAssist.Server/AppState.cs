using System.Diagnostics;
using HSAssist.Core;
using HSAssist.Core.Audio;
using HSAssist.Core.Inference;
using HSAssist.Core.Pipeline;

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

/// <summary>The app's single-user state: models, the sample library, the open song and the running job.</summary>
public sealed class AppState
{
    private readonly Lazy<DrumPipeline> _pipeline;

    public AppState(string repositoryRoot, IReadOnlyList<string> libraryRoots)
    {
        RepositoryRoot = repositoryRoot;
        OutputRoot = Path.Combine(repositoryRoot, "out", "app");
        NativeLibrarySetup.AddGpuLibraryFolders();
        var catalog = new ModelCatalog(Path.Combine(repositoryRoot, "models"), new OnnxSessionFactory(InferenceDevice.Cuda));
        _pipeline = new Lazy<DrumPipeline>(() => new DrumPipeline(catalog,
            new DrumPipelineOptions(new Dictionary<string, double> { [ModelCatalog.HtDemucsDrums] = 1, [ModelCatalog.BsRoformerSw] = 1 })));
        Library = new SampleLibrary(libraryRoots);
        Stems = new StemCache(Path.Combine(OutputRoot, "stems"));
    }

    public string RepositoryRoot { get; }
    public string OutputRoot { get; }
    public SampleLibrary Library { get; }
    public StemCache Stems { get; }
    public ProjectSession? Session { get; private set; }
    public OpenJob? Job { get; private set; }

    /// <summary>Where projects live: one folder each, holding the song's copy, its stems and the project files.</summary>
    public string ProjectsRoot => Path.Combine(OutputRoot, "projects");

    private static readonly string[] SongExtensions = [".flac", ".mp3", ".wav", ".ogg", ".m4a", ".aac"];

    /// <summary>
    /// Starts a new project from a song: the file is copied (never moved or changed) into a new folder
    /// under <see cref="ProjectsRoot"/>, the project starts with no instruments and an empty grid, and the
    /// song is processed in the background. A song imported before (same bytes) reuses its stems.
    /// </summary>
    public OpenJob NewProject(string sourcePath)
    {
        if (Job is { Finished: false }) throw new InvalidOperationException("A song is already being processed.");
        if (!File.Exists(sourcePath)) throw new FileNotFoundException("Song not found.", sourcePath);
        if (!SongExtensions.Contains(Path.GetExtension(sourcePath).ToLowerInvariant()))
            throw new InvalidOperationException($"HSAssist opens {string.Join(", ", SongExtensions)} files.");
        string hash;
        using (var stream = File.OpenRead(sourcePath)) hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
        string name = Safe(ProjectName(sourcePath));
        string folder = Path.Combine(ProjectsRoot, name);
        for (int n = 2; Directory.Exists(folder); n++) folder = Path.Combine(ProjectsRoot, $"{name} ({n})");
        Directory.CreateDirectory(folder);
        string song = Path.Combine(folder, Path.GetFileName(sourcePath));
        File.Copy(sourcePath, song);
        CopyStemsOfSameSong(hash, sourcePath, folder);
        new HSAssist.Core.Refinement.RefineFile
        {
            SongPath = song, SourcePath = Path.GetFullPath(sourcePath), AudioHash = hash, Instruments = [], AutoDetect = null,
        }.Save(Path.Combine(folder, HSAssist.Core.Refinement.RefineFile.DefaultName));
        return StartOpen(song, folder);
    }

    /// <summary>
    /// A new project from a song's bytes (Browse or drag and drop in a plain browser, which does not
    /// reveal the file's path): written straight into the new project's folder as its copy.
    /// </summary>
    public async Task<OpenJob> NewProjectFromUpload(string fileName, Stream body)
    {
        if (Job is { Finished: false }) throw new InvalidOperationException("A song is already being processed.");
        fileName = Path.GetFileName(fileName);
        if (!SongExtensions.Contains(Path.GetExtension(fileName).ToLowerInvariant()))
            throw new InvalidOperationException($"HSAssist opens {string.Join(", ", SongExtensions)} files.");
        string name = Safe(Path.GetFileNameWithoutExtension(fileName));
        string folder = Path.Combine(ProjectsRoot, name);
        for (int n = 2; Directory.Exists(folder); n++) folder = Path.Combine(ProjectsRoot, $"{name} ({n})");
        Directory.CreateDirectory(folder);
        string song = Path.Combine(folder, fileName);
        await using (var file = File.Create(song)) await body.CopyToAsync(file);
        new HSAssist.Core.Refinement.RefineFile
        {
            SongPath = song, AudioHash = ProjectSession.HashOf(song), Instruments = [], AutoDetect = null,
        }.Save(Path.Combine(folder, HSAssist.Core.Refinement.RefineFile.DefaultName));
        return StartOpen(song, folder);
    }

    /// <summary>Opens a saved project folder (its own song copy, or the original song for older projects).</summary>
    public OpenJob OpenProject(string folder)
    {
        string file = Path.Combine(folder, HSAssist.Core.Refinement.RefineFile.DefaultName);
        if (!File.Exists(file)) throw new FileNotFoundException("No project in that folder.", file);
        string song = HSAssist.Core.Refinement.RefineFile.Parse(File.ReadAllText(file)).SongPath
                      ?? throw new InvalidOperationException("The project does not say which song it belongs to.");
        return StartOpen(song, folder);
    }

    /// <summary>
    /// When the stem cache does not have this song yet but an older project of it kept WAV stems in its
    /// own folder, those are put in the cache (as FLAC), so the new project skips separation.
    /// </summary>
    private void CopyStemsOfSameSong(string hash, string sourcePath, string folder)
    {
        if (Stems.Has(hash)) return;
        foreach (string other in ProjectFolders())
        {
            if (Path.GetFullPath(other) == Path.GetFullPath(folder) || !File.Exists(Path.Combine(other, "drums.wav"))) continue;
            try
            {
                var project = HSAssist.Core.Refinement.RefineFile.Parse(File.ReadAllText(Path.Combine(other, HSAssist.Core.Refinement.RefineFile.DefaultName)));
                bool same = project.AudioHash == hash
                            || (project.AudioHash is null && project.SongPath is { } p && Path.GetFullPath(p).Equals(Path.GetFullPath(sourcePath), StringComparison.OrdinalIgnoreCase));
                string transcribed = Path.Combine(other, ProjectSession.TranscribedName);
                var kit = Directory.GetFiles(other, "kit_*.wav");
                if (!same || kit.Length < 4 || !File.Exists(transcribed)) continue;
                Stems.Save(hash, AudioFile.Read(Path.Combine(other, "drums.wav")),
                    new HSAssist.Core.Separation.StemSet(kit.ToDictionary(f => Path.GetFileNameWithoutExtension(f)["kit_".Length..], AudioFile.Read)),
                    TranscribedHitsFile.Read(transcribed));
                return;
            }
            catch (Exception e) when (e is IOException or System.Text.Json.JsonException or InvalidDataException) { }
        }
    }

    /// <summary>Every folder holding a project: new ones under projects\, and older per-song folders.</summary>
    public IEnumerable<string> ProjectFolders() =>
        new[] { ProjectsRoot, OutputRoot }.Where(Directory.Exists).SelectMany(Directory.GetDirectories)
            .Where(d => File.Exists(Path.Combine(d, HSAssist.Core.Refinement.RefineFile.DefaultName)));

    /// <summary>
    /// What a project is called: the song file's name, unless it is a generic one in an osu! beatmap folder
    /// (they all call their song audio.mp3 or audio.ogg): then the folder's, without the beatmap number in front.
    /// </summary>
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
        string? mapset = HSAssist.Osu.OsuTimingSource.MapsetName(songPath);
        string own = mapset ?? FileProjectName(songPath);
        var match = System.Text.RegularExpressions.Regex.Match(folder, @"^(.*?)( \(\d+\))?$");
        string stem = match.Groups[1].Value, suffix = match.Groups[2].Value;
        string songFolder = Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(songPath)) ?? "") ?? "";
        string[] generated =
        [
            Safe(own), Safe(FileProjectName(songPath)), Safe(Path.GetFileNameWithoutExtension(songPath)),
            Safe(songFolder), string.Concat(songFolder.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)),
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

    private static string Safe(string name)
    {
        var safe = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim().TrimEnd('.');
        return safe.Length == 0 ? "song" : safe.Length > 80 ? safe[..80] : safe;
    }

    /// <summary>Starts opening a song in the background; one at a time.</summary>
    public OpenJob StartOpen(string audioPath, string? projectFolder = null)
    {
        if (Job is { Finished: false }) throw new InvalidOperationException("A song is already being processed.");
        if (!File.Exists(audioPath)) throw new FileNotFoundException("Song not found.", audioPath);
        var job = new OpenJob(audioPath);
        Job = job;
        string folder = Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(audioPath))) ?? "song";
        string outDir = projectFolder ?? Path.Combine(OutputRoot, Safe(folder));
        _ = Task.Run(() =>
        {
            try
            {
                Session = ProjectSession.Open(audioPath, outDir, _pipeline.Value, new SyncProgress<PipelineProgress>(job.Report),
                                              Stems, CancellationToken.None);
            }
            catch (Exception ex)
            {
                job.Error = ex.Message;
            }
            finally
            {
                job.Finished = true;
            }
        });
        return job;
    }

    /// <summary>
    /// Folders samples may also be read from besides the library: the open song's own folder (osu!
    /// hitsounds live there) and the folder of every sample the user has assigned in this song.
    /// </summary>
    public IEnumerable<string> ExtraSampleFolders()
    {
        if (Session is null) return [];
        // Folders inside the library are already listed in its own order: only folders outside it
        // (the song's own, and those of samples picked from elsewhere) are added, so an auto-picked
        // library sample never pulls its folder to the top of the list or lists it twice.
        var assigned = Session.Refine.LaneSamples.Values.SelectMany(files => files)
            .Select(f => Path.GetDirectoryName(Path.GetFullPath(f))!);
        // The song's original folder (osu! hitsounds sit next to the song), never the project folder
        // itself, which holds the stems.
        string songFolder = Path.GetDirectoryName(Path.GetFullPath(Session.Refine.SourcePath ?? Session.AudioPath))!;
        string projectFolder = Path.GetFullPath(Session.OutDir);
        return assigned.Prepend(songFolder)
            .Where(folder => !Library.Contains(folder) && !Path.GetFullPath(folder).Equals(projectFolder, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }
}
