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
// The sample library: every WAV under these folders (read only). Set "library" on the command line
// (--library "D:\a;E:\b"), as an environment variable, or in appsettings.json; ';' separates folders.
// Sample folders: the Settings dialog's (read at start), else the command line's, else the default library.
var appSettings = AppSettings.Load();
string library = appSettings.SampleFolders.Count > 0 ? string.Join(';', appSettings.SampleFolders)
    : builder.Configuration["library"] ?? @"D:\Users\Mao\Documents\Splice\Samples";
builder.Services.AddSingleton(new AppState(repo, library.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));
builder.Services.AddSingleton<PluginService>();
builder.Services.AddSingleton<HSAssist.Server.Playback.NativeEngine>();   // arrangement playback on WASAPI or ASIO      // the plug-in host and scan (VST3 steps)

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
api.MapOsu();
api.MapTiming();
api.MapAutomation();
api.MapClips();
api.MapProjectFiles();
AppSettings.MapSettings(api);
api.MapPlugins();
api.MapChains();
api.MapMidi();
HSAssist.Server.Playback.EngineEndpoints.MapEngine(api);
HSAssist.Server.Playback.LiveCompare.MapCompare(api);

api.MapGet("/status", (AppState s) => Results.Json(new
{
    gpu = Gpu.Query(),
    library = new { roots = s.Library.Roots, samples = s.Library.Entries.Count, duplicates = s.Library.Duplicates, indexSeconds = Math.Round(s.Library.IndexSeconds, 2) },
    open = s.Session is not null,
}));

api.MapPost("/open", (AppState s, OpenRequest request) =>
{
    try { s.StartOpen(request.Path); return Results.Json(JobView(s.Job!)); }
    catch (Exception ex) when (ex is InvalidOperationException or FileNotFoundException) { return Results.BadRequest(new { error = ex.Message }); }
});

api.MapPost("/projects/new", (AppState s, OpenRequest request) =>
{
    try { var job = s.NewProject(request.Path); return Results.Json(JobView(job)); }
    catch (Exception ex) when (ex is InvalidOperationException or FileNotFoundException or IOException or UnauthorizedAccessException)
    { return Results.BadRequest(new { error = ex.Message }); }
});
api.MapPost("/projects/upload", async (AppState s, HttpRequest http, string name) =>
{
    try { var job = await s.NewProjectFromUpload(name, http.Body); return Results.Json(JobView(job)); }
    catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
    { return Results.BadRequest(new { error = ex.Message }); }
});
api.MapPost("/projects/open", (AppState s, ProjectRequest request) =>
{
    try { return Results.Json(JobView(s.OpenProject(request.Folder))); }
    catch (Exception ex) when (ex is InvalidOperationException or FileNotFoundException or IOException)
    { return Results.BadRequest(new { error = ex.Message }); }
});
api.MapPost("/instruments/{type}", (AppState s, string type) => Mutate(s, p => p.AddInstrument(type)));
api.MapPost("/instruments", (AppState s, InstrumentRequest request) => Mutate(s, p => p.AddInstrument(request.Type ?? ProjectSession.Perc, request.Name, request.Note)));
api.MapPost("/instruments/{id}/duplicate", (AppState s, string id) => Mutate(s, p => p.DuplicateInstrument(id)));
api.MapPut("/instruments/{id}", (AppState s, string id, InstrumentRequest request) => Mutate(s, p => p.SetInstrument(id, request.Name, request.Note)));
api.MapDelete("/instruments/{lane}", (AppState s, string lane) => Mutate(s, p => p.RemoveInstrument(lane)));
api.MapPut("/autodetect", (AppState s, AutoDetectRequest request) => Mutate(s, p => p.SetAutoDetect(request.On)));
api.MapPut("/lanes/{lane}/detect", (AppState s, string lane, AutoDetectRequest request) => Mutate(s, p => p.SetLaneDetect(lane, request.On)));
api.MapPost("/hits/confirm", (AppState s, HitRequest request) => Mutate(s, p => p.ConfirmHit(request.Lane, request.Time)));
api.MapPost("/hits/confirm-window", (AppState s, AutofillRequest request) => Mutate(s, p => p.ConfirmWindow(request.Start, request.End, request.Lane)));
// Shows an exported file in File Explorer (only files inside the app's output folder).
api.MapPost("/reveal", (AppState s, OpenRequest request) =>
{
    string full = Path.GetFullPath(request.Path);
    if (!full.StartsWith(Path.GetFullPath(s.OutputRoot), StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) return Results.NotFound();
    System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{full}\"");
    return Results.NoContent();
});

api.MapGet("/job", (AppState s) => s.Job is null ? Results.NoContent() : Results.Json(JobView(s.Job)));

api.MapGet("/project", (AppState s) => s.Session is null ? Results.NotFound() : Results.Json(ProjectView(s.Session)));

api.MapPut("/sections", (AppState s, List<SectionEntry> sections) => Mutate(s, p => p.SetSections(sections)));
api.MapPut("/lanes/{lane}/samples", (AppState s, string lane, SamplesRequest request) => Mutate(s, p => p.SetLaneSamples(lane, request.Files)));
api.MapGet("/lanes/{lane}/rank", (AppState s, string lane) => s.Session is null ? Results.NotFound() :
    Results.Json(s.Session.RankForLane(lane, 40).Select(r => new
    {
        path = r.Sample.Path, name = Path.GetFileNameWithoutExtension(r.Sample.Path), seconds = Math.Round(r.Sample.Seconds, 3),
        distance = Math.Round(r.Distance, 3),
    })));
api.MapPost("/autofill", (AppState s, AutofillRequest request) =>
{
    if (s.Session is null) return Results.NotFound();
    try
    {
        var result = s.Session.AutofillFrom(request.Start, request.End, request.Lane);
        return Results.Json(new
        {
            project = ProjectView(s.Session),
            report = new { result.Lanes, result.Examples, result.Attacks, result.Unknown, perLane = result.PerLane },
        });
    }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
});
api.MapPost("/undo", (AppState s) => Mutate(s, p => p.Undo()));
api.MapPost("/redo", (AppState s) => Mutate(s, p => p.Redo()));
api.MapPut("/levels", (AppState s, Dictionary<string, double> levels) =>
{
    if (s.Session is null) return Results.NotFound();
    s.Session.SetLevels(levels);
    return Results.NoContent();
});
// Saved projects, most recently changed first.
api.MapGet("/projects", (AppState s) => Results.Json(
    s.ProjectFolders()
        .Select(dir =>
        {
            string file = Path.Combine(dir, RefineFile.DefaultName);
            try { return (Folder: dir, File: file, Project: RefineFile.Parse(File.ReadAllText(file))); }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or InvalidDataException) { return (Folder: dir, File: file, Project: (RefineFile?)null); }
        })
        .Where(x => x.Project?.SongPath is { } song && File.Exists(song))
        .OrderByDescending(x => File.GetLastWriteTimeUtc(x.File))
        .Select(x => new
        {
            folder = x.Folder, song = x.Project!.SongPath,
            // Projects of osu! songs show "Artist - Title - Mapper" unless their folder was renamed by hand.
            name = AppState.DisplayName(x.Folder, x.Project.SourcePath ?? x.Project.SongPath),
            source = x.Project.SourcePath, instruments = x.Project.InstrumentLanes?.Select(l => l.Id).ToList() ?? x.Project.Instruments,
            saved = File.GetLastWriteTimeUtc(x.File),
        })));
api.MapPost("/hits/add", (AppState s, HitRequest request) => Mutate(s, p => p.AddHit(request.Lane, request.Time)));
api.MapPost("/hits/reject", (AppState s, HitRequest request) => Mutate(s, p => p.RejectHit(request.Lane, request.Time)));
api.MapPost("/hits/move", (AppState s, MoveRequest request) => Mutate(s, p => p.MoveHit(request.Lane, request.From, request.To)));
api.MapPost("/hits/add-many", (AppState s, AddHitsRequest request) => Mutate(s, p => p.AddHits(request.Lane, request.Times)));
// Copy and paste (Ctrl+C/X/V/D, Delete) over a time selection, one undo step each.
api.MapPost("/hits/paste", (AppState s, PasteRequest request) => Mutate(s, p => p.PasteHits(request.Lanes, request.Start, request.End, request.FromStart, request.FromEnd)));
api.MapPost("/hits/delete-range", (AppState s, RangeRequest request) => Mutate(s, p => p.DeleteHits(request.Lanes, request.Start, request.End)));
api.MapPost("/hits/quantise", (AppState s, QuantiseRequest request) => Mutate(s, p => p.QuantiseHits(request.Lane, request.Start, request.End, request.Division)));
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

api.MapGet("/sounds", (AppState s) => s.Session is null ? Results.NotFound() : Results.Json(SoundsView(s.Session, s.Session.EnsureSounds())));
api.MapPost("/sounds/{id:int}/split", (AppState s, int id) => ChangeSounds(s, "Split a sound group", b => b.Split(id)));
api.MapPost("/sounds/{id:int}/merge", (AppState s, int id, MergeRequest request) => ChangeSounds(s, "Merge sound groups", b => b.Merge(id, request.Other)));
api.MapPut("/sounds/{id:int}/lanes", (AppState s, int id, LanesRequest request) => ChangeSounds(s, "Name a sound group", b => b.SetLanes(id, request.Lanes)));
api.MapPut("/sounds/{id:int}/sample", (AppState s, int id, SampleRequest request) => ChangeSounds(s, "Pick a sound group's sample", b => b.SetSample(id, request.Path)));
// The editor's pick for a lane whose hits come from sound groups: every group named for it plays it.
api.MapPut("/lanes/{lane}/group-samples", (AppState s, string lane, SampleRequest request) =>
    ChangeSounds(s, $"Pick {lane} sample", b =>
    {
        foreach (var group in s.Session!.GroupsFor(lane).ToList()) b.SetSample(group.Id, request.Path);
    }));
api.MapGet("/sounds/{id:int}/rank", (AppState s, int id) =>
{
    if (s.Session?.Sounds is not { } board) return Results.NotFound();
    var group = board.Group(id);
    var target = board.Shapes[board.Medoid(group)];
    return Results.Json(SampleShapes.Rank(target, s.Candidates(group.Lanes), 40)
        .Select(r => new { path = r.Sample.Path, name = Path.GetFileNameWithoutExtension(r.Sample.Path), seconds = Math.Round(r.Sample.Seconds, 3), distance = Math.Round(r.Distance, 3) }));
});

api.MapGet("/audio/{name}", (AppState s, string name, HttpResponse response) =>
{
    var p = s.Session;
    if (p is null) return Results.NotFound();
    // Audio is written once per song (24-bit FLAC in the shared stem cache) and served as a file; the
    // player multiplies it by X-Audio-Gain, which restores stems that peaked over full scale.
    if (p.PlaybackAudio(name) is not { } audio || !File.Exists(audio.Path)) return Results.NotFound();
    response.Headers["X-Audio-Gain"] = audio.Gain.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
    // Every project serves its song under the same URL: without this the browser may reuse the last
    // project's file (an old file's Last-Modified makes it cacheable by heuristic).
    response.Headers.CacheControl = "no-store";
    return Results.File(audio.Path, audio.Path.EndsWith(".flac", StringComparison.OrdinalIgnoreCase) ? "audio/flac" : "audio/wav",
                        enableRangeProcessing: true);
});

api.MapGet("/waveform", (AppState s, int bins, string? name) =>
{
    if (s.Session is null) return Results.NotFound();
    // The song by default; "drums" or "kit_<stem>" for the separated stems (the arrangement's audio tracks).
    var audio = name switch
    {
        null or "" or "song" => s.Session.Mix,
        "drums" => s.Session.Drums,
        _ when name.StartsWith("kit_", StringComparison.Ordinal) && s.Session.Kit.Names.Contains(name[4..]) => s.Session.Kit[name[4..]],
        _ => null,
    };
    if (audio is null) return Results.NotFound();
    var mono = audio.ToMono();
    bins = Math.Clamp(bins, 100, 20000);
    var min = new float[bins];
    var max = new float[bins];
    for (int b = 0; b < bins; b++)
    {
        int from = (int)((long)mono.Length * b / bins), to = (int)((long)mono.Length * (b + 1) / bins);
        for (int i = from; i < to; i++) { min[b] = Math.Min(min[b], mono[i]); max[b] = Math.Max(max[b], mono[i]); }
    }
    return Results.Json(new { min, max, duration = audio.DurationSeconds });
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

static IResult ChangeSounds(AppState state, string label, Action<SoundBoard> change)
{
    if (state.Session is null) return Results.NotFound();
    try
    {
        state.Session.ChangeSounds(label, change);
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
    song = new { path = p.AudioPath, name = Path.GetFileNameWithoutExtension(p.AudioPath), folder = AppState.DisplayName(p.OutDir, p.Refine.SourcePath ?? p.AudioPath), duration = p.Mix.DurationSeconds, p.OutDir },
    grid = new { beatsPerBar = p.Grid.BeatsPerBar, beatTimes = p.Grid.BeatTimes },
    sections = p.Refine.Sections,
    plan = p.Plan().Select(x => new { x.Name, start = Math.Max(0, x.Start), end = Math.Min(p.Mix.DurationSeconds, x.End) }),
    corrections = p.Refine.Corrections,
    lanes = SampleRefinement.LaneNames,
    laneSamples = p.Instruments.ToDictionary(lane => lane, lane =>
    {
        var (files, auto) = p.LaneSamples(lane);
        return new { files, auto };
    }),
    // Lanes whose hits come from sound groups, and those groups: their samples are picked per group.
    soundLanes = p.Instruments.ToDictionary(lane => lane, lane => p.GroupsFor(lane).Select(g => new { g.Id, g.Sample, g.SampleAuto }).ToList()),
    history = new { undo = p.UndoLabel, redo = p.RedoLabel },
    instruments = p.Lanes.Select(l => new { l.Id, l.Type, l.Name, l.Note }),
    autoDetect = p.Refine.Instruments is null ? true : p.Refine.AutoDetect,
    detect = p.Instruments.ToDictionary(lane => lane, lane => p.LaneDetect(lane)),
    detectedCounts = p.Instruments.ToDictionary(lane => lane, p.DetectedCount),
    detectedByType = SampleRefinement.LaneNames.ToDictionary(lane => lane, lane => p.V1Hits.Count(h => SampleRefinement.SampleLaneOf(h.Lane) == lane)),
    stems = p.Kit.Names,
    source = p.Refine.SourcePath,
    autofills = p.Refine.Autofills.Select(a => new { a.Start, a.End, a.Lanes, hits = a.Hits.Count }),
    levels = p.Refine.Levels,
    hits = p.Hits.Select(h => new
    {
        lane = h.Lane.ToString(),
        sampleLane = h.Instrument ?? SampleRefinement.SampleLaneOf(h.Lane),
        time = h.Time,
        output = h.OutputTime,
        velocity = h.Velocity,
        confidence = h.Confidence,
        flag = h.Flag,
        sample = h.Sample,
        silent = h.Silent,
        confirmed = h.Confirmed,
    }),
};

static string FindRepositoryRoot()
{
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        if (File.Exists(Path.Combine(dir.FullName, "HSAssist.sln"))) return dir.FullName;
    return Directory.GetCurrentDirectory();
}

record OpenRequest(string Path);
record SamplesRequest(List<string> Files);
record HitRequest(string Lane, double Time);
record MergeRequest(int Other);
record LanesRequest(List<string> Lanes);
record SampleRequest(string? Path);
record AutofillRequest(double Start, double End, string? Lane = null);
record MoveRequest(string Lane, double From, double To);
record QuantiseRequest(string Lane, double Start, double End, int Division);
record PasteRequest(Dictionary<string, List<double>> Lanes, double Start, double End, double? FromStart = null, double? FromEnd = null);
record RangeRequest(List<string> Lanes, double Start, double End);
record AddHitsRequest(string Lane, List<double> Times);
record ProjectRequest(string Folder);
record AutoDetectRequest(bool On);
record InstrumentRequest(string? Type, string? Name, int? Note);
record Mp3Request(string Mode, double Song = 1, double Drums = 1, Dictionary<string, double>? Lanes = null, List<string>? Muted = null);
