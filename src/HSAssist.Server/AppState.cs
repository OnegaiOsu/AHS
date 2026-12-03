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

    public AppState(string repositoryRoot, IReadOnlyList<string> libraryRoots)
    {
        RepositoryRoot = repositoryRoot;
        OutputRoot = Path.Combine(repositoryRoot, "out", "app");
        NativeLibrarySetup.AddGpuLibraryFolders();
        var catalog = new ModelCatalog(Path.Combine(repositoryRoot, "models"), new OnnxSessionFactory(InferenceDevice.Cuda));
        _pipeline = new Lazy<DrumPipeline>(() => new DrumPipeline(catalog,
            new DrumPipelineOptions(new Dictionary<string, double> { [ModelCatalog.HtDemucsDrums] = 1, [ModelCatalog.BsRoformerSw] = 1 }),
            catalog.CreateTranscriber(ModelCatalog.AdtofKitTranscriber)));
        Library = new SampleLibrary(libraryRoots);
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
                Session = ProjectSession.Open(audioPath, outDir, _pipeline.Value, new SyncProgress<PipelineProgress>(job.Report),
                                              Candidates, CancellationToken.None);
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
                maxSeconds: CymbalMaxSeconds, cachePath: Path.Combine(OutputRoot, "sample_shapes.json"));
    }

    public IEnumerable<string> ExtraSampleFolders()
    {
        if (Session is null) return [];
        // Folders inside the library are already listed in its own order: only folders outside it
        // (the song's own, and those of samples picked from elsewhere) are added, so an auto-picked
        // library sample never pulls its folder to the top of the list or lists it twice.
        var assigned = Session.Refine.LaneSamples.Values.SelectMany(files => files)
            .Concat(Session.Sounds?.File.Groups.Select(g => g.Sample).OfType<string>() ?? [])
            .Select(f => Path.GetDirectoryName(Path.GetFullPath(f))!);
        return assigned.Prepend(Path.GetDirectoryName(Path.GetFullPath(Session.AudioPath))!)
            .Where(folder => !Library.Contains(folder))
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly Dictionary<string, string[]> LaneTags = new(StringComparer.OrdinalIgnoreCase)
    {
        ["kick"] = ["kick"], ["snare"] = ["snare"], ["clap"] = ["clap"], ["hat"] = ["hat"], ["openhat"] = ["openhat"],
        ["tom"] = ["tom"], ["crash"] = ["crash"], ["ride"] = ["ride"],
    };
    /// <summary>One-shots are up to 1 s; crashes, rides and open hats ring longer, so theirs may be up to 4 s.</summary>
    private const double OneShotMaxSeconds = 1.0, CymbalMaxSeconds = 4.0;
    private static readonly HashSet<string> Cymbals = new(StringComparer.OrdinalIgnoreCase) { "crash", "ride", "openhat" };
    private static readonly string[] DrumTags = ["kick", "snare", "clap", "hat", "openhat", "tom", "crash", "ride", "perc"];
    private readonly Dictionary<string, IReadOnlyList<HSAssist.Core.Sounds.SampleShape>> _candidates = new();

    /// <summary>
    /// The one-shots a sound may be matched to: those tagged (by file and folder name) for its lanes;
    /// with no lanes, or none tagged so, any drum one-shot; only if the library has no tagged drums,
    /// every one-shot. This keeps bass hits, vocal chops and fills out of the automatic picks.
    /// </summary>
    public IReadOnlyList<HSAssist.Core.Sounds.SampleShape> Candidates(IReadOnlyList<string> lanes)
    {
        string key = string.Join('+', lanes.Select(l => l.ToLowerInvariant()).Order());
        lock (_candidates)
        {
            if (_candidates.TryGetValue(key, out var cached)) return cached;
            double maxSeconds = lanes.Count > 0 && lanes.All(Cymbals.Contains) ? CymbalMaxSeconds : OneShotMaxSeconds;
            var shapes = SampleShapes().Where(s => s.Seconds <= maxSeconds).ToList();
            var tags = Library.Entries.ToDictionary(e => e.Path, e => e.Tags, StringComparer.OrdinalIgnoreCase);
            List<HSAssist.Core.Sounds.SampleShape> With(IEnumerable<string> wanted)
            {
                var set = wanted.ToHashSet();
                return shapes.Where(s => tags.TryGetValue(s.Path, out var t) && !t.Contains("loop") && t.Any(set.Contains)).ToList();
            }
            var forLanes = With(lanes.SelectMany(l => LaneTags.GetValueOrDefault(l, [])));
            var result = forLanes.Count > 0 ? forLanes : With(DrumTags) is { Count: > 0 } drums ? drums : shapes;
            return _candidates[key] = result;
        }
    }
}
