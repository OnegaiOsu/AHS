using System.Text.Json;
using System.Text.Json.Nodes;
using HSAssist.Plugins;
using NAudio.Vst3;

namespace HSAssist.PluginHost;

/// <summary>The plug-ins loaded in this host, by instance id, and the operations on them.</summary>
internal sealed class Plugins : IDisposable
{
    private readonly Dictionary<int, LoadedPlugin> _loaded = [];
    private readonly Dictionary<string, EditorWindow> _editors = [];
    private int _next;

    public Plugins(Control ui)
    {
        Ui = ui;
        Live = new(ui);
        Live.Releasing = CloseWindowsOf;
    }

    public Control Ui { get; }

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
    /// plug-in still exists. When the device itself is gone or now holds another plug-in, the window's state
    /// is not reported (it would overwrite the device's).
    /// </summary>
    private void CloseWindowsOf(Vst3Plugin plugin, bool keepState)
    {
        foreach (var editor in _editors.Values.Where(e => e.Shared && ReferenceEquals(e.Plugin, plugin)).ToList())
        {
            if (!keepState) editor.ReportState = false;
            editor.Close();
        }
    }
    /// <summary>Sends a line to the app (an event); set by the pipe.</summary>
    public Action<string> Send
    {
        get => _send;
        set
        {
            _send = value;
            global::HSAssist.PluginHost.Live.LiveEngine.OutputChanged = choice => Send(Protocol.Event(Ops.OutputChanged, choice));
        }
    }
    private Action<string> _send = _ => { };

    private static object? Busy(int ms) { Thread.Sleep(Math.Clamp(ms, 0, 60_000)); return null; }
    private static object? Crash() { FillMemory(unchecked((nint)0x7777_0000_0000), 16, 1); return null; }

    [System.Runtime.InteropServices.DllImport("ntdll.dll", EntryPoint = "RtlFillMemory")]
    private static extern void FillMemory(nint to, nint length, byte with);

    /// <summary>The live engine's state, or Stop, from the pipe thread (see Serve.Fast): both only read or set flags.</summary>
    public object? HandleFast(string op, JsonNode? args = null)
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



    public object? Handle(string op, JsonNode? args) => op switch
    {
        Ops.Hello => new HelloResult(Protocol.Version, Environment.ProcessId, "NAudio.Vst3 3.3.0"),
        Ops.Scan => Scan(Parse<ScanArgs>(args).Path),
        Ops.Load => Load(Parse<LoadArgs>(args)),
        Ops.Unload => Unload(Parse<InstanceArgs>(args).Instance),
        Ops.Parameters => ParametersOf(Get(Parse<InstanceArgs>(args).Instance)),
        Ops.SetParameter => SetParameter(Parse<SetParameterArgs>(args)),
        Ops.GetState => GetState(Parse<InstanceArgs>(args).Instance),
        Ops.SetState => SetState(Parse<StateBlob>(args)),
        Ops.Render => ChainRenderer.Render(Parse<RenderArgs>(args)),
        Ops.RenderNote => ChainRenderer.RenderNote(Parse<RenderNoteArgs>(args)),
        Ops.Benchmark => ChainRenderer.Benchmark(Parse<BenchmarkArgs>(args)),
        Ops.LiveOpen => Live.Open(Parse<LiveOutput>(args)),
        Ops.AsioInfo => Live.AsioInfo(Parse<AsioArgs>(args).Driver),
        Ops.DebugBusy => Busy((int?)args?["ms"] ?? 1000),
        Ops.DebugCrash => Crash(),
        Ops.AsioPanel => Live.AsioPanel(Parse<AsioArgs>(args).Driver),
        Ops.LiveClose => CloseLive(),
        Ops.LiveRelease => Live.ReleaseOutput(),
        Ops.LiveLoad => Live.Load(Parse<LiveArrangement>(args)),
        Ops.LivePlay => Live.Play(Parse<LivePlayArgs>(args)),
        Ops.LiveAt => Live.RestAt(Parse<LivePlayArgs>(args).From),
        Ops.LiveStop => Live.Stop(),
        Ops.LiveMix => Live.SetMix(Parse<LiveMix>(args)),
        Ops.LiveState => Live.State(),
        Ops.LivePreview => Live.Preview(Parse<LivePreviewArgs>(args)),
        Ops.LiveNotes => Live.Notes(Parse<LiveNotesArgs>(args)),
        Ops.LiveBounce => Bounce(Parse<LiveBounceArgs>(args)),
        Ops.LiveRender => LiveRender(Parse<LiveRenderArgs>(args)),
        Ops.OpenEditor => OpenEditor(Parse<OpenEditorArgs>(args)),
        Ops.EditorState => new StateBlob(0, Editor(Parse<EditorKey>(args).Key).StateNow()),
        Ops.CloseEditor => CloseEditor(Parse<EditorKey>(args).Key),
        Ops.SavePreset => Preset(Parse<PresetArgs>(args), save: true),
        Ops.DeviceParameters or Ops.SetDeviceParameters => DeviceParameters(Parse<DeviceParametersArgs>(args)),
        Ops.LoadPreset => Preset(Parse<PresetArgs>(args), save: false),
        _ => throw new InvalidOperationException($"Unknown operation \"{op}\"."),
    };

    private static T Parse<T>(JsonNode? args) =>
        args.Deserialize<T>(Protocol.Json) ?? throw new InvalidOperationException($"Missing arguments ({typeof(T).Name}).");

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

    private EditorWindow Editor(string key) =>
        _editors.TryGetValue(key, out var editor) ? editor : throw new InvalidOperationException("That plug-in's window is not open.");

    /// <summary>Opens a device's editor, or brings the open one to the front.</summary>
    private EditorInfo OpenEditor(OpenEditorArgs args)
    {
        if (_editors.TryGetValue(args.Key, out var open))
        {
            if (open.WindowState == FormWindowState.Minimized) open.WindowState = FormWindowState.Normal;
            open.Activate();
            var (w0, h0) = open.ViewSize;
            return new(args.Key, w0, h0, true);
        }
        var live = args.Lane is { } lane && args.Device is { } device ? Live.InstanceOf(lane, device) : null;
        var editor = new EditorWindow(args, live);
        editor.ClosedWithState += (window, state) =>
        {
            _editors.Remove(window.Key);
            if (window.Shared && window.ReportState && args.Lane is { } l && args.Device is { } d) Live.Adopt(l, d, state);
            Send(Protocol.Event(Ops.EditorClosed, new { key = window.Key, state }));
        };
        if (!editor.Open())
        {
            editor.Dispose();
            throw new InvalidOperationException($"{args.Title} has no editor window.");
        }
        _editors[args.Key] = editor;
        if (live is not null) editor.Settle = () => Live.Settle(live.Plugin, wait: true);
        if (live is not null) editor.Knobs = new Live.EditorKnobs(Live, live, args.Lane!, args.Device!, move => Send(Protocol.Event(Ops.KnobMoved, move)), set => Send(Protocol.Event(Ops.KnobsSet, set)));
        var (w, h) = editor.ViewSize;
        return new(args.Key, w, h, false);
    }

    /// <summary>
    /// A chain device's parameters (and any changes to them): on its open window's instance, so the
    /// window shows the change at once, or on a short-lived instance at the device's state.
    /// </summary>
    private DeviceParametersResult DeviceParameters(DeviceParametersArgs args)
    {
        if (args.Key is { } key && _editors.TryGetValue(key, out var editor))
            return Parameters(editor.Loaded, args, live: true, editor.StateNow);
        // The live engine's instance: a change is heard at once (and kept as the device's state).
        if (args.Lane is { } lane && args.Device is { } device && Live.InstanceOf(lane, device) is { } instance)
        {
            // The state is read once the change is in the processor: read at once, it could still be the one before.
            var result = Parameters(instance, args, live: true, () => { Live.Settle(instance.Plugin, wait: true); return instance.SaveState(); });
            Live.Adopt(lane, device, result.State);
            return result;
        }
        using var loaded = new LoadedPlugin(args.Path, args.ClassId, 44100, 512, HostOptions.Offline);
        FreshValues.Note(loaded.Plugin, args.Path, args.ClassId);
        if (args.State.Length > 0) loaded.LoadState(args.State);
        return Parameters(loaded, args, live: false, () =>
        {
            HostOptions.TakeValues(loaded);
            return loaded.SaveState();
        });
    }

    private static DeviceParametersResult Parameters(LoadedPlugin loaded, DeviceParametersArgs args, bool live, Func<string> state)
    {
        using var reading = Trail.Record.In(HostStep.Values, loaded.Number);
        var plugin = loaded.Plugin;
        foreach (var (id, value) in args.Values ?? [])
            if (plugin.Parameters.TryGetById(id, out var p) && p is not null) p.NormalizedValue = Math.Clamp(value, 0, 1);
        var list = Visible(plugin).Select(p => new ParameterInfo(p.Id, p.Title ?? "", p.Units ?? "", p.StepCount, FreshValues.Of(args.Path, args.ClassId, p.Id, p.DefaultNormalizedValue),
                                                                 p.NormalizedValue, p.CanAutomate, p.DisplayValue ?? "")).ToList();
        return new(list, state(), (int)plugin.LatencySamples, (int)Math.Min(int.MaxValue, plugin.TailSamples),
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
        if (_editors.TryGetValue(key, out var editor)) editor.Close();
        return null;
    }

    private object? Bounce(LiveBounceArgs args) => Live.Bounce(args);

    /// <summary>
    /// The renders the app asked to stop, by name. The pipe thread notes them at once, so one asked while its render still waits
    /// for the UI thread, or loads its plug-ins, counts too, and one that comes late stops no other render.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _stopped = new();

    private object? CloseLive() { Live.Close(); return null; }

    /// <summary>An arrangement through a throwaway offline engine, so playback on the real output carries on.</summary>
    private object? LiveRender(LiveRenderArgs args)
    {
        Func<bool>? stopped = args.Name is { } name ? () => _stopped.ContainsKey(name) : null;
        if (stopped?.Invoke() == true) { _stopped.TryRemove(args.Name!, out _); throw new OperationCanceledException("Stopped."); }
        global::HSAssist.PluginHost.Live.LiveEngine.Progress = f => Send(Protocol.Event(Ops.Progress, new { op = Ops.LiveRender, fraction = Math.Round(f, 3) }));
        try { return Render(args, stopped); }
        finally
        {
            global::HSAssist.PluginHost.Live.LiveEngine.Progress = null;
            if (args.Name is { } done) _stopped.TryRemove(done, out _);
        }
    }

    private object? Render(LiveRenderArgs args, Func<bool>? stopped)
    {
        // Stopped: playback's own instances render it (a heavy chain is not loaded a second time).
        if (args.OnLive && Live.HasMixer && !Live.Playing)
        {
            Live.ReleaseOutput();
            Live.Load(args.Arrangement);
            Live.SetMix(args.Mix);
            Live.Stopped = stopped;           // not during the load: playback's own engine always holds a whole arrangement
            try { return Live.Bounce(new LiveBounceArgs(args.From, args.Seconds, args.Output)); }
            finally
            {
                Live.Stopped = null;
                Live.SetMix(args.Mix with { Limit = true });      // what is previewed next is held under full scale again
            }
        }
        using var engine = new Live.LiveEngine(Ui) { Stopped = stopped };
        engine.Open(new LiveOutput("offline", SampleRate: args.SampleRate));
        engine.Load(args.Arrangement);
        engine.SetMix(args.Mix);
        return engine.Bounce(new LiveBounceArgs(args.From, args.Seconds, args.Output));
    }

    public void Dispose()
    {
        // Windows first: a shared one shows a live instance, whose view must be detached before the plug-in goes.
        foreach (var editor in _editors.Values.ToList()) editor.Close();
        Live.Dispose();
        foreach (int instance in _loaded.Keys.ToList()) Unload(instance);
    }
}
