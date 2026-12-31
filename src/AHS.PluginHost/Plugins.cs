using AHS.Plugins;
using NAudio.Vst3;

namespace AHS.PluginHost;

/// <summary>The plug-ins loaded in this host, by instance id, and the operations on them.</summary>
internal sealed class Plugins : IDisposable
{
    private readonly Dictionary<int, LoadedPlugin> _loaded = [];
    private readonly Dictionary<string, EditorWindow> _editors = [];
    private int _next;

    private readonly HostThread _thread;

    public Plugins(HostThread thread)
    {
        _thread = thread;
        Live = new(thread) { Releasing = CloseWindowsOf };
        Live.Given = (plugin, state) => { foreach (var editor in _editors.Values) if (ReferenceEquals(editor.Plugin, plugin)) editor.Settings?.Loaded(state); };
        Live.Returns = (plugin, id, value) => _editors.Values.FirstOrDefault(e => ReferenceEquals(e.Plugin, plugin))?.Knobs is not Live.EditorKnobs knobs || knobs.Returns(id, value);
    }

    /// <summary>The plug-in shown in a window of ours (its number in the record), or null: it is no plug-in's.</summary>
    public int? OfWindow(nint window)
    {
        foreach (var editor in _editors.Values) if (editor.IsHandleCreated && editor.Handle == window) return editor.Number;
        return null;
    }

    /// <summary>Live playback: the arrangement and its lane chains in the audio callback.</summary>
    public Live.LiveEngine Live { get; }

    /// <summary>
    /// A live instance is about to be disposed: a window showing it closes first, its view detached while the
    /// plug-in still exists. When the device itself is gone or now holds another plug-in, the window's last settings
    /// are not told (they would overwrite the device's).
    /// </summary>
    private void CloseWindowsOf(Vst3Plugin plugin, bool keepState)
    {
        foreach (var editor in _editors.Values.Where(e => e.Shared && ReferenceEquals(e.Plugin, plugin)).ToList())
        {
            if (!keepState) editor.Settings = null;
            editor.Shut();
        }
    }

    /// <summary>Closes a window: now, or as soon as nothing of a plug-in is under way (its own menu may be open).</summary>
    private void Close(EditorWindow editor)
    {
        editor.Going = true;
        _thread.WhenFree(() => { if (editor.Going) editor.Shut(); });
    }

    private object? LoadLive(LiveArrangement arrangement)
    {
        var loaded = Live.Load(arrangement);
        foreach (var own in _editors.Values.Where(e => !e.Shared && Playbacks(e) is not null).ToList()) _thread.WhenFree(() => GoOver(own));
        return loaded;
    }

    /// <summary>Playback's plug-in for a window's device (null: playback does not have it, or another one in its place).</summary>
    private LoadedPlugin? Playbacks(EditorWindow window) =>
        window.Args is { Lane: { } lane, Device: { } device } && Live.InstanceOf(lane, device) is { } live && live.Class.ClassId.ToString() == window.Args.ClassId ? live : null;

    /// <summary>
    /// A window opened while playback did not have its device (its track was frozen, or an arrangement could not be loaded) has a plug-in
    /// of its own. Now playback has it: the window opens again where it is, on the one that is heard.
    /// </summary>
    private void GoOver(EditorWindow own)
    {
        if (own.Going || _editors.GetValueOrDefault(own.Key) != own || Playbacks(own) is null) return;
        var place = own.Place;
        own.GoesOver = true;
        own.Shut();                         // tells its last settings, which playback's plug-in then gets from the app
        try { OpenEditor(own.Args with { Back = place }); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            HostLog.Line($"'{own.Text}' did not open again on playback's plug-in: {e.Message}");
            Send(Protocol.Event(Ops.EditorClosed, new EditorKey(own.Key)));
        }
    }

    /// <summary>Sends a line to the app (an event); set by the pipe.</summary>
    public Action<string> Send
    {
        get => _send;
        set
        {
            _send = value;
            global::AHS.PluginHost.Live.LiveEngine.OutputChanged = choice => Send(Protocol.Event(Ops.OutputChanged, choice));
        }
    }
    private Action<string> _send = _ => { };

    private sealed record BusyArgs(int? Ms);
    private static object? Busy(int ms) { Thread.Sleep(Math.Clamp(ms, 0, 60_000)); return null; }
    private static object? Crash() { FillMemory(unchecked((nint)0x7777_0000_0000), 16, 1); return null; }

    [System.Runtime.InteropServices.DllImport("ntdll.dll", EntryPoint = "RtlFillMemory")]
    private static extern void FillMemory(nint to, nint length, byte with);

    /// <summary>The live engine's state, or Stop, from the pipe thread (<see cref="Ops.AtOnce"/>): both only read or set flags.</summary>
    public object? HandleFast(string op, JsonText args = default)
    {
        if (op == Ops.LiveState) return Live.State();
        // Transport and audition only hand the audio thread a command (a flag, a gain set, a voice or note to start), never call a
        // plug-in: they run here at once, not behind a plug-in load or an editor opening on the UI thread.
        if (op == Ops.LivePlay) return Live.Play(Parse<LivePlayArgs>(args));
        if (op == Ops.LiveAt) return Live.RestAt(Parse<LivePlayArgs>(args).From);
        if (op == Ops.LiveMix) return Live.SetMix(Parse<LiveMix>(args));
        if (op == Ops.LivePreview) return Live.Preview(Parse<LivePreviewArgs>(args));
        if (op == Ops.LiveNotes) return Live.Notes(Parse<LiveNotesArgs>(args));
        if (op == Ops.CancelRender) { _stopped[Parse<CancelRenderArgs>(args).Name] = 0; return null; }
        return Live.Stop();
    }


    /// <summary>
    /// What a request has to do with playback's plug-ins. A window closes, and hands over its settings, whatever goes on: the app waits for
    /// that as it ends.
    /// </summary>
    internal static Touches With(string op) => op switch
    {
        Ops.LiveOpen or Ops.LiveRelease or Ops.LiveLoad or Ops.LiveBounce or Ops.LiveRender or Ops.AsioInfo => Touches.Changes,
        Ops.OpenEditor or Ops.DeviceParameters or Ops.SetDeviceParameters or Ops.AsioPanel => Touches.Needs,
        _ => Touches.Nothing,
    };

    public object? Handle(string op, JsonText args) => op switch
    {
        Ops.Hello => new HelloResult(Protocol.Version, Environment.ProcessId, "NAudio.Vst3 3.3.0"),
        Ops.Scan => Scan(Parse<ScanArgs>(args).Path),
        Ops.Load => Load(Parse<LoadArgs>(args)),
        Ops.Unload => Unload(Parse<InstanceArgs>(args).Instance),
        Ops.Parameters => ParametersOf(Get(Parse<InstanceArgs>(args).Instance)),
        Ops.SetParameter => SetParameter(Parse<SetParameterArgs>(args)),
        Ops.GetState => GetState(Parse<InstanceArgs>(args).Instance),
        Ops.SetState => SetState(Parse<StateBlob>(args)),
        Ops.Render => Stoppable(Parse<RenderArgs>(args), ChainRenderer.Render),
        Ops.RenderNote => Stoppable(Parse<RenderNoteArgs>(args), ChainRenderer.RenderNote),
        Ops.Benchmark => ChainRenderer.Benchmark(Parse<BenchmarkArgs>(args)),
        Ops.LiveOpen => Live.Open(Parse<LiveOutput>(args)),
        Ops.AsioInfo => Live.AsioInfo(Parse<AsioArgs>(args).Driver),
        Ops.DebugBusy => Busy(args.As<BusyArgs>()?.Ms ?? 1000),
        Ops.DebugCrash => Crash(),
        Ops.AsioPanel => Live.AsioPanel(Parse<AsioArgs>(args).Driver),
        Ops.LiveClose => CloseLive(),
        Ops.LiveRelease => Live.ReleaseOutput(),
        Ops.LiveLoad => LoadLive(Parse<LiveArrangement>(args)),
        Ops.LivePlay => Live.Play(Parse<LivePlayArgs>(args)),
        Ops.LiveAt => Live.RestAt(Parse<LivePlayArgs>(args).From),
        Ops.LiveStop => Live.Stop(),
        Ops.LiveMix => Live.SetMix(Parse<LiveMix>(args)),
        Ops.LiveState => Live.State(),
        Ops.LivePreview => Live.Preview(Parse<LivePreviewArgs>(args)),
        Ops.LiveNotes => Live.Notes(Parse<LiveNotesArgs>(args)),
        Ops.LiveBounce => Bounce(Parse<LiveBounceArgs>(args)),
        Ops.LiveRender => Stoppable(Parse<LiveRenderArgs>(args), LiveRender),
        Ops.OpenEditor => OpenEditor(Parse<OpenEditorArgs>(args)),
        Ops.KeepSettings => KeepSettings(Parse<KeepSettingsArgs>(args)),
        Ops.GiveSettings => GiveSettings(Parse<GivenSettings>(args)),
        Ops.CloseEditor => CloseEditor(Parse<EditorKey>(args).Key),
        Ops.SavePreset => Preset(Parse<PresetArgs>(args), save: true),
        Ops.DeviceParameters or Ops.SetDeviceParameters => DeviceParameters(Parse<DeviceParametersArgs>(args)),
        Ops.LoadPreset => Preset(Parse<PresetArgs>(args), save: false),
        _ => throw new InvalidOperationException($"Unknown operation \"{op}\"."),
    };

    private static T Parse<T>(JsonText args) =>
        args.As<T>() ?? throw new InvalidOperationException($"Missing arguments ({typeof(T).Name}).");

    private LoadedPlugin Get(int instance) =>
        _loaded.TryGetValue(instance, out var loaded) ? loaded : throw new InvalidOperationException($"No plug-in instance {instance} (the host may have restarted).");

    /// <summary>The audio classes in a module, without creating any of them.</summary>
    private static List<PluginClass> Scan(string path)
    {
        int number = Trail.Record.Add(Path.GetFileNameWithoutExtension(path), path, "", "");
        try
        {
            using var looking = Trail.Record.Do(HostStep.Scan, number);
            using var module = Vst3Module.Load(PluginScanner.Binary(path));
            Trail.LookAtFiles(path);
            string vendor = FactoryVendor(module);
            return module.GetClasses().Where(c => c.IsAudioModule).Select(c => ToClass(c, vendor)).ToList();
        }
        finally { Trail.Record.Gone(number); }
    }

    /// <summary>The vendor the module's factory names, for classes that leave theirs empty (FabFilter does).</summary>
    internal static string FactoryVendor(Vst3Module module)
    {
        try { return module.GetFactoryInfo().Vendor ?? ""; }
        catch (Exception e) when (e is not OutOfMemoryException) { return ""; }
    }

    private static PluginClass ToClass(Vst3ClassInfo c, string vendor) => new(
        c.ClassId.ToString() ?? "", c.Name ?? "", string.IsNullOrWhiteSpace(c.Vendor) ? vendor : c.Vendor, c.Version ?? "", c.Category ?? "",
        c.SubCategories ?? "", c.IsInstrument, c.IsEffect);

    private LoadResult Load(LoadArgs args)
    {
        var loaded = new LoadedPlugin(args.Path, args.ClassId, args.SampleRate, args.BlockSize, HostOptions.Offline);
        try
        {
            using var reading = Trail.Record.In(HostStep.Values, loaded.Number);
            var plugin = loaded.Plugin;
            bool hasEditor;
            using (var view = plugin.CreateView()) hasEditor = view is not null;
            var result = new LoadResult(++_next, loaded.Class.Name ?? "", loaded.Vendor, plugin.IsInstrument, (int)plugin.LatencySamples, (int)Math.Min(int.MaxValue, plugin.TailSamples),
                                        plugin.InputChannelCount, plugin.OutputChannelCount, Visible(plugin).Count(), hasEditor);
            _loaded[result.Instance] = loaded;
            return result;
        }
        catch
        {
            loaded.Dispose();
            throw;
        }
    }

    private object? Unload(int instance)
    {
        if (_loaded.Remove(instance, out var loaded)) loaded.Dispose();
        return null;
    }

    private static IEnumerable<Vst3Parameter> Visible(Vst3Plugin plugin) =>
        plugin.Parameters.Where(p => !p.IsBypass && !p.IsHidden && !p.IsReadOnly && !p.IsProgramChange);

    private static List<ParameterInfo> ParametersOf(LoadedPlugin loaded)
    {
        using var reading = Trail.Record.In(HostStep.Values, loaded.Number);
        return Visible(loaded.Plugin).Select(p => new ParameterInfo(p.Id, p.Title ?? "", p.Units ?? "", p.StepCount, p.DefaultNormalizedValue,
                                                                    p.NormalizedValue, p.CanAutomate, p.DisplayValue ?? "")).ToList();
    }

    private ParameterInfo SetParameter(SetParameterArgs args)
    {
        var loaded = Get(args.Instance);
        using var setting = Trail.Record.In(HostStep.Values, loaded.Number);
        var p = loaded.Plugin.Parameters.GetById(args.Id);
        p.NormalizedValue = Math.Clamp(args.Value, 0, 1);
        return new(p.Id, p.Title ?? "", p.Units ?? "", p.StepCount, p.DefaultNormalizedValue, p.NormalizedValue, p.CanAutomate, p.DisplayValue ?? "");
    }

    /// <summary>
    /// The plug-in's state. Parameter changes reach the processor only with a process call, so a
    /// little silence goes through first; otherwise the saved state misses the latest edits.
    /// </summary>
    private StateBlob GetState(int instance)
    {
        var loaded = Get(instance);
        HostOptions.TakeValues(loaded);
        return new(instance, loaded.SaveState());
    }

    private object? SetState(StateBlob blob)
    {
        Get(blob.Instance).LoadState(blob.State);
        return null;
    }

    /// <summary>What was changed in the open windows and is not told yet is told.</summary>
    private object? KeepSettings(KeepSettingsArgs args)
    {
        foreach (var editor in _editors.Values.ToList()) editor.Settings?.Now(args.Surely);
        return null;
    }

    /// <summary>
    /// The project's settings changed under a window (an undo). One that shows playback's plug-in gets them with the arrangement; the one of
    /// a frozen track has a plug-in of its own, which no arrangement reaches.
    /// </summary>
    private object? GiveSettings(GivenSettings given)
    {
        if (!_editors.TryGetValue(given.Key, out var editor) || editor.Shared || editor.Going || editor.Settings is not { } settings || PluginState.Same(settings.Stored, given.State)) return null;
        // Back to none saved: the ones it had at first.
        if ((given.State.Length > 0 ? given.State : editor.Initial) is not { Length: > 0 } state) return null;
        editor.Loaded.LoadState(state);
        settings.Loaded(given.State);
        return null;
    }

    /// <summary>A device in use has other settings (null: its plug-in does not hand them over). They are playback's from here on, and the app saves them.</summary>
    /// <param name="live">Playback's own instance of it (null: it is another one).</param>
    private void Tell(string key, string classId, string? lane, string? device, Vst3Plugin? live, string? state, bool byApp = false) =>
        Send(Protocol.Event(Ops.SettingsChanged, new DeviceSettings(key, classId, state, byApp, live is not null && state is not null ? Live.Adopt(lane!, device!, live, state) : 0)));

    /// <summary>Opens a device's editor, or brings the open one to the front.</summary>
    private EditorInfo OpenEditor(OpenEditorArgs args)
    {
        if (_editors.TryGetValue(args.Key, out var open))
        {
            open.Going = false;
            if (args.Back is null)
            {
                if (open.WindowState == FormWindowState.Minimized) open.WindowState = FormWindowState.Normal;
                open.Activate();
            }
            return Info(open, already: true);
        }
        var live = args.Lane is { } lane && args.Device is { } device ? Live.InstanceOf(lane, device) : null;
        var editor = new EditorWindow(args, live) { Playback = live is null ? null : Live };
        editor.Changed += (window, state, byApp) => Tell(window.Key, args.ClassId, args.Lane, args.Device, live?.Plugin, state, byApp);
        editor.Refuses += (window, why) =>
        {
            HostLog.Line($"'{window.Text}' does not hand over its settings: {why}");
            Tell(window.Key, args.ClassId, args.Lane, args.Device, live?.Plugin, null);
        };
        editor.HandOn += (window, on) => Send(Protocol.Event(Ops.EditorTouched, new EditorTouched(window.Key, on)));
        editor.Placed += window => Send(Protocol.Event(Ops.EditorMoved, new EditorPlace(window.Key, window.Left, window.Top)));
        // It has other settings than before, by itself or because of what was done in the window a while ago (from any thread).
        void Restart(Vst3Plugin plugin, int flags) => editor.Settings?.Says(values: false);
        editor.Asked += window => _thread.Post(() => Close(window));
        editor.Leaving += window =>
        {
            window.Plugin.RestartRequested -= Restart;
            _editors.Remove(window.Key);
            if (!window.GoesOver) Send(Protocol.Event(Ops.EditorClosed, new EditorKey(window.Key)));
        };
        // From here on, so that a plug-in that has one window only is not asked for another while this one opens.
        _editors[args.Key] = editor;
        bool opened = false;
        try { opened = editor.Open(); }
        finally { if (!opened) editor.Shut(); }
        if (!opened) throw new InvalidOperationException($"{args.Title} has no editor window.");
        var settings = editor.Settings = new SettingsWatch(editor, live is null ? args.State : Live.StateOf(args.Lane!, args.Device!) ?? args.State) { AtEnd = args.KeepAtEnd };
        editor.Plugin.RestartRequested += Restart;
        if (live is null) editor.Plugin.ControlMoved += (_, _) => settings.Says(values: true);
        else
            editor.Knobs = new Live.EditorKnobs(Live, live, args.Lane!, args.Device!, move =>
            {
                if (move.Points.Count > 0) { if (move.ByHand) settings.Turned(); else settings.Says(values: true); }
                Send(Protocol.Event(Ops.KnobMoved, move));
            }, set =>
            {
                settings.Says(values: true);
                Send(Protocol.Event(Ops.KnobsSet, set));
            });
        return Info(editor, already: false);
    }

    private static EditorInfo Info(EditorWindow editor, bool already)
    {
        var ((w, h), at) = (editor.ViewSize, editor.Location);
        return new(editor.Key, w, h, already, at.X, at.Y);
    }

    /// <summary>
    /// A chain device's parameters (and any changes to them): on its open window's instance, so the
    /// window shows the change at once, or on a short-lived instance at the device's state.
    /// </summary>
    private DeviceParametersResult DeviceParameters(DeviceParametersArgs args)
    {
        if (_editors.TryGetValue(args.Key, out var editor))
            return Parameters(editor.Loaded, args, live: true, () => { editor.Settings?.Set(); return null; });
        // The live engine's instance: a change is heard at once.
        if (args.Lane is { } lane && args.Device is { } device && Live.InstanceOf(lane, device) is { } instance)
            return Parameters(instance, args, live: true, () =>
            {
                // The state is read once the change is in the processor: read at once, it could still be the one before.
                Live.Settle(instance.Plugin, wait: true);
                string state = instance.SaveState();
                bool given = !PluginState.IsEmpty(state) || PluginState.IsEmpty(args.State) && !PluginState.IsEmpty(state, whole: true);
                Tell(args.Key, args.ClassId, lane, device, instance.Plugin, given ? state : null, byApp: true);
                return null;
            });
        using var loaded = new LoadedPlugin(args.Path, args.ClassId, 44100, 512, HostOptions.Offline);
        FreshValues.Note(loaded.Plugin, args.Path, args.ClassId);
        if (args.State.Length > 0) loaded.LoadState(args.State);
        return Parameters(loaded, args, live: false, () =>
        {
            HostOptions.TakeValues(loaded);
            return loaded.SaveState();
        });
    }

    /// <param name="set">After values were set: their part in the settings (which it returns, or tells the app).</param>
    private static DeviceParametersResult Parameters(LoadedPlugin loaded, DeviceParametersArgs args, bool live, Func<string?> set)
    {
        using var reading = Trail.Record.In(HostStep.Values, loaded.Number);
        var plugin = loaded.Plugin;
        foreach (var (id, value) in args.Values ?? [])
            if (plugin.Parameters.TryGetById(id, out var p) && p is not null) p.NormalizedValue = Math.Clamp(value, 0, 1);
        var list = Visible(plugin).Select(p => new ParameterInfo(p.Id, p.Title ?? "", p.Units ?? "", p.StepCount, FreshValues.Of(args.Path, args.ClassId, p.Id, p.DefaultNormalizedValue),
                                                                 p.NormalizedValue, p.CanAutomate, p.DisplayValue ?? "")).ToList();
        return new(list, args.Values is { Count: > 0 } ? set() : null, (int)plugin.LatencySamples, (int)Math.Min(int.MaxValue, plugin.TailSamples),
                   plugin.InputChannelCount, plugin.OutputChannelCount, live);
    }

    /// <summary>
    /// Writes a state as a Steinberg .vstpreset (any VST3 host can load it), or reads one and returns
    /// the plug-in's state after loading it.
    /// </summary>
    private static StateBlob Preset(PresetArgs args, bool save)
    {
        using var loaded = new LoadedPlugin(args.Path, args.ClassId, 44100, 512, HostOptions.Offline);
        if (args.State.Length > 0) loaded.LoadState(args.State);
        if (save)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(args.File))!);
            using (Trail.Record.Do(HostStep.SettingsOut, loaded.Number)) loaded.Plugin.SavePreset(args.File);
            return new(0, args.State);
        }
        using (Trail.Record.Do(HostStep.SettingsIn, loaded.Number)) loaded.Plugin.LoadPreset(args.File);
        HostOptions.TakeValues(loaded);
        return new(0, loaded.SaveState());
    }

    private object? CloseEditor(string key)
    {
        if (!_editors.TryGetValue(key, out var editor)) return null;
        Close(editor);
        // It stays a moment: what was changed in it until now is told with the answer all the same.
        editor.Settings?.Now();
        return null;
    }

    private object? Bounce(LiveBounceArgs args) => Live.Bounce(args);

    /// <summary>
    /// The renders the app asked to stop, by name. The pipe thread notes them at once, so one asked while its render still waits
    /// for the UI thread, or loads its plug-ins, counts too, and one that comes late stops no other render.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _stopped = new();

    /// <summary>Runs a render that the app may stop: before it begins nothing is loaded for it, and then at the next block of sound.</summary>
    private object? Stoppable<T>(T args, Func<T, Func<bool>?, object?> render) where T : INamedRender
    {
        if (args.Name is not { } name) return render(args, null);
        try
        {
            if (_stopped.ContainsKey(name)) throw new OperationCanceledException("Stopped.");
            return render(args, () => _stopped.ContainsKey(name));
        }
        finally { _stopped.TryRemove(name, out _); }
    }

    /// <summary>Answered at once: a load may stand still at a plug-in's dialog, and the app ends without waiting for that. It closes after the load then.</summary>
    private object? CloseLive() { _thread.Post(Live.Close, Touches.Changes); return null; }

    /// <summary>An arrangement through a throwaway offline engine, so playback on the real output carries on.</summary>
    private object? LiveRender(LiveRenderArgs args, Func<bool>? stopped)
    {
        global::AHS.PluginHost.Live.LiveEngine.Progress = f => Send(Protocol.Event(Ops.Progress, new RenderedSoFar(Ops.LiveRender, Math.Round(f, 3))));
        try { return Render(args, stopped); }
        finally { global::AHS.PluginHost.Live.LiveEngine.Progress = null; }
    }

    private object? Render(LiveRenderArgs args, Func<bool>? stopped)
    {
        // Stopped: playback's own instances render it (a heavy chain is not loaded a second time), unless this process was started
        // again meanwhile and has none, or runs at another rate than the arrangement was made for.
        if (args.OnLive && Live.Rate == args.SampleRate && !Live.Playing)
        {
            Live.ReleaseOutput();
            Live.Load(args.Arrangement, strict: true);
            Live.SetMix(args.Mix);
            Live.Stopped = stopped;           // not during the load: playback's own engine always holds a whole arrangement
            try { return Live.Bounce(new LiveBounceArgs(args.From, args.Seconds, args.Output)); }
            finally
            {
                Live.Stopped = null;
                Live.SetMix(args.Mix with { Limit = true });      // what is previewed next is held under full scale again
            }
        }
        using var engine = new Live.LiveEngine(null) { Stopped = stopped };
        engine.Open(new LiveOutput("offline", SampleRate: args.SampleRate));
        engine.Load(args.Arrangement, strict: true);
        engine.SetMix(args.Mix);
        return engine.Bounce(new LiveBounceArgs(args.From, args.Seconds, args.Output));
    }

    /// <summary>Everything goes: the process ends after this.</summary>
    public void Dispose()
    {
        // Windows first: a shared one shows a live instance, whose view must be detached before the plug-in goes.
        foreach (var editor in _editors.Values.ToList()) editor.Shut();
        Live.Dispose();
        foreach (int instance in _loaded.Keys.ToList()) Unload(instance);
    }
}
