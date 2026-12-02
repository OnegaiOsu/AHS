using System.Diagnostics;
using HSAssist.Core;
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

    public AppState(string repositoryRoot, string libraryRoot)
    {
        RepositoryRoot = repositoryRoot;
        OutputRoot = Path.Combine(repositoryRoot, "out", "app");
        NativeLibrarySetup.AddGpuLibraryFolders();
        var catalog = new ModelCatalog(Path.Combine(repositoryRoot, "models"), new OnnxSessionFactory(InferenceDevice.Cuda));
        _pipeline = new Lazy<DrumPipeline>(() => new DrumPipeline(catalog,
            new DrumPipelineOptions(new Dictionary<string, double> { [ModelCatalog.HtDemucsDrums] = 1, [ModelCatalog.BsRoformerSw] = 1 }),
            catalog.CreateTranscriber(ModelCatalog.AdtofKitTranscriber)));
        Library = new SampleLibrary([libraryRoot]);
    }

    public string RepositoryRoot { get; }
    public string OutputRoot { get; }
    public SampleLibrary Library { get; }
    public ProjectSession? Session { get; private set; }
    public OpenJob? Job { get; private set; }

    /// <summary>Starts opening a song in the background; one at a time.</summary>
    public OpenJob StartOpen(string audioPath)
    {
        if (Job is { Finished: false }) throw new InvalidOperationException("A song is already being processed.");
        if (!File.Exists(audioPath)) throw new FileNotFoundException("Song not found.", audioPath);
        var job = new OpenJob(audioPath);
        Job = job;
        string folder = Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(audioPath))) ?? "song";
        string outDir = Path.Combine(OutputRoot, string.Concat(folder.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)));
        _ = Task.Run(() =>
        {
            try
            {
                Session = ProjectSession.Open(audioPath, outDir, _pipeline.Value, new SyncProgress<PipelineProgress>(job.Report), CancellationToken.None);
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
    private List<HSAssist.Core.Sounds.SampleShape>? _sampleShapes;

    /// <summary>The library's one-shots (up to 1 s) described for ranking; built once (cached on disk).</summary>
    public IReadOnlyList<HSAssist.Core.Sounds.SampleShape> SampleShapes()
    {
        lock (this)
            return _sampleShapes ??= HSAssist.Core.Sounds.SampleShapes.Index(Library.Entries.Select(e => e.Path),
                cachePath: Path.Combine(OutputRoot, "sample_shapes.json"));
    }

    public IEnumerable<string> ExtraSampleFolders()
    {
        if (Session is null) return [];
        var assigned = (Session.Refine.Sections ?? []).SelectMany(s => s.Samples.Values).SelectMany(files => files)
            .Concat(Session.Sounds?.File.Groups.Select(g => g.Sample).OfType<string>() ?? [])
            .Select(f => Path.GetDirectoryName(Path.GetFullPath(f))!);
        return assigned.Prepend(Path.GetDirectoryName(Path.GetFullPath(Session.AudioPath))!).Distinct(StringComparer.OrdinalIgnoreCase);
    }
}
