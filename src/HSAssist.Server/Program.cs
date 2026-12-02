using HSAssist.Core.Audio;
using HSAssist.Core.Inference;
using HSAssist.Core.Refinement;
using HSAssist.Core.Sounds;
using HSAssist.Server;

// HSAssist's local API and UI host. Listens on localhost only; the desktop shell (or a browser
// during development) opens the UI from wwwroot. Run: dotnet run --project src/HSAssist.Server
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(builder.Configuration["urls"] ?? "http://127.0.0.1:5290");
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.NumberHandling =
    System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals);

string repo = FindRepositoryRoot();
string library = builder.Configuration["library"] ?? @"D:\Users\Mao\Documents\Splice\Samples\packs";
builder.Services.AddSingleton(new AppState(repo, library));

var app = builder.Build();
app.UseDefaultFiles();
// index.html must be checked on every load, or the app keeps showing the previous build's UI after
// a rebuild; the build's scripts and styles have content hashes in their names, so they can be cached.
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = context => context.Context.Response.Headers.CacheControl =
        context.File.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ? "no-cache" : "public, max-age=31536000, immutable",
});

var api = app.MapGroup("/api");

api.MapGet("/status", (AppState s) => Results.Json(new
{
    gpu = Gpu.Query(),
    library = new { roots = s.Library.Roots, samples = s.Library.Entries.Count },
    open = s.Session is not null,
}));

api.MapPost("/open", (AppState s, OpenRequest request) =>
{
    try { s.StartOpen(request.Path); return Results.Json(JobView(s.Job!)); }
    catch (Exception ex) when (ex is InvalidOperationException or FileNotFoundException) { return Results.BadRequest(new { error = ex.Message }); }
});

api.MapGet("/job", (AppState s) => s.Job is null ? Results.NoContent() : Results.Json(JobView(s.Job)));

api.MapGet("/project", (AppState s) => s.Session is null ? Results.NotFound() : Results.Json(ProjectView(s.Session)));

api.MapPut("/sections", (AppState s, List<SectionEntry> sections) => Mutate(s, p => p.SetSections(sections)));
api.MapPut("/sections/{index:int}/samples/{lane}", (AppState s, int index, string lane, SamplesRequest request) =>
    Mutate(s, p => p.SetSamples(index, lane, request.Files)));
api.MapPut("/sections/{index:int}/thresholds/{lane}", (AppState s, int index, string lane, ThresholdRequest request) =>
    Mutate(s, p => p.SetThreshold(index, lane, request.Threshold)));
api.MapPost("/hits/add", (AppState s, HitRequest request) => Mutate(s, p => p.AddHit(request.Lane, request.Time)));
api.MapPost("/hits/reject", (AppState s, HitRequest request) => Mutate(s, p => p.RejectHit(request.Lane, request.Time)));
api.MapPost("/export", (AppState s) => s.Session is null ? Results.NotFound() : Results.Json(new { path = s.Session.ExportMidi() }));
api.MapPost("/export/mp3", (AppState s, Mp3Request request) =>
{
    if (s.Session is null) return Results.NotFound();
    if (!Enum.TryParse<MixMode>(request.Mode, ignoreCase: true, out var mode))
        return Results.BadRequest(new { error = $"Unknown mode '{request.Mode}'." });
    var levels = new MixLevels(Math.Clamp(request.Song, 0, 4), Math.Clamp(request.Drums, 0, 4),
                               request.Lanes?.ToDictionary(x => x.Key, x => Math.Clamp(x.Value, 0, 4), StringComparer.OrdinalIgnoreCase),
                               (request.Muted ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase));
    var (path, limited) = s.Session.ExportMp3(mode, levels);
    return Results.Json(new { path, limitedDb = Math.Round(limited, 1) });
});

// ---- Sound groups ------------------------------------------------------------------------

api.MapGet("/sounds", (AppState s) => s.Session is null ? Results.NotFound() : Results.Json(SoundsView(s.Session, s.Session.EnsureSounds(s.SampleShapes()))));
api.MapPost("/sounds/{id:int}/split", (AppState s, int id) => ChangeSounds(s, b => b.Split(id)));
api.MapPost("/sounds/{id:int}/merge", (AppState s, int id, MergeRequest request) => ChangeSounds(s, b => b.Merge(id, request.Other)));
api.MapPut("/sounds/{id:int}/lanes", (AppState s, int id, LanesRequest request) => ChangeSounds(s, b => b.SetLanes(id, request.Lanes)));
api.MapPut("/sounds/{id:int}/sample", (AppState s, int id, SampleRequest request) => ChangeSounds(s, b => b.SetSample(id, request.Path)));
api.MapGet("/sounds/{id:int}/rank", (AppState s, int id) =>
{
    if (s.Session?.Sounds is not { } board) return Results.NotFound();
    var group = board.Group(id);
    var target = board.Shapes[board.Medoid(group)];
    return Results.Json(SampleShapes.Rank(target, s.SampleShapes(), 12)
        .Select(r => new { path = r.Sample.Path, name = Path.GetFileNameWithoutExtension(r.Sample.Path), seconds = Math.Round(r.Sample.Seconds, 3), distance = Math.Round(r.Distance, 3) }));
});

api.MapGet("/audio/{name}", (AppState s, string name) =>
{
    var p = s.Session;
    if (p is null) return Results.NotFound();
    // Audio is written once per song to the output folder and served as a file (seekable, cacheable).
    string? file = name switch
    {
        "song" => Cached(p, "song_decoded.wav", () => p.Mix),
        "nodrums" => Cached(p, "song_without_drums.wav", () => Subtract(p.Mix, p.Drums)),
        "drums" => Path.Combine(p.OutDir, "drums.wav"),
        _ when name.StartsWith("kit_") && p.Kit.Contains(name[4..]) => Path.Combine(p.OutDir, $"{name}.wav"),
        _ => null,
    };
    return file is not null && File.Exists(file) ? Results.File(file, "audio/wav", enableRangeProcessing: true) : Results.NotFound();
});

api.MapGet("/waveform", (AppState s, int bins) =>
{
    if (s.Session is null) return Results.NotFound();
    var mono = s.Session.Mix.ToMono();
    bins = Math.Clamp(bins, 100, 20000);
    var min = new float[bins];
    var max = new float[bins];
    for (int b = 0; b < bins; b++)
    {
        int from = (int)((long)mono.Length * b / bins), to = (int)((long)mono.Length * (b + 1) / bins);
        for (int i = from; i < to; i++) { min[b] = Math.Min(min[b], mono[i]); max[b] = Math.Max(max[b], mono[i]); }
    }
    return Results.Json(new { min, max, duration = s.Session.Mix.DurationSeconds });
});

api.MapGet("/library", (AppState s, string? q) => Results.Json(s.Library.Search(q, s.ExtraSampleFolders())));

api.MapGet("/sample", (AppState s, string path) =>
    s.Library.IsAllowed(path, s.ExtraSampleFolders()) && File.Exists(path)
        ? Results.File(Path.GetFullPath(path), "audio/wav")
        : Results.NotFound());

app.Run();

static IResult Mutate(AppState state, Action<ProjectSession> change)
{
    if (state.Session is null) return Results.NotFound();
    try
    {
        change(state.Session);
        return Results.Json(ProjectView(state.Session));
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FileNotFoundException or InvalidDataException)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
}

static IResult ChangeSounds(AppState state, Action<SoundBoard> change)
{
    if (state.Session is null) return Results.NotFound();
    try
    {
        state.Session.ChangeSounds(change, state.SampleShapes());
        return Results.Json(new { sounds = SoundsView(state.Session, state.Session.Sounds!), project = ProjectView(state.Session) });
    }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
}

static object SoundsView(ProjectSession p, SoundBoard board) => new
{
    clipTimes = board.File.ClipTimes,
    clipLevels = board.File.ClipLevels,
    lanes = SampleRefinement.LaneNames.Append(SoundBoard.Ignore),
    groups = board.File.Groups.Select(g => new
    {
        g.Id, clips = g.Clips, g.Lanes, g.Sample, g.SampleAuto, g.Unsorted,
        medoid = g.Clips.Count > 0 ? board.Medoid(g) : -1,
        // Which of v1's lanes sit on this group's clips, as a hint for naming it.
        hint = g.Clips.SelectMany(c => p.V1Hits.Where(h => Math.Abs(h.Time - board.File.ClipTimes[c]) <= 0.03)
                                               .Select(h => SampleRefinement.SampleLaneOf(h.Lane)).Distinct())
            .GroupBy(l => l).OrderByDescending(x => x.Count())
            .Select(x => new { lane = x.Key, share = Math.Round((double)x.Count() / g.Clips.Count, 2) }).Take(3),
    }),
};

static object JobView(OpenJob job) => new { job.AudioPath, stages = job.Stages, job.Finished, job.Error, job.Seconds };

static object ProjectView(ProjectSession p) => new
{
    song = new { path = p.AudioPath, name = Path.GetFileNameWithoutExtension(p.AudioPath), folder = Path.GetFileName(Path.GetDirectoryName(p.AudioPath)), duration = p.Mix.DurationSeconds, p.OutDir },
    grid = new { beatsPerBar = p.Grid.BeatsPerBar, beatTimes = p.Grid.BeatTimes },
    sections = p.Refine.Sections,
    plan = p.Plan().Select(x => new { x.Name, start = Math.Max(0, x.Start), end = Math.Min(p.Mix.DurationSeconds, x.End) }),
    corrections = p.Refine.Corrections,
    lanes = SampleRefinement.LaneNames,
    hits = p.Hits.Select(h => new
    {
        lane = h.Lane.ToString(),
        sampleLane = SampleRefinement.SampleLaneOf(h.Lane),
        time = h.Time,
        output = h.OutputTime,
        velocity = h.Velocity,
        confidence = h.Confidence,
        flag = h.Flag,
        sample = h.Sample,
    }),
};

static string Cached(ProjectSession p, string fileName, Func<AudioBuffer> make)
{
    string path = Path.Combine(p.OutDir, fileName);
    lock (p)
    {
        if (!File.Exists(path) || File.GetLastWriteTimeUtc(path) < File.GetLastWriteTimeUtc(p.AudioPath))
            AudioFile.WriteWav(path, make());
    }
    return path;
}

static AudioBuffer Subtract(AudioBuffer mix, AudioBuffer drums)
{
    var stereo = mix.ToStereo();
    var d = drums.ToStereo();
    return new AudioBuffer(stereo.SampleRate, stereo.Channels.Select((ch, c) =>
        ch.Select((v, i) => i < d.Length ? v - d.Channels[c][i] : v).ToArray()).ToArray());
}

static string FindRepositoryRoot()
{
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        if (File.Exists(Path.Combine(dir.FullName, "HSAssist.sln"))) return dir.FullName;
    return Directory.GetCurrentDirectory();
}

record OpenRequest(string Path);
record SamplesRequest(List<string> Files);
record ThresholdRequest(double? Threshold);
record HitRequest(string Lane, double Time);
record MergeRequest(int Other);
record LanesRequest(List<string> Lanes);
record SampleRequest(string? Path);
record Mp3Request(string Mode, double Song = 1, double Drums = 1, Dictionary<string, double>? Lanes = null, List<string>? Muted = null);
