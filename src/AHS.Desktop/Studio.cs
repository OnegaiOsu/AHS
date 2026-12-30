using Avalonia.Threading;
using AHS.Server;
using AHS.Server.Playback;

namespace AHS.Desktop;

/// <summary>
/// The app's model: the project state, the plug-in service and the live engine (the same classes the
/// web server used, called directly), plus what the screens show: the open project, the opening job,
/// and the engine's status, polled off the UI thread. Every event is raised on the UI thread.
/// </summary>
public sealed class Studio : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private volatile EngineStatus? _status;

    public Studio() : this(AHS.Core.Platform.AppPaths.Resolve(), new PluginService()) { }

    /// <summary>With folders and a plug-in host of its own (the tests).</summary>
    internal Studio(AHS.Core.Platform.AppPaths paths, PluginService plugins)
    {
        var settings = AppSettings.Load();
        var library = settings.SampleFolders;
        State = new AppState(paths, library);
        Plugins = plugins;
        Engine = new NativeEngine(Plugins);
        Parameters = new ParameterShelf(this);
        Midi = new Midi.MidiStore(this);
        Midi.Changed += SyncPlayback;       // a note edited while playing is heard at once
        History = new ProjectHistory(this);
        Plugins.Settings.Write = History.Keep;
        Plugins.Settings.Refused += (folder, lane, device) =>
        {
            if (Project is { } p && p.OutDir == folder) Say($"{DeviceName(p, lane, device)} gives no settings. The last saved ones stay.");
        };
        Plugins.Settings.Failed += SayNotSaved;
        ChainEndpoints.NotSaved += DevicesNotSaved;
        Updates = new Updater(this);
        Downloads = new PackDownloads(this);
        Plugins.Crashed += Crashed;
        Plugins.Slow += slow => Dispatcher.UIThread.Post(() => { SlowPlugin = slow; SlowChanged?.Invoke(); });
        Engine.Failed += failed =>
        {
            if (Project is { } p) Say(string.Join(" ", failed.Select(x => $"{DeviceName(p, x.Lane, x.Device)} {x.Why.TrimEnd('.')}.")) + (failed.Count == 1 ? " Playing without it." : " Playing without them."));
        };
        Engine.LeftOut.Changed += () => Dispatcher.UIThread.Post(() => DevicesChanged?.Invoke());
        Start(() => Task.Run(PollEngine));
        _packing = new Thread(PackSounds) { IsBackground = true, Name = "sound packing", Priority = ThreadPriority.BelowNormal };
        _packing.Start();
    }

    private readonly Thread _packing;

    /// <summary>Nothing plays, is exported or rendered.</summary>
    private bool Idle => Job is null && !PlayingOrStarting && !Engine.RendersNote;

    /// <summary>Makes a project an earlier version rendered sounds for smaller, once it has been open for a while and whenever nothing else goes on.</summary>
    private void PackSounds()
    {
        ProjectSession? last = null;
        bool done = false;
        while (!_stop.Token.WaitHandle.WaitOne(PackEvery))
        {
            var p = Project;
            if (p != last) (last, done) = (p, false);
            else if (p is not null && !done && Idle)
                try { done = SoundPacker.Pack(p, () => Idle && Project == p, _stop.Token).Through; }
                // The sounds are fine as they are: not worth a word to the user, and never the end of the app.
                catch (Exception e)
                {
                    done = true;
                    if (e is not (IOException or UnauthorizedAccessException)) App.NoteCrash($"Rendered sounds were not packed. {e}");
                }
        }
    }

    /// <summary>How often it looks whether there is something to pack, and time for it.</summary>
    internal static TimeSpan PackEvery { get; set; } = TimeSpan.FromSeconds(15);

    private void SayNotSaved(string? why) => Say(why is null ? "Plug-in settings saved." : $"Plug-in settings not saved yet: {why}", info: why is null);
    private void DevicesNotSaved(string file, string? why)
    {
        string folder = Path.GetDirectoryName(file)!;
        if (why is null) _notWritten.TryRemove(folder, out _); else _notWritten[folder] = true;
        SayNotSaved(why);
    }
    /// <summary>The projects (their folders) whose file of the devices can't be written now.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _notWritten = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What plug-ins are there, or which of them playback goes without, is other than before: the heads and cards show it (on the UI thread).</summary>
    public event Action? DevicesChanged;

    /// <summary>The plug-in that takes long just now, and for how long already (null: none does).</summary>
    public AHS.Plugins.PluginSlow? SlowPlugin { get; private set; }
    public event Action? SlowChanged;

    /// <summary>"Serum 2 (Lead) has been loading for 40 s."</summary>
    internal string SlowText(AHS.Plugins.PluginSlow s) =>
        $"{s.Name}{(s.Lane.Length > 0 ? $" ({NameOf(s.Lane)})" : "")} has been {AHS.Plugins.PluginSlow.Doing(s.Step)} for {s.Seconds} s.{(s.Answers ? " It may be asking something in a window of its own." : "")}";

    /// <summary>What a click on "Stop it" does with that plug-in.</summary>
    internal string StopsSlow =>
        // On no track: it is loaded for a sound of the export, which there is none of without it.
        SlowPlugin is { Lane: "" } && Job is not null ? "Ends the export"
            : SlowPlugin is { } slow && AHS.Plugins.PluginSlow.Loads(slow.Step) ? "Stop waiting and play without it" : "Stop waiting. Plug-ins reload with their last saved settings";

    /// <summary>The user does not wait any longer for that plug-in: its process ends, and the rest comes back; without it, if it was being loaded.</summary>
    public void StopSlow()
    {
        if (SlowPlugin is not { } slow) return;
        SlowPlugin = null;
        SlowChanged?.Invoke();
        Background(() =>
        {
            void LeaveOut()
            {
                if (Project is { } p && slow.Lane.Length > 0 && AHS.Plugins.PluginSlow.Loads(slow.Step)) Engine.LeaveOut(p, slow.Lane, slow.Device, StoppedAfter(slow.Seconds, slow.Step));
            }
            if (!Plugins.StopSlow(slow, LeaveOut)) Say($"{slow.Name} is done. Nothing was stopped.", info: true);
        }, "Stopping a plug-in");
    }

    private static string StoppedAfter(int seconds, AHS.Plugins.HostStep step) => $"was stopped {AHS.Plugins.PluginSlow.After(seconds, step)}";

    /// <summary>Why a device is not heard, as in "Serum 2 …" (null: it is, or it is switched off).</summary>
    internal string? NotHeard(string lane, AHS.Plugins.ChainDevice d) =>
        d.Bypass ? null : !AHS.Plugins.LaneChain.Installed(d) ? "is not installed" : Engine.LeftOut.Why(lane, d);

    /// <summary>Playback has a plug-in again that it went without, or says once more why not. Waits for the plug-in.</summary>
    public void TryAgain(string lane, AHS.Plugins.ChainDevice d)
    {
        if (Project is { } p && Engine.TryAgain(p, lane, d.Id) is null) Say($"{d.Name} ({NameOf(lane)}) is loaded.", info: true);
    }

    private readonly object _crashes = new();
    /// <summary>When plug-in windows came back by themselves the last time.</summary>
    private DateTime _reopened;
    /// <summary>Another crash so soon after that may be one of the windows' doing: they stay closed.</summary>
    private static readonly TimeSpan Soon = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Plug-ins run in a process of their own; it went down, by itself or because it did not answer any more. Says which plug-in it
    /// probably was, then whether playback goes on and which settings the open ones have now. Not on the UI thread.
    /// </summary>
    private void Crashed(AHS.Plugins.HostCrash crash)
    {
        // One after the other: a window that comes back may be what takes the next one down.
        lock (_crashes)
        {
            string? report = PluginCrashes.Write(crash, AboutPage.Version, NameOf);
            string what = crash.Say(NameOf);
            // It was being loaded: the next time would end the same way.
            if (Project is { } open && crash.Record?.Ui is { Plugin: { } loading, Step: var step } && AHS.Plugins.PluginSlow.Loads(step) && crash.Likely is [var likely] && likely == loading
                && crash.Stuck is not { Cancelled: true } && (crash.Stuck is { ByUser: true } stopped ? Engine.LeaveOut(open, loading.Lane, loading.Device, StoppedAfter(stopped.Seconds, step))
                    : Engine.LeaveOut(open, loading.Lane, loading.Device, "crashed while loading", crashed: crash.At)))
                what += " Playing without it.";
            void Tell(string then, List<PluginService.Window>? about = null) => Dispatcher.UIThread.Post(() => { Say(what + then, reveal: report); if (about is not null) Plugins.SaidLost(about); });
            if (crash.Stuck is null or { In: AHS.Plugins.StuckIn.Window } && crash.Record?.Ui is { Step: AHS.Plugins.HostStep.SettingsOut, Plugin: { } asked })
            {
                Plugins.AskAtEnd(asked.Path);
                what += $" From now on AHS saves {asked.Name}'s settings when its window closes.";
            }
            var windows = Project is { } p ? Plugins.TakeLost().Where(w => w.OutDir == p.OutDir).ToList() : [];
            bool playing = Engine.Playing || Engine.GaveUpAfter > 0;
            if (!playing && windows.Count == 0) { Tell(""); return; }
            Tell(" Reloading the plug-ins.");
            bool goesOn = playing && Engine.AfterCrash(crash.At);
            if (playing && Engine.FellAgain) { Plugins.StillLost(windows); return; }          // the next one says how it goes on
            string then = !playing ? "" : goesOn ? " Playback goes on."
                : Engine.GaveUpAfter > 0 ? $" It happened {Engine.GaveUpAfter} times in a row, so playback stopped. Turn a plug-in off, then press Play." : "";
            Tell(then + (Engine.GaveUpAfter > 0 ? "" : Reopen(windows)), windows);
        }
    }

    /// <summary>
    /// The plug-in windows that went down open again where they were, on plug-ins with the settings saved last. Says which those are,
    /// and from when.
    /// </summary>
    private string Reopen(List<PluginService.Window> windows)
    {
        bool open = DateTime.UtcNow - _reopened >= Soon;
        var restored = new List<string>();
        foreach (var w in windows)
        {
            if (Project is not { } p || p.OutDir != w.OutDir) return "";
            if (ChainEndpoints.There(p, w.Lane, w.Device) is not { } d || Engine.LeftOut.Why(w.Lane, d) is not null) continue;
            restored.Add($"{DeviceName(p, w.Lane, w.Device)} {(Plugins.Settings.SavedAt(w.Place.Key) is { } at ? $"from {at.ToLocalTime():HH:mm:ss}" : "as it was opened")}");
            if (!open) continue;
            _reopened = DateTime.UtcNow;
            try { Chains.OpenEditor(p, Plugins, Engine, w.Lane, w.Device, w.Place).GetAwaiter().GetResult(); }
            catch (AHS.Plugins.PluginHostCrashedException) { return ""; }           // that one is told next
            catch (Exception e) when (e is AHS.Plugins.PluginHostException or InvalidOperationException or IOException) { /* it stays closed */ }
        }
        return restored.Count == 0 ? "" : $" Settings restored: {string.Join(", ", restored)}.{(open ? "" : " The windows stay closed this time.")}";
    }

    /// <summary>A plug-in and its track: "Serum 2 (Lead)".</summary>
    private string DeviceName(ProjectSession p, string lane, string device) => $"{ChainEndpoints.Find(Chains.Read(p).Of(lane), device)?.Name ?? "A plug-in"} ({NameOf(lane)})";

    public AppState State { get; }
    public PluginService Plugins { get; }
    public NativeEngine Engine { get; }
    /// <summary>The open project's MIDI tracks (clips, notes), with their own undo history.</summary>
    public Midi.MidiStore Midi { get; }
    public ProjectSession? Project => State.Session;
    /// <summary>Undo and redo of every saved edit of the open project.</summary>
    public ProjectHistory History { get; }
    /// <summary>Newer releases of the app: looking, downloading, installing.</summary>
    public Updater Updates { get; internal set; }
    /// <summary>The components being downloaded.</summary>
    public PackDownloads Downloads { get; }
    /// <summary>Whether the GPU pack runs on this PC (asked for off the UI thread).</summary>
    internal Func<AHS.Core.Inference.Gpu.Fit> GraphicsCard { get; set; } = AHS.Core.Inference.Gpu.FitNow;

    /// <summary>Other sample folders were picked: what lists samples has theirs now.</summary>
    public event Action? LibraryChanged;

    /// <summary>A scan that looked for a project's plug-ins is over: what lists plug-ins has them all now.</summary>
    public event Action? PluginsFound;

    public void UseSampleFolders(IReadOnlyList<string> folders)
    {
        if (State.UseSampleFolders(folders)) LibraryChanged?.Invoke();
    }

    /// <summary>The plug-in parameters read so far (the device cards, the automation choosers).</summary>
    public ParameterShelf Parameters { get; }
    public EngineStatus? Status => _status;
    /// <summary>Goes up with every change to the open project (an edit, undo, redo, or another project), so drawings can be cached.</summary>
    public int Version { get; private set; }

    /// <summary>A project finished opening (or failed: the job carries the error).</summary>
    public event Action<OpenJob>? Opened;
    /// <summary>The engine's status, about ten times a second.</summary>
    public event Action<EngineStatus>? StatusChanged;
    /// <summary>A message for the status bar (an error unless <c>info</c>).</summary>
    public event Action<string, bool, string?>? Message;
    /// <summary>The open project changed (an edit, undo or redo).</summary>
    public event Action? ProjectChanged;

    /// <summary>A message on the status bar; <paramref name="reveal"/>: a file it can show in its folder.</summary>
    public void Say(string text, bool info = false, string? reveal = null) => Dispatcher.UIThread.Post(() => Message?.Invoke(text, info, reveal));

    /// <summary>A long export or bounce running now: what, how far (0..1), and whether it can be stopped.</summary>
    /// <param name="Cancelling">It was cancelled, and ends in a moment.</param>
    /// <param name="Export">Where an osu! export is (<see cref="RunExport"/>).</param>
    /// <param name="Memory">What AHS and its plug-ins have of memory meanwhile, in bytes.</param>
    public sealed record JobState(string What, double Fraction, bool CanCancel, bool Cancelling = false, AHS.Osu.ExportProgress.Reading? Export = null, long Memory = 0);

    /// <summary>The export or bounce running now (shown with a progress bar), or null.</summary>
    public JobState? Job { get; private set; }
    public event Action? JobChanged;
    private CancellationTokenSource? _jobCancel;

    /// <summary>
    /// Runs an export or bounce off the UI thread with a progress bar (one at a time): its progress
    /// is reported 0..1; Cancel cancels its token, which the work passes on to every step that takes a while.
    /// Returns its result, or default when it failed or was cancelled (said in the status bar).
    /// </summary>
    public Task<T?> RunJob<T>(string what, Func<IProgress<double>, CancellationToken, T> work, bool canCancel = true) => Run<T>(what, change =>
    {
        var progress = new Progress<double>(f => change(j => j with { Fraction = Math.Clamp(f, 0, 1) }));
        return cancel => work(progress, cancel);
    }, canCancel);

    /// <summary>A dry run, a write or a restore as such a job. The work only counts; where it is is looked at a few times a second, on a thread of its own.</summary>
    public Task<T?> RunExport<T>(string what, Func<AHS.Osu.ExportProgress, CancellationToken, T> work, bool canCancel = true) => Run<T>(what, change => cancel =>
    {
        var progress = new AHS.Osu.ExportProgress();
        long memory = 0;
        void Look()
        {
            var now = progress.Now();
            change(j => j with { Fraction = now.Fraction, Export = now, Memory = memory });
        }
        using var over = new CancellationTokenSource();
        var looks = Task.Run(async () =>
        {
            using var next = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            for (int i = 0; !over.IsCancellationRequested; i++)
            {
                if (i % 4 == 0) memory = Plugins.MemoryInUse;
                Look();
                try { await next.WaitForNextTickAsync(over.Token); }
                catch (OperationCanceledException) { /* it is over */ }
            }
        });
        try { return work(progress, cancel); }
        finally
        {
            over.Cancel();
            looks.Wait();
            Look();
        }
    }, canCancel);

    /// <param name="work">Gets what changes the job's state while it runs, on the UI thread, and gives what runs off it.</param>
    private async Task<T?> Run<T>(string what, Func<Action<Func<JobState, JobState>>, Func<CancellationToken, T>> work, bool canCancel)
    {
        if (Job is not null || _jobCancel is not null) { Say($"{Job?.What ?? "An export"} is still running.", info: true); return default; }
        var cancel = new CancellationTokenSource();
        _jobCancel = cancel;
        void Set(JobState? state)
        {
            if (Dispatcher.UIThread.CheckAccess()) { Job = state; JobChanged?.Invoke(); }
            else Dispatcher.UIThread.Post(() => { Job = state; JobChanged?.Invoke(); });
        }
        Job = new JobState(what, 0, canCancel);           // at once, so a second job is refused
        Set(new JobState(what, 0, canCancel));
        var runs = work(change => Dispatcher.UIThread.Post(() => { if (Job is { } j && ReferenceEquals(_jobCancel, cancel)) Set(change(j)); }));
        try
        {
            return await Task.Run(() => { cancel.Token.ThrowIfCancellationRequested(); return runs(cancel.Token); });
        }
        catch (Exception e) when (cancel.IsCancellationRequested && e is OperationCanceledException or AHS.Plugins.PluginHostException)
        {
            Say($"{what}: cancelled.", info: true);
            return default;
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or ArgumentException or InvalidDataException or UnauthorizedAccessException
                                   or System.Runtime.InteropServices.COMException or AHS.Plugins.PluginHostException or AHS.Plugins.PluginHostCrashedException)
        {
            Say($"{what}: {e.Message}");
            return default;
        }
        finally
        {
            _jobCancel = null;
            Set(null);
        }
    }

    /// <summary>
    /// Freezes a MIDI track (a job with progress and Cancel): its instrument and devices rendered to
    /// audio, which then plays instead (the instrument is not loaded). Returns whether it froze. It is frozen in the project it
    /// was asked for in, also when another one is open by then.
    /// </summary>
    public async Task<bool> FreezeMidi(string trackId)
    {
        if (Project is not { } p) return false;
        bool? done = await RunJob($"Freezing {Midi.Track(trackId)?.Name ?? trackId}", (progress, cancel) =>
        {
            void Report(double f) => progress.Report(f);
            Engine.RenderProgress += Report;
            try { Engine.Freeze(p, trackId, cancel); return (bool?)true; }
            finally { Engine.RenderProgress -= Report; }
        });
        if (done != true) return false;
        try { if (!Midi.SetFrozen(p, trackId, true)) return false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Say($"The track could not be frozen: {e.Message}"); return false; }
        if (State.IsOpen(p.OutDir)) Changed();
        return true;
    }

    /// <summary>Back to the instrument (the frozen audio is kept until the next freeze).</summary>
    public void UnfreezeMidi(string trackId) { Midi.SetFrozen(trackId, false); Changed(); }

    /// <summary>Stops the running export or bounce.</summary>
    public void CancelJob()
    {
        if (_jobCancel is not { } cancel) return;
        cancel.Cancel();
        // Shown at once: a plug-in that is loading gets a moment to end that before the job can stop.
        if (Job is { CanCancel: true } j) { Job = j with { What = $"{j.What} (cancelling)", CanCancel = false, Cancelling = true }; JobChanged?.Invoke(); }
    }

    // ---- Opening ---------------------------------------------------------------------------

    public OpenJob OpenProject(string folder) => Watch(State.OpenProject(folder));

    /// <summary>
    /// Renames a saved project, or moves it to the Recycle Bin (<paramref name="name"/> null), and returns its folder's new
    /// path. The open one is saved and closed first. Throws, with what to tell the user, when it cannot be done.
    /// </summary>
    public async Task<string?> ChangeProject(string folder, string? name)
    {
        if (name is not null && ProjectFolders.Problem(folder, name) is { } problem) throw new ArgumentException(problem);
        if (State.IsOpen(folder))
        {
            string called = Path.GetFileName(folder);
            if (Job is { } job) throw new InvalidOperationException($"\"{called}\" is busy ({job.What}): wait until it is done.");
            if (Plugins.HasWindows(State.Session!.OutDir)) throw new InvalidOperationException($"\"{called}\" has plug-in windows open: close them first.");
            Trial = null;
            Engine.MarkStopped();
            // A window closed just now is saved before the project goes, and so is every edit of its devices (a project to delete may be one that cannot be saved).
            await Task.Run(() => { Engine.Stop(); Plugins.Settings.Flush(TimeSpan.FromSeconds(10)); if (name is not null) ChainEndpoints.Written(State.Session!.OutDir); });
            State.Close();
            Midi.Load();
            History.Reset();
        }
        return await Task.Run(() =>
        {
            if (name is not null) return ProjectFolders.Rename(folder, name);
            ProjectFolders.Delete(folder);
            return null;
        });
    }

    /// <summary>A device was added to a track from the browser: its key.</summary>
    public event Action<string>? DeviceAdded;
    /// <summary>The device added last, and until when its card is lit.</summary>
    public (string Id, DateTime Until)? NewDevice { get; private set; }

    public void ShowAdded(string lane, string device)
    {
        NewDevice = (device, DateTime.UtcNow.AddSeconds(1.5));
        DeviceAdded?.Invoke(lane);
    }

    public OpenJob ImportSong(string path)
    {
        if (State.Sessions.Device == AHS.Core.Inference.InferenceDevice.Cpu && AppSettings.Load().SeparateStems)
            Say("Separating on the CPU. This takes several minutes.", info: true);
        return Watch(State.NewProject(path));
    }

    /// <summary>Waits for the job off the UI thread; then readies live playback in the background, so the first Play starts at once.</summary>
    internal OpenJob Watch(OpenJob job)
    {
        Start(() => Task.Run(async () =>
        {
            while (!job.Finished) await Task.Delay(100);
            // The plug-in windows of the project before close now, and what was changed in them is in that project.
            try { if (job.Error is null && Project is { } now) Plugins.CloseOthers(now.OutDir, TimeSpan.FromSeconds(5)); }
            catch (Exception e) { Tell(e, null); }          // the project is open all the same
            // Opening decodes the song and its stems through large temporary buffers: hand them back now.
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect();
            Dispatcher.UIThread.Post(() => Show(job));
            if (job.Error is null && Project is { } p) Background(() => Engine.Prepare(p), "Getting live playback ready");
        }));
        return job;
    }

    /// <summary>What a finished job opened (or why it failed), on the screen.</summary>
    internal void Show(OpenJob job)
    {
        Version++;
        Midi.Load();
        if (job.Error is null && Project is { } p) Tidy(p);
        History.Reset();
        Opened?.Invoke(job);
        // One line of the bar holds one message: what there is to know goes into it together.
        var notes = new List<string>();
        if (job.Error is null && Project is { } opened)
        {
            notes.AddRange(opened.OpenNotes);
            if (Plugins.LookFor(opened) is not null) Start(() => LookFor(opened));
            else if (ProjectFormat.MissingPlugins(PluginService.NotInstalled(opened)) is { } missing) notes.Add(missing);
        }
        bool attention = notes.Count > 0;
        if (job.RanOnCpu) notes.Add(CpuNotice(job));
        if (MainBusNotice() is { } bus) notes.Add(bus);
        if (notes.Count > 0) Say(string.Join(" ", notes), info: !attention);
    }

    private static void Tidy(ProjectSession p)
    {
        try { TrackGroups.Tidy(p); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { App.Trace($"tidying the groups: {e.Message}"); }
    }

    /// <summary>The project uses plug-ins that the list of installed ones does not have: they come in once the scan has found them.</summary>
    private async Task LookFor(ProjectSession p)
    {
        Say("Looking for missing plug-ins…", info: true);
        var missing = await Task.Run(() => { Plugins.AwaitList(p); return PluginService.NotInstalled(p); });
        Dispatcher.UIThread.Post(() =>
        {
            PluginsFound?.Invoke();
            if (!ReferenceEquals(Project, p)) return;
            Changed();
            DevicesChanged?.Invoke();
            if (ProjectFormat.MissingPlugins(missing) is { } text) Say(text);
            else Say("All plug-ins found.", info: true);
            Background(() => Engine.Prepare(p), "Getting live playback ready");
        });
    }

    /// <summary>What the status bar says after a song was separated on the CPU.</summary>
    internal static string CpuNotice(OpenJob job) =>
        (job.CpuReason is { } why
            ? $"No usable NVIDIA GPU ({(why.Length > 110 ? why[..110] + "…" : why)}). "
            : "")
        + $"Separated on the CPU in {job.Seconds / 60:0.#} min. A GPU is several times faster (Settings > Components).";

    /// <summary>
    /// Main's devices used to run once per lane; now they run once on everything summed. A project that has some
    /// is told once (a limiter or compressor on Main sounds different now), then a marker in its folder keeps quiet.
    /// </summary>
    private string? MainBusNotice()
    {
        if (Project is not { } p) return null;
        try
        {
            string marker = Path.Combine(p.OutDir, "main-bus.noted");
            if (File.Exists(marker)) return null;
            // Every project is marked at its first open in this version, so only one that already had Main devices is told.
            File.WriteAllText(marker, "Main's devices run once on everything summed (as in a DAW), not once per lane.");
            if (AHS.Server.Chains.Read(p).Of(MainTrack.Id).Devices.Count == 0) return null;
            return "Main's devices now work on the whole mix, so limiters and compressors there sound different. The export still applies them per sound.";
        }
        catch (IOException) { return null; /* noted next time */ }
    }

    // ---- Playback --------------------------------------------------------------------------

    /// <summary>The loop the engine plays while looping is on (null: no loop).</summary>
    public double[]? Loop { get; set; }
    /// <summary>What a track is called in every message.</summary>
    public string NameOf(string key) => Project is { } p ? TrackNames.Of(p, key) : key;

    /// <summary>Where a device's control stands (0 to 1), by its curve's key. Null: a plug-in's that was not read yet.</summary>
    public double? StandsAt(string lane, string key)
    {
        if (Project is not { } p) return null;
        var chain = Chains.Read(p).Of(lane);
        string device = AutomationMenu.DeviceOf(key);
        if (ChainEndpoints.Find(chain, device) is not { } d) return null;
        if (AutomationMenu.NativeOf(chain, key) is { } native) return native.Normalized(Osu.Effects.NativeDevices.ValueOf(d.Path, d.State, native.Id));
        return uint.TryParse(key[(device.Length + 1)..], out uint id) ? Parameters.Of(lane, device).Find(id)?.Value : null;
    }
    /// <summary>Lanes left silent (muted, or not soloed).</summary>
    public List<string> Silenced { get; set; } = [];
    /// <summary>The switched-off tracks and whether any is soloed, for the export (it leaves out the first and ignores the second).</summary>
    public OsuEndpoints.ExportMutes Mutes { get; set; } = new([], false);
    /// <summary>The last dry run of each project, by its folder.</summary>
    internal Dictionary<string, KeptDryRun> DryRuns { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The Song track plays the song with its drum stem taken out (its [Stem] switch).</summary>
    public bool SongWithoutDrums { get; set; }

    /// <summary>The Song's and stems' pan boxes ("song", "stem:name" in automation.json's knobs).</summary>
    private Dictionary<string, double>? SongAndStemPans()
    {
        if (Project is not { } p) return null;
        var pans = AutomationEndpoints.Read(p).Pans
            .Where(kv => kv.Key == "song" || kv.Key.StartsWith("stem:", StringComparison.OrdinalIgnoreCase)).ToDictionary(kv => kv.Key, kv => kv.Value);
        return pans.Count > 0 ? pans : null;
    }

    /// <summary>The song is silent while any stem is heard (stems are for hearing parts of the song on their own).</summary>
    public bool SongSilenced => Stems.Count > 0;

    /// <summary>
    /// What the engine plays: the lanes always; the song (or the song without its drums) unless a stem
    /// is on, then the stems that are on without the song.
    /// </summary>
    public string Mode => SongSilenced ? "pattern" : SongWithoutDrums ? "replaced" : "layered";
    /// <summary>The click on every beat (O).</summary>
    public bool Metronome { get; set; }
    /// <summary>Stems heard with the song ("drums", "kit_kick", ...) and their levels (slider positions); muted until unmuted.</summary>
    public Dictionary<string, double> Stems { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>While playing, a browser sample heard in place of a lane's own (Enter keeps it, Esc goes back).</summary>
    public TrialRef? Trial
    {
        get => _trial;
        set { if (_trial == value) return; _trial = value; TrialChanged?.Invoke(); }
    }
    private TrialRef? _trial;
    /// <summary>Another sample is being tried, or none any more.</summary>
    public event Action? TrialChanged;
    /// <summary>The Song's own on/off switch (a stem that is on silences it too).</summary>
    public bool SongMuted { get; set; }
    /// <summary>The listening level (the master fader).</summary>
    /// <summary>The listening level: Main's volume box (per project, saved with its levels).</summary>
    public double Master => LevelOf(GlobalKey, 1);

    /// <summary>The global volume's level key: the song, the stems and Main together (the transport's box).</summary>
    public const string GlobalKey = "global";

    /// <summary>What the engine plays: the project's saved levels, the loop and the silenced lanes, no stems.</summary>
    public MixState Mix()
    {
        var levels = Project?.Refine.Levels ?? [];
        double Level(string key, double fallback) => _dragging.TryGetValue(key, out double d) ? d : levels.TryGetValue(key, out double v) ? v : fallback;
        static double Gain(double level) => level * level;       // slider position to gain, as the web UI did
        // A group's box is its own entry ("group:id"): the engine puts it over the group's tracks, after the group's devices.
        var groups = Project is { } gp ? AHS.Server.TrackGroups.Load(gp) : [];
        var lanes = Project?.Instruments.Concat(Midi.Tracks.Select(t => AHS.Desktop.Midi.MidiStore.LaneOf(t.Id)))
                        .ToDictionary(l => l, l => Gain(Level(l, 1)), StringComparer.OrdinalIgnoreCase) ?? [];
        foreach (var g in groups) lanes[g.Key] = Gain(Level(g.Key, 1));
        // The global volume is the master (the song, the stems and Main); Main's volume is every lane's (the pattern bus).
        return new MixState(Mode, Loop, Metronome, Gain(Level(GlobalKey, 1)), SongMuted ? 0 : Gain(Level("song", 1)), Gain(Level(MainTrack.Id, 1)),
                            Stems.ToDictionary(kv => kv.Key, kv => Gain(kv.Value)), lanes, [.. Silenced], Trial, SongAndStemPans()) { Soloed = Mutes.Soloed, Speed = Speed };
    }

    /// <summary>The speeds to pick from.</summary>
    public static readonly double[] Speeds = [1, 0.9, 0.75, 0.6, 0.5];
    /// <summary>How fast the song plays: 1, or slower at its own pitch. AHS always starts at full speed.</summary>
    public double Speed { get; private set; } = 1;
    private double _slower = 0.75;
    public event Action? SpeedChanged;

    /// <summary>Another speed; the song goes on from where it is.</summary>
    public void SetSpeed(double speed)
    {
        speed = Math.Clamp(speed, AHS.Core.Audio.TimeStretch.Slowest, 1);
        if (speed == Speed) return;
        Speed = speed;
        if (speed < 1) _slower = speed;
        ApplyMix();
        SpeedChanged?.Invoke();
    }

    /// <summary>Slower, as it was picked last, or back to full speed.</summary>
    public void SwitchSpeed() => SetSpeed(Speed < 1 ? 1 : _slower);

    /// <summary>Count-in (the transport's switch): with a lane armed, Play starts a bar early with the click.</summary>
    public bool CountIn { get; set; }
    /// <summary>Whether any lane is armed for recording (set by the arrangement).</summary>
    public bool Recording { get; set; }
    /// <summary>The transport's Rec switch (as Live's arrangement record): with it on, playing records the armed lanes.</summary>
    public bool RecordOn { get; set; }
    /// <summary>Recorded hits land on the grid (the grid bar's) instead of where they were tapped.</summary>
    public bool QuantiseRecording { get; set; }
    /// <summary>Recording now: Rec on, a lane armed, playing.</summary>
    public bool IsRecording => RecordOn && Recording && _status?.Playing == true;

    // What the last Play or Stop asked for, until the engine has done it: a second Space before the status caught up
    // started the song again instead of stopping it.
    private bool? _wanted;
    private int _wants;

    /// <summary>Playing, or about to (the last Play is still loading).</summary>
    public bool PlayingOrStarting => _wanted ?? _status?.Playing == true;

    /// <summary>Where the count-in ends (the click goes off again there), or null.</summary>
    private double? _countInUntil;

    /// <summary>Where the playhead goes back to when this playback ends (Ctrl+Space), or null: it stays where the song stopped.</summary>
    public double? ComeBackTo { get; private set; }

    /// <summary>The playhead has been put somewhere by hand: a Ctrl+Space playback goes back there instead.</summary>
    public void MovedPlayhead(double to)
    {
        if (ComeBackTo is not null) ComeBackTo = to;
        RestAt(to);
    }

    /// <summary>The playhead stands here while nothing plays: automated plug-in knobs are as they are at this place.</summary>
    public void RestAt(double at)
    {
        if (Project is { } p && !PlayingOrStarting) Latest("Playhead", () => Engine.At(p, at));
    }

    /// <summary>Playback has ended: where the playhead goes back to, once (null: it stays).</summary>
    public double? TakeComeBack()
    {
        var back = ComeBackTo;
        if (!PlayingOrStarting) ComeBackTo = null;      // already playing again: that playback's own
        return back;
    }

    /// <summary>Play from a place, or stop. With <paramref name="comeBack"/> the playhead returns to that place when playback ends, however it ends.</summary>
    public void PlayStop(double from, bool comeBack = false)
    {
        if (Project is null) return;
        if (PlayingOrStarting) { Stop(); return; }
        StartAt(from);
        ComeBackTo = comeBack ? from : null;
    }

    private void StartAt(double from)
    {
        if (Project is not { } p) return;
        if (CountIn && Recording && RecordOn && !Metronome)
        {
            // One bar before, with the click for that bar (then the click is as it was).
            double beat = p.Grid.BeatPosition(from), early = Math.Max(0, p.Grid.TimeAt(beat - p.Grid.BeatsPerBar));
            Metronome = true;
            var mix = Mix();
            Metronome = false;
            Start(p, early, mix);
            // Off again half a beat before the place itself, by where the song is: a slow start (plug-ins loading) must not leave it on.
            _countInUntil = Math.Max(early, p.Grid.TimeAt(beat - 0.5));
            return;
        }
        Play(CountIn && Recording && RecordOn ? Math.Max(0, p.Grid.TimeAt(p.Grid.BeatPosition(from) - p.Grid.BeatsPerBar)) : from);
    }

    /// <summary>Plays from a place, or goes on there while playing.</summary>
    public void Play(double from)
    {
        if (Project is not { } p) return;
        if (!PlayingOrStarting) ComeBackTo = null;
        Start(p, from, Mix());
    }

    // The mix, and this Play's place among the other presses, are taken here on the UI thread; the engine works on another.
    private void Start(ProjectSession p, double from, MixState mix)
    {
        _countInUntil = null;
        var ticket = Engine.Ask();
        Transport(true, () => Engine.Play(p, from, mix, ticket), "Play");
    }

    public void Stop()
    {
        _countInUntil = null;
        Engine.MarkStopped();
        Transport(false, Engine.Stop, "Stop");
    }

    private void Transport(bool wanted, Action action, string what)
    {
        _wanted = wanted;
        int mine = Interlocked.Increment(ref _wants);
        Background(() =>
        {
            try { action(); }
            finally
            {
                try { _status = Engine.State(); }
                finally { Dispatcher.UIThread.Post(() => { if (_wants == mine) _wanted = null; }); }
            }
        }, what);
    }

    /// <summary>Plays a sample on the output (the browser, the clip view): its box (ms; end 0 = the sample's end) and gain. Of several asked for at once, the last.</summary>
    public void Preview(string path, double startMs = 0, double endMs = 0, double gainDb = 0) =>
        Latest("Preview", () => Engine.Preview(path, startMs, endMs, gainDb, path));

    /// <summary>A sample on top of playback (a recorded tap).</summary>
    public void PreviewOver(string path, double startMs, double endMs, double gainDb) =>
        Background(() => Engine.PreviewOver(path, startMs, endMs, gainDb), "Tap");

    /// <summary>Recording: taps go this much earlier (Settings).</summary>
    public double RecordOffsetMs => AppSettings.Load().RecordOffsetMs;

    /// <summary>Levels, mutes, the mode, stems, the click and the loop changed: heard at once while playing.</summary>
    public void ApplyMix()
    {
        if (Project is not { } p || !PlayingOrStarting) return;
        var mix = Mix();
        // During a count-in the click is on whatever its switch says.
        if (_countInUntil is not null) mix = mix with { Metronome = true };
        Latest("Mix", () => Engine.SetMix(p, mix));
    }

    /// <summary>Notes heard on an instrument now (the chord maker); only the newest waits behind a busy host.</summary>
    public void HearNotes(Action play) => Latest("Notes", play);

    private readonly Dictionary<string, Action?> _latest = [];

    /// <summary>
    /// Engine work where only the newest matters (a mix while a box is dragged, a sync after edits):
    /// one worker per kind, and a request that comes while it works replaces any still waiting, so a
    /// slow plug-in host never collects a queue of calls (each one a thread) behind it.
    /// </summary>
    private void Latest(string what, Action action)
    {
        lock (_latest)
        {
            bool running = _latest.ContainsKey(what);
            _latest[what] = action;
            if (running) return;
        }
        Background(() =>
        {
            while (true)
            {
                Action? next;
                lock (_latest)
                {
                    next = _latest[what];
                    if (next is null) { _latest.Remove(what); return; }
                    _latest[what] = null;
                }
                try { next(); }
                catch (Exception e) { Tell(e, what); }
            }
        });
    }

    /// <summary>Save as: a copy of the project under a new name, which then opens.</summary>
    public OpenJob SaveAs(string name)
    {
        Plugins.TryKeepSettings(TimeSpan.FromSeconds(3));       // as the plug-in windows are now
        return Watch(ProjectFileEndpoints.SaveAs(State, name));
    }

    /// <summary>Writes drums.mid (the hits, the grid's tempo map) and the song aligned to it; returns the MIDI file.</summary>
    public string ExportMidi() => Project?.ExportMidi() ?? throw new InvalidOperationException("No project is open.");

    /// <summary>
    /// What is heard now as a 320 kbps MP3 in the project folder: rendered the way playback plays it
    /// (lane chains and their automation, MIDI tracks, Main, pans, the Global and Main levels, mutes and
    /// solos, the stems or the song), on the plug-in host's own offline engine. Peaks over -0.3 dBFS are
    /// limited; returns the file and the most they were.
    /// </summary>
    /// <param name="mix">What is heard, taken on the UI thread before the export starts (null: now).</param>
    /// <param name="cancel">Stops it at any point; an MP3 from before stays as it was.</param>
    public (string Path, double LimitedDb) ExportMp3(MixState? mix = null, CancellationToken cancel = default)
    {
        var p = Project ?? throw new InvalidOperationException("No project is open.");
        string name = string.Concat(Path.GetFileNameWithoutExtension(p.AudioPath).Split(Path.GetInvalidFileNameChars()));
        string path = Path.Combine(p.OutDir, $"{name} - {Mode}.mp3");
        return (path, SongExport.WriteMp3(path, wav => Engine.RenderSong(p, mix ?? Mix(), wav, cancel), cancel));
    }

    /// <summary>A lane's (or the song's, "song") level as a slider position 0..1, saved with the project.</summary>
    private readonly Dictionary<string, double> _dragging = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A level while its box is dragged: heard at once, saved by <see cref="SetLevel"/> on release.</summary>
    public void PreviewLevel(string key, double level)
    {
        _dragging[key] = Math.Clamp(level, 0, ProjectSession.MaxLevel);
        ApplyMix();
    }

    public void SetLevel(string key, double level)
    {
        _dragging.Remove(key);
        if (Project is not { } p) return;
        var levels = new Dictionary<string, double>(p.Refine.Levels ?? []) { [key] = Math.Clamp(level, 0, ProjectSession.MaxLevel) };
        p.SetLevels(levels);
        ApplyMix();
    }

    public double LevelOf(string key, double fallback = 1) => Project?.Refine.Levels?.TryGetValue(key, out double v) == true ? v : fallback;

    /// <summary>
    /// Starts what nobody waits for: what goes on after a click or a key, and work beside the window (<see cref="Background"/>). An error in a
    /// task that is simply let go is never seen by anyone. Here it is said, and a fault of the app is noted in crash.log as well.
    /// </summary>
    /// <param name="what">What it is about, for the message (null: the error says it).</param>
    public void Start(Func<Task> action, string? what = null)
    {
        _ = Run();
        async Task Run()
        {
            try { await action(); }
            catch (OperationCanceledException) { /* it was stopped */ }
            catch (Exception e) { Tell(e, what); }
        }
    }

    /// <summary>The same for engine calls, which block on the plug-in host, and for anything else that takes a while: off the UI thread.</summary>
    public void Background(Action action, string? what = null) => Start(() => Task.Run(action), what);

    private void Tell(Exception e, string? what)
    {
        if (Sayable(e)) Say(what is null ? e.Message : $"{what}: {e.Message}");
        else App.Fault(this, e);
    }

    /// <summary>What can go wrong in the engine's work without it being a fault in the app.</summary>
    private static bool Sayable(Exception e) =>
        e is InvalidOperationException or IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or TimeoutException
            or System.Runtime.InteropServices.COMException or AHS.Plugins.PluginHostException or AHS.Plugins.PluginHostCrashedException;

    private async Task PollEngine()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var status = Engine.State();
                _status = status;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_countInUntil is { } end && _wanted is null && (!status.Playing || status.Position >= end)) { _countInUntil = null; ApplyMix(); }
                    StatusChanged?.Invoke(status);
                });
            }
            catch (Exception e) when (e is not OutOfMemoryException) { /* the next poll tries again */ }
            // While playing, about 30 a second: the meters and the transport follow the sound closely.
            try { await Task.Delay(_status?.Playing == true ? 30 : 100, _stop.Token); } catch (TaskCanceledException) { break; }
        }
    }

    // ---- Edits ---------------------------------------------------------------------------

    /// <summary>The project's tracks from the top, lanes and MIDI tracks as they are shown.</summary>
    public List<string> TrackOrder() => Project is { } p ? AHS.Server.TrackOrder.Of(p, Midi.Tracks.Select(t => AHS.Desktop.Midi.MidiStore.LaneOf(t.Id))) : [];

    /// <summary>The tracks in a new order, and the groups with it when they change too; one undo step.</summary>
    public void SetTrackOrder(IReadOnlyList<string> order, List<AHS.Server.TrackGroup>? groups = null)
    {
        if (Project is not { } p) return;
        History.Join(() =>
        {
            if (groups is not null) AHS.Server.TrackGroups.Save(p, groups);
            AHS.Server.TrackOrder.Save(p, order);
            p.SetLaneOrder([.. order.Where(l => !AHS.Server.TrackOrder.IsMidi(l))]);
            Midi.Reorder([.. order.Select(AHS.Desktop.Midi.MidiStore.TrackOf).OfType<string>()]);
        });
        Changed();
    }

    public bool Undo() => TakeJustTurned() && History.Undo();
    public bool Redo() => TakeJustTurned() && History.Redo();

    private DateTime _notTaken;

    /// <summary>
    /// What was changed in a plug-in's window a moment ago and is not saved yet is the last edit: the one that goes back. False: the
    /// plug-in does not hand it over in time, and an older edit is not undone in its place (but it is when Ctrl+Z is pressed again).
    /// </summary>
    private bool TakeJustTurned()
    {
        if (Project is not { } p) return true;
        bool taken = Plugins.JustTouched(p.OutDir) ? Plugins.TryKeepSettings(TimeSpan.FromSeconds(1.5), surely: false) : Plugins.Settings.Flush(TimeSpan.FromSeconds(1.5));
        if (taken || DateTime.UtcNow - _notTaken < TimeSpan.FromSeconds(10)) return true;
        _notTaken = DateTime.UtcNow;
        // It went down instead: that change went with it, and there is a message about it. (The call ends a moment before the windows are let go of.)
        if (Plugins.Host.Running && Plugins.JustTouched(p.OutDir)) Say("A plug-in is busy, so its change can't be undone yet. Press again to skip it.", info: true);
        return false;
    }

    /// <summary>
    /// Before tracks are deleted: what was changed in the windows of their plug-ins is a step before the deletion, not one after it
    /// that undo would take back first. The windows close with the tracks.
    /// </summary>
    internal void KeepSettingsOf(IReadOnlyCollection<string> lanes)
    {
        if (Project is { } p && Plugins.Windows(p.OutDir).Any(w => lanes.Contains(w.Lane, StringComparer.OrdinalIgnoreCase)))
            Plugins.TryKeepSettings(TimeSpan.FromSeconds(1.5), surely: false);
    }

    /// <summary>After an edit of the open project.</summary>
    public void Changed()
    {
        Version++;
        ProjectChanged?.Invoke();
        SyncPlayback();
    }

    /// <summary>
    /// While playing, or with a plug-in window open (its knobs follow the curves), an edit is sent to the engine at once (it
    /// checks the project's files): a note or hit added is heard within the arrangement's load time (about 50 ms) instead of
    /// the next 250 ms watch.
    /// </summary>
    public void SyncPlayback()
    {
        if (Project is { } p && (_status?.Playing == true || Plugins.HasWindows(p.OutDir))) Latest("Sync", Engine.Sync);
    }

    public void Save()
    {
        if (Project is not { } p) return;
        p.Flush();
        Background(() =>
        {
            if (Plugins.HasWindows(p.OutDir)) Plugins.KeepSettings();
            ChainEndpoints.Written(p.OutDir);
            Say("Project saved.", info: true);
        }, "Save");
    }

    /// <summary>
    /// Closing: what was changed in plug-in windows is saved, within 3 s; then stop and let the engine
    /// and the plug-in host go, within 3 s. A host that does not answer in time (a plug-in stuck, a
    /// load in progress) is stopped outright, so the sound never outlives the window for long. What was
    /// not saved by then is noted for the next start to say.
    /// </summary>
    public void Dispose()
    {
        _stop.Cancel();
        History.Stop();
        App.Trace("settings");
        try { if (!Plugins.KeepLast(TimeSpan.FromSeconds(3))) App.Trace("the settings of the plug-in windows were not all saved in 3 s"); }
        catch (Exception e) when (e is not OutOfMemoryException) { /* closing anyway */ }
        // With a synth's samples in them they take a moment to write; the window is closed already.
        ChainEndpoints.AllWritten(TimeSpan.FromSeconds(60));
        App.Trace("stop");
        var closing = Task.Run(() =>
        {
            try { Engine.Stop(); } catch (Exception e) when (e is not OutOfMemoryException) { /* closing anyway */ }
            App.Trace("engine dispose");
            try { Engine.Dispose(); } catch (Exception e) when (e is not OutOfMemoryException) { /* closing anyway */ }
        });
        if (!closing.Wait(TimeSpan.FromSeconds(3)))
        {
            App.Trace($"the engine did not stop in 3 s ({string.Join(", ", Engine.Waiting.Select(w => $"{w.Op} {w.Seconds:0.0} s"))}): the plug-in host is stopped");
            try { Plugins.Host.Terminate(); } catch (Exception e) when (e is not OutOfMemoryException) { /* gone */ }
        }
        App.Trace("plugins dispose");
        try { Plugins.Dispose(); } catch (Exception e) when (e is not OutOfMemoryException) { /* gone */ }
        try { NoteLost(); } catch (Exception e) when (e is not OutOfMemoryException) { App.NoteCrash($"{e}"); }
        ChainEndpoints.NotSaved -= DevicesNotSaved;
        // It ends with the sound it is at.
        _packing.Join(TimeSpan.FromSeconds(1));
        App.Trace("done");
    }

    /// <summary>Notes which plug-ins' last settings are not in their projects, now that nothing more comes.</summary>
    private void NoteLost()
    {
        // What came last may be on its way to the disk.
        Plugins.Settings.Flush(TimeSpan.FromSeconds(1));
        // Not tried and failed, but not through with it: that is the open project's.
        string[] files = ChainEndpoints.AllWritten(TimeSpan.Zero) ? [] : !_notWritten.IsEmpty ? [.. _notWritten.Keys] : Project is { } open ? [open.OutDir] : [];
        var lost = Plugins.Lost(files);
        var projects = lost.GroupBy(d => d.OutDir, d => LostName(d.OutDir, d.Lane, d.Device), StringComparer.OrdinalIgnoreCase)
            .Select(p => $"{string.Join(", ", p)} in {Path.GetFileName(p.Key)}")
            // Its devices were changed in another way.
            .Concat(files.Where(f => !lost.Any(d => string.Equals(d.OutDir, f, StringComparison.OrdinalIgnoreCase))).Select(f => $"the last changes in {Path.GetFileName(f)}"))
            .ToList();
        if (projects.Count > 0) App.NoteLost($"Plug-in settings not saved when AHS closed: {string.Join("; ", projects)}.");
    }

    private string LostName(string folder, string lane, string device)
    {
        try
        {
            if (Project is { } p && string.Equals(p.OutDir, folder, StringComparison.OrdinalIgnoreCase)) return DeviceName(p, lane, device);
            return ChainEndpoints.Find(AHS.Plugins.ChainFile.Load(Path.Combine(folder, AHS.Plugins.ChainFile.DefaultName)).Of(lane), device)?.Name ?? "a plug-in";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return "a plug-in"; }
    }

    /// <summary>
    /// A watch on the UI thread: when it does not answer for 2 s, crash.log gets what the engine was
    /// waiting for (which plug-in host request, for how long), once per freeze.
    /// </summary>
    public void WatchForFreezes()
    {
        Start(() => Task.Run(async () =>
        {
            bool reported = false;
            while (!_stop.IsCancellationRequested)
            {
                var answered = new TaskCompletionSource();
                var asked = DateTime.UtcNow;
                Dispatcher.UIThread.Post(() => answered.TrySetResult(), DispatcherPriority.Send);
                bool ok = await Task.WhenAny(answered.Task, Task.Delay(2000)) == answered.Task;
                if (!ok && !reported)
                {
                    reported = true;
                    var waiting = Engine.Waiting;
                    string what = waiting.Count == 0 ? "no plug-in host request was waiting" : string.Join(", ", waiting.Select(w => $"{w.Op} for {w.Seconds:0.0} s"));
                    App.NoteCrash($"The window did not respond for 2 s; {what}; playing {(_status?.Playing == true ? "yes" : "no")}.");
                }
                if (ok) reported = false;
                await answered.Task;          // the next check once it answers again
                try { await Task.Delay(500, _stop.Token); } catch (TaskCanceledException) { return; }
            }
        }));
    }
}
