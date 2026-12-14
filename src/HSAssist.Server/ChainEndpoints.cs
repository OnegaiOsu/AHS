using HSAssist.Core.Audio;
using HSAssist.Osu;
using HSAssist.Osu.Effects;
using HSAssist.Plugins;

namespace HSAssist.Server;

/// <summary>
/// Each lane's plug-in chain (chains.json in the project folder), the routes that change it, and
/// the offline render the export uses: the lane's sample through its active devices, in the
/// plug-in host.
/// </summary>
public static class ChainEndpoints
{
    public static string PathOf(ProjectSession p) => Path.Combine(p.OutDir, ChainFile.DefaultName);
    public static ChainFile Load(ProjectSession p) => ChainFile.Load(PathOf(p));
    public static RenderRules Rules() => new(CapSeconds: AppSettings.Load().TailCapSeconds);
    private static readonly TimeSpan RenderTimeout = TimeSpan.FromSeconds(120);

    /// <summary>
    /// The chain as a function the bouncer calls once per distinct sound. Built-in devices (Utility,
    /// Limiter) run here; each run of plug-ins between them goes to the host as a float WAV and comes
    /// back rendered. What a render reports (clipping, a tail cut at the cap) becomes an export warning.
    /// </summary>
    public static Func<AudioBuffer, AudioBuffer> Renderer(PluginService plugins, string lane, LaneChain chain, RenderRules rules,
                                                          string folder, List<ApplyWarning> notes,
                                                          IReadOnlyList<KeyValuePair<string, double>>? parameterValues = null)
    {
        // Automated plug-in parameters ("deviceId:parameterId" = value), by device.
        var overrides = (parameterValues ?? [])
            .Select(kv => (Parts: kv.Key.Split(':'), kv.Value))
            .Where(x => x.Parts.Length == 2 && uint.TryParse(x.Parts[1], out _))
            .GroupBy(x => x.Parts[0])
            .ToDictionary(g => g.Key, g => g.ToDictionary(x => uint.Parse(x.Parts[1]), x => x.Value));
        // Consecutive plug-ins render in one host call; a built-in device splits the run.
        var steps = new List<(ISampleEffect? Native, List<ChainDevice> Plugins)>();
        foreach (var d in chain.Active)
        {
            if (LaneChain.IsNative(d)) steps.Add((NativeDevices.Create(d.Path, d.State), []));
            else if (steps.Count > 0 && steps[^1].Native is null) steps[^1].Plugins.Add(d);
            else steps.Add((null, [d]));
        }
        return audio =>
        {
            foreach (var (native, run) in steps)
                audio = native is not null ? native.Process(audio) : RenderInHost(plugins, lane, run, rules, folder, notes, audio, overrides);
            return audio;
        };
    }

    private static AudioBuffer RenderInHost(PluginService plugins, string lane, List<ChainDevice> run, RenderRules rules,
                                            string folder, List<ApplyWarning> notes, AudioBuffer audio,
                                            Dictionary<string, Dictionary<uint, double>> overrides)
    {
        var devices = run.Select(d => new RenderDevice(d.Path, d.ClassId, d.State, overrides.GetValueOrDefault(d.Id))).ToList();
        string names = string.Join(" → ", run.Select(d => d.Name));
        Directory.CreateDirectory(folder);
        string id = Guid.NewGuid().ToString("N")[..12];
        string input = Path.Combine(folder, $"in-{id}.wav"), output = Path.Combine(folder, $"out-{id}.wav");
        try
        {
            AudioFile.WriteWav(input, audio);
            var result = plugins.Host.CallAsync<RenderResult>(Ops.Render, new RenderArgs(devices, input, output, rules), RenderTimeout)
                .GetAwaiter().GetResult();
            if (result.PeakDb > 0)
                notes.Add(new("plugin-clip", $"{lane}: {names} peaks at +{result.PeakDb:0.0} dBFS; the exported file is clipped there. Turn its output down or add the Limiter."));
            if (result.TailCapped)
                notes.Add(new("plugin-tail", $"{lane}: {names} still rings after {rules.CapSeconds:0.##} s; the tail is cut at the cap (Settings)."));
            return AudioFile.Read(output);
        }
        catch (Exception e) when (e is PluginHostException or PluginHostCrashedException)
        {
            throw new InvalidOperationException($"{lane}: rendering through {names} failed: {e.Message}", e);
        }
        finally
        {
            File.Delete(input);
            File.Delete(output);
        }
    }

    private static PluginService? Plugins;

    private static object View(ChainFile chains, string outDir) => new
    {
        lanes = chains.Lanes.ToDictionary(kv => kv.Key, kv => kv.Value.Devices.Select(d => new
        {
            d.Id, d.Path, d.ClassId, d.Name, d.Vendor, d.Bypass, stateBytes = (d.State.Length * 3) / 4,
            open = Plugins?.IsOpen(PluginService.EditorKey(outDir, kv.Key, d.Id)) == true,
            missing = !LaneChain.Installed(d),
            state = LaneChain.IsNative(d) ? d.State : null,     // a built-in device's settings (JSON)
        })),
        rolls = chains.Lanes.ToDictionary(kv => kv.Key, kv => kv.Value.Roll),
        instruments = chains.Lanes.Where(kv => kv.Value.Instrument is not null).ToDictionary(kv => kv.Key, kv => new
        {
            kv.Value.Instrument!.Id, kv.Value.Instrument.Path, kv.Value.Instrument.ClassId, kv.Value.Instrument.Name, kv.Value.Instrument.Vendor,
            kv.Value.Instrument.Bypass, missing = !LaneChain.Installed(kv.Value.Instrument),
            open = Plugins?.IsOpen(PluginService.EditorKey(outDir, kv.Key, kv.Value.Instrument.Id)) == true,
            kv.Value.Note, kv.Value.Velocity, kv.Value.LengthSeconds, kv.Value.WarmupMs,
        }),
        lostEditors = Plugins?.LostEditors,
    };

    /// <summary>One lock for every change to chains.json (the routes, the app, and states from closing windows).</summary>
    internal static readonly object Gate = new();

    /// <summary>A device's state from its editor (when the window closes, or before an export).</summary>
    /// <summary>A device of the lane by id: one of its effects, or its instrument.</summary>
    public static ChainDevice? Find(LaneChain chain, string id) =>
        chain.Devices.FirstOrDefault(d => d.Id == id) ?? (chain.Instrument?.Id == id ? chain.Instrument : null);

    public static void SetState(string outDir, string lane, string id, string state)
    {
        lock (Gate)
        {
            string path = Path.Combine(outDir, ChainFile.DefaultName);
            var chains = ChainFile.Load(path);
            if (chains.Of(lane).Instrument is { } instrument && instrument.Id == id)
            {
                if (instrument.State == state) return;
                chains.Lanes[lane] = chains.Of(lane) with { Instrument = instrument with { State = state } };
                chains.Save(path);
                return;
            }
            var list = chains.Of(lane).Devices;
            int at = list.FindIndex(d => d.Id == id);
            if (at < 0 || list[at].State == state) return;
            list[at] = list[at] with { State = state };
            chains.Lanes[lane] = chains.Of(lane) with { Devices = list };
            chains.Save(path);
        }
    }

    /// <summary>
    /// The lane's instrument note as a one-shot file (16-bit WAV, rendered in the host when missing
    /// and <paramref name="render"/>), or null when the lane plays its sample.
    /// </summary>
    public static string? NoteFile(ProjectSession p, PluginService? plugins, string lane, bool render, List<ApplyWarning>? notes = null)
    {
        var chain = Load(p).Of(lane);
        var rules = Rules();
        if (chain.Instrument is { Bypass: false } missing && !LaneChain.Installed(missing))
            notes?.Add(new("instrument-missing", $"{lane}: {missing.Name} is not installed on this computer; the lane plays its sample instead."));
        if (chain.NoteKey(rules) is not { } key || chain.Instrument is not { } instrument) return null;
        string name = string.Concat(instrument.Name.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').Take(20));
        string path = Path.Combine(OsuEndpoints.WorkFolder(p), "bounce", "notes", $"{name}-n{chain.Note}-{key}.wav");
        if (!render || File.Exists(path)) return path;
        if (plugins is null) throw new InvalidOperationException("The plug-in host is needed to play this lane's instrument.");
        string temp = path + ".float.wav";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var result = plugins.Host.CallAsync<RenderResult>(Ops.RenderNote,
                new RenderNoteArgs(new(instrument.Path, instrument.ClassId, instrument.State), chain.Note, chain.Velocity, chain.LengthSeconds,
                                   temp, rules, WarmupMs: chain.WarmupMs), TimeSpan.FromSeconds(180)).GetAwaiter().GetResult();
            if (result.PeakDb < -100)
                notes?.Add(new("instrument-silent", $"{lane}: {instrument.Name} played nothing for note {chain.Note}; load a sound or kit in its window, or give it more load time."));
            if (result.PeakDb > 0)
                notes?.Add(new("instrument-clip", $"{lane}: {instrument.Name} peaks at +{result.PeakDb:0.0} dBFS; turn it down or lower the velocity."));
            SampleBouncer.Save(path, AudioFile.Read(temp));
            return path;
        }
        catch (Exception e) when (e is PluginHostException or PluginHostCrashedException)
        {
            throw new InvalidOperationException($"{lane}: {instrument.Name} failed to play its note: {e.Message}", e);
        }
        finally { File.Delete(temp); }
    }

    /// <summary>The lane's first sample as the audition plays it into the plug-in: its sample box, at 44.1 kHz, as float WAV.</summary>
    internal static string AuditionSample(ProjectSession p, PluginService plugins, string lane)
    {
        string source = NoteFile(p, plugins, lane, render: true) ?? p.LaneSamples(lane).Files.FirstOrDefault()
                        ?? throw new InvalidOperationException("This lane has no sample to play.");
        var trim = ClipEndpoints.Load(p).GetValueOrDefault(lane) ?? new SampleTrim();
        var audio = SampleBouncer.Trim(AudioFile.Read(source), trim);
        if (audio.SampleRate != 44100) audio = Resampler.Resample(audio, 44100);
        string folder = Path.Combine(OsuEndpoints.WorkFolder(p), "audition");
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, $"{string.Concat(lane.Where(char.IsLetterOrDigit))}.wav");
        AudioFile.WriteWav(path, audio);
        return path;
    }

    /// <summary>The chains as the web UI reads them (with which windows are open and which plug-ins are missing).</summary>
    public static object ViewOf(ProjectSession p, PluginService plugins) { Plugins = plugins; return View(Load(p), p.OutDir); }

    private static async Task<IResult> Json(ProjectSession p, PluginService plugins, Func<Task> action)
    {
        Plugins = plugins;
        try { await action(); return Results.Json(View(Load(p), p.OutDir)); }
        catch (Exception e) when (e is InvalidOperationException or PluginHostException or PluginHostCrashedException or FileNotFoundException or IOException)
        {
            return Results.BadRequest(new { error = e.Message });
        }
    }

    public static void MapChains(this RouteGroupBuilder api)
    {
        api.MapGet("/chains", (AppState s, PluginService plugins) => s.Session is { } p ? Results.Json(ViewOf(p, plugins)) : Results.NotFound());
        api.MapPost("/chains/{lane}/devices/{id}/editor", (AppState s, PluginService plugins, Playback.NativeEngine engine, string lane, string id) =>
            s.Session is { } p ? Json(p, plugins, () => Chains.OpenEditor(p, plugins, engine, lane, id)) : Task.FromResult(Results.NotFound()));
        api.MapDelete("/chains/{lane}/devices/{id}/editor", (AppState s, PluginService plugins, string lane, string id) =>
            s.Session is { } p ? Json(p, plugins, () => Chains.CloseEditor(p, plugins, lane, id)) : Task.FromResult(Results.NotFound()));
        api.MapPost("/chains/{lane}/devices/{id}/audition", async (AppState s, PluginService plugins, Playback.NativeEngine engine, string lane, string id) =>
        {
            if (s.Session is not { } p) return Results.NotFound();
            try { var notes = await Chains.Audition(p, plugins, engine, lane); return Results.Json(new { notes, engine = engine.State() }); }
            catch (Exception e) when (e is InvalidOperationException or PluginHostException or PluginHostCrashedException or IOException or System.Runtime.InteropServices.COMException)
            { return Results.BadRequest(new { error = e.Message }); }
        });
        api.MapPost("/chains/{lane}/devices", (AppState s, PluginService plugins, string lane, AddDevice request) =>
            s.Session is { } p ? Json(p, plugins, () => Chains.AddDevice(p, plugins, lane, request.Path, request.ClassId, request.Index)) : Task.FromResult(Results.NotFound()));
        api.MapPut("/chains/{lane}/devices/{id}", (AppState s, PluginService plugins, string lane, string id, DeviceChange request) =>
            s.Session is { } p ? Json(p, plugins, () => { Chains.ChangeDevice(p, lane, id, request.Bypass, request.Index, request.State); return Task.CompletedTask; }) : Task.FromResult(Results.NotFound()));
        api.MapGet("/chains/{lane}/devices/{id}/parameters", (AppState s, PluginService plugins, Playback.NativeEngine engine, string lane, string id) =>
            Parameters(s, plugins, engine, lane, id, null));
        api.MapPut("/chains/{lane}/devices/{id}/parameters", (AppState s, PluginService plugins, string lane, string id, Dictionary<uint, double> values) =>
            Parameters(s, plugins, null, lane, id, values));
        api.MapPut("/chains/{lane}/instrument", (AppState s, PluginService plugins, string lane, AddDevice request) =>
            s.Session is { } p ? Json(p, plugins, () => Chains.SetInstrument(p, plugins, lane, request.Path, request.ClassId)) : Task.FromResult(Results.NotFound()));
        api.MapPut("/chains/{lane}/instrument/settings", (AppState s, PluginService plugins, string lane, InstrumentSettings request) =>
            s.Session is { } p ? Json(p, plugins, () => { Chains.InstrumentSettings(p, lane, request); return Task.CompletedTask; }) : Task.FromResult(Results.NotFound()));
        api.MapDelete("/chains/{lane}/instrument", (AppState s, PluginService plugins, string lane) =>
            s.Session is { } p ? Json(p, plugins, () => { Chains.RemoveInstrument(p, lane); return Task.CompletedTask; }) : Task.FromResult(Results.NotFound()));
        api.MapPost("/chains/{lane}/reroll", (AppState s, PluginService plugins, string lane) =>
            s.Session is { } p ? Json(p, plugins, () => { Chains.Reroll(p, lane); return Task.CompletedTask; }) : Task.FromResult(Results.NotFound()));
        api.MapPost("/chains/{lane}/devices/{id}/preset", async (AppState s, PluginService plugins, string lane, string id, PresetFile request) =>
        {
            if (s.Session is not { } p) return Results.NotFound();
            try { return Results.Json(new { file = await Chains.SavePreset(p, plugins, lane, id, request.File) }); }
            catch (Exception e) when (e is InvalidOperationException or PluginHostException or PluginHostCrashedException) { return Results.BadRequest(new { error = e.Message }); }
        });
        api.MapPut("/chains/{lane}/devices/{id}/preset", (AppState s, PluginService plugins, string lane, string id, PresetFile request) =>
            s.Session is { } p ? Json(p, plugins, () => Chains.LoadPreset(p, plugins, lane, id, request.File)) : Task.FromResult(Results.NotFound()));
        api.MapDelete("/chains/{lane}/devices/{id}", (AppState s, PluginService plugins, string lane, string id) =>
            s.Session is { } p ? Json(p, plugins, () => { Chains.RemoveDevice(p, lane, id); return Task.CompletedTask; }) : Task.FromResult(Results.NotFound()));
    }

    private static async Task<IResult> Parameters(AppState s, PluginService plugins, Playback.NativeEngine? engine, string lane, string id, Dictionary<uint, double>? values)
    {
        if (s.Session is not { } p) return Results.NotFound();
        try
        {
            var result = await Chains.Parameters(p, plugins, engine, lane, id, values);
            return Results.Json(new
            {
                result.Parameters, result.LatencySamples, result.TailSamples, result.Inputs, result.Outputs, result.Live,
                stateBytes = (result.State.Length * 3) / 4,
            });
        }
        catch (Exception e) when (e is InvalidOperationException or PluginHostException or PluginHostCrashedException) { return Results.BadRequest(new { error = e.Message }); }
    }

    public sealed record AddDevice(string Path, string ClassId, int? Index);
    public sealed record PresetFile(string? File);
    public sealed record InstrumentSettings(int? Note, double? Velocity, double? LengthSeconds, int? WarmupMs, bool? Bypass);
    public sealed record DeviceChange(bool? Bypass, int? Index, string? State);
}

/// <summary>
/// Changes to a project's plug-in chains (chains.json), as plain calls: the web routes and the app
/// both use these. A message for the user comes as an <see cref="InvalidOperationException"/>.
/// </summary>
public static class Chains
{
    private static object Gate => ChainEndpoints.Gate;

    public static ChainFile Load(ProjectSession p) => ChainEndpoints.Load(p);

    private static ChainFile Change(ProjectSession p, string lane, Func<List<ChainDevice>, List<ChainDevice>> change)
    {
        lock (Gate)
        {
            var chains = Load(p);
            var current = chains.Of(lane);
            var next = change([.. current.Devices]);
            if (next.Count == 0 && current.Instrument is null) chains.Lanes.Remove(lane);
            else chains.Lanes[lane] = current with { Devices = next };
            chains.Save(ChainEndpoints.PathOf(p));
            return chains;
        }
    }

    private static ChainDevice Device(ProjectSession p, string lane, string id) =>
        ChainEndpoints.Find(Load(p).Of(lane), id) ?? throw new InvalidOperationException("No such device.");

    /// <summary>Opens the device's editor window (on the instance live playback plays, even before Play), or brings it to the front.</summary>
    public static async Task OpenEditor(ProjectSession p, PluginService plugins, Playback.NativeEngine engine, string lane, string id)
    {
        try { engine.Prepare(p); }
        catch (Exception e) when (e is PluginHostException or PluginHostCrashedException or InvalidOperationException or IOException) { /* the window still opens */ }
        var device = Device(p, lane, id);
        string key = PluginService.EditorKey(p.OutDir, lane, id);
        await plugins.Host.CallAsync<EditorInfo>(Ops.OpenEditor,
            new OpenEditorArgs(key, device.Path, device.ClassId, device.State, $"{device.Name} · {lane}", plugins.Owner, lane, id), TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        plugins.EditorOpened(key, p.OutDir, lane, id);
    }

    public static Task CloseEditor(ProjectSession p, PluginService plugins, string lane, string id) =>
        plugins.Host.CallAsync(Ops.CloseEditor, new EditorKey(PluginService.EditorKey(p.OutDir, lane, id)), TimeSpan.FromSeconds(10));

    /// <summary>Hear: the lane's sample through the lane's chain as the open windows have it now (rendered in about 0.2 s), on the app's output. Returns render notes.</summary>
    public static async Task<List<string>> Audition(ProjectSession p, PluginService plugins, Playback.NativeEngine engine, string lane)
    {
        await plugins.SyncOpenEditors(p.OutDir).ConfigureAwait(false);
        var chain = Load(p).Of(lane);
        if (chain.Active.Count == 0) throw new InvalidOperationException("Every device on this lane is off.");
        string input = ChainEndpoints.AuditionSample(p, plugins, lane);
        string output = Path.ChangeExtension(input, ".fx.wav");
        var notes = new List<ApplyWarning>();
        var rendered = await Task.Run(() => ChainEndpoints.Renderer(plugins, lane, chain, ChainEndpoints.Rules(), Path.Combine(OsuEndpoints.WorkFolder(p), "audition"), notes)(AudioFile.Read(input))).ConfigureAwait(false);
        AudioFile.WriteWav(output, rendered);
        engine.Preview(output, 0, 0, 0, $"chain:{lane}");
        return notes.Select(n => n.Text).ToList();
    }

    /// <summary>Adds a plug-in (or a built-in device) at the end of the lane's chain, or at <paramref name="index"/>, with its default state.</summary>
    public static async Task AddDevice(ProjectSession p, PluginService plugins, string lane, string path, string classId, int? index)
    {
        if (NativeDevices.IsNative(path))
        {
            var native = new ChainDevice(Guid.NewGuid().ToString("N")[..8], path, "", NativeDevices.NameOf(path), "HSAssist", NativeDevices.DefaultState(path));
            Change(p, lane, list => { list.Insert(Math.Clamp(index ?? list.Count, 0, list.Count), native); return list; });
            return;
        }
        var host = plugins.Host;
        var loaded = await host.CallAsync<LoadResult>(Ops.Load, new LoadArgs(path, classId, 44100, 512), TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        try
        {
            if (loaded.IsInstrument) throw new InvalidOperationException($"{loaded.Name} is an instrument; a lane's chain takes effects (an instrument goes on a MIDI track).");
            var state = await host.CallAsync<StateBlob>(Ops.GetState, new InstanceArgs(loaded.Instance), TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            var device = new ChainDevice(Guid.NewGuid().ToString("N")[..8], path, classId, loaded.Name, loaded.Vendor, state.State);
            Change(p, lane, list => { list.Insert(Math.Clamp(index ?? list.Count, 0, list.Count), device); return list; });
        }
        finally { await host.CallAsync(Ops.Unload, new InstanceArgs(loaded.Instance), TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
    }

    /// <summary>Bypass, position, or (a built-in device's) settings JSON.</summary>
    public static void ChangeDevice(ProjectSession p, string lane, string id, bool? bypass, int? index, string? state) => Change(p, lane, list =>
    {
        int at = list.FindIndex(d => d.Id == id);
        if (at < 0) return list;
        var device = list[at] with
        {
            Bypass = bypass ?? list[at].Bypass,
            State = state is not null && LaneChain.IsNative(list[at]) ? state : list[at].State,
        };
        list.RemoveAt(at);
        list.Insert(Math.Clamp(index ?? at, 0, list.Count), device);
        return list;
    });

    public static void RemoveDevice(ProjectSession p, string lane, string id) => Change(p, lane, list => { list.RemoveAll(d => d.Id == id); return list; });

    /// <summary>A plug-in device's parameters (from its open window when there is one); with values, sets them (normalised 0..1) first.</summary>
    public static async Task<DeviceParametersResult> Parameters(ProjectSession p, PluginService plugins, Playback.NativeEngine? engine, string lane, string id, Dictionary<uint, double>? values)
    {
        if (engine is not null)
            try { engine.Prepare(p); } catch (Exception e) when (e is PluginHostException or PluginHostCrashedException or InvalidOperationException or IOException) { /* a short-lived instance then */ }
        var device = Device(p, lane, id);
        if (LaneChain.IsNative(device)) throw new InvalidOperationException("A built-in device has no plug-in parameters.");
        if (!LaneChain.Installed(device)) throw new InvalidOperationException($"{device.Name} is not installed on this computer.");
        string key = PluginService.EditorKey(p.OutDir, lane, id);
        var result = await plugins.Host.CallAsync<DeviceParametersResult>(values is null ? Ops.DeviceParameters : Ops.SetDeviceParameters,
            new DeviceParametersArgs(device.Path, device.ClassId, device.State, plugins.IsOpen(key) ? key : null, values, lane, id), TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        if (values is { Count: > 0 }) ChainEndpoints.SetState(p.OutDir, lane, id, result.State);
        return result;
    }

    /// <summary>The lane's instrument: a plug-in instrument plays the lane's note instead of its sample.</summary>
    public static async Task SetInstrument(ProjectSession p, PluginService plugins, string lane, string path, string classId)
    {
        var host = plugins.Host;
        var loaded = await host.CallAsync<LoadResult>(Ops.Load, new LoadArgs(path, classId, 44100, 512), TimeSpan.FromSeconds(60)).ConfigureAwait(false);
        try
        {
            if (!loaded.IsInstrument) throw new InvalidOperationException($"{loaded.Name} is an effect; add it to the chain instead.");
            var state = await host.CallAsync<StateBlob>(Ops.GetState, new InstanceArgs(loaded.Instance), TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            var device = new ChainDevice("instrument", path, classId, loaded.Name, loaded.Vendor, state.State);
            lock (Gate)
            {
                var chains = Load(p);
                int note = p.Lanes.FirstOrDefault(l => l.Id.Equals(lane, StringComparison.OrdinalIgnoreCase))?.Note ?? 60;
                chains.Lanes[lane] = chains.Of(lane) with { Instrument = device, Note = note };
                chains.Save(ChainEndpoints.PathOf(p));
            }
        }
        finally { await host.CallAsync(Ops.Unload, new InstanceArgs(loaded.Instance), TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
    }

    public static void InstrumentSettings(ProjectSession p, string lane, ChainEndpoints.InstrumentSettings request)
    {
        lock (Gate)
        {
            var chains = Load(p);
            var chain = chains.Of(lane);
            if (chain.Instrument is not { } instrument) throw new InvalidOperationException("This lane has no instrument.");
            chains.Lanes[lane] = chain with
            {
                Note = Math.Clamp(request.Note ?? chain.Note, 0, 127),
                Velocity = Math.Clamp(request.Velocity ?? chain.Velocity, 0.01, 1),
                LengthSeconds = Math.Clamp(request.LengthSeconds ?? chain.LengthSeconds, 0.01, 10),
                WarmupMs = Math.Clamp(request.WarmupMs ?? chain.WarmupMs, 0, 30000),
                Instrument = instrument with { Bypass = request.Bypass ?? instrument.Bypass },
            };
            chains.Save(ChainEndpoints.PathOf(p));
        }
    }

    public static void RemoveInstrument(ProjectSession p, string lane)
    {
        lock (Gate)
        {
            var chains = Load(p);
            var chain = chains.Of(lane) with { Instrument = null };
            if (chain.Devices.Count == 0) chains.Lanes.Remove(lane); else chains.Lanes[lane] = chain;
            chains.Save(ChainEndpoints.PathOf(p));
        }
    }

    /// <summary>Re-roll: every sound of the lane renders anew on the next export.</summary>
    public static void Reroll(ProjectSession p, string lane)
    {
        lock (Gate)
        {
            var chains = Load(p);
            if (!chains.Lanes.TryGetValue(lane, out var chain)) throw new InvalidOperationException("This lane has no plug-ins.");
            chains.Lanes[lane] = chain with { Roll = chain.Roll + 1 };
            chains.Save(ChainEndpoints.PathOf(p));
        }
    }

    /// <summary>Saves the device's state as a .vstpreset (in the project's presets folder unless a file is given); returns the file.</summary>
    public static async Task<string> SavePreset(ProjectSession p, PluginService plugins, string lane, string id, string? file)
    {
        await plugins.SyncOpenEditors(p.OutDir).ConfigureAwait(false);
        var device = Device(p, lane, id);
        string name = string.Concat($"{lane} {device.Name}".Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        file ??= Path.Combine(p.OutDir, "presets", $"{name}.vstpreset");
        await plugins.Host.CallAsync<StateBlob>(Ops.SavePreset, new PresetArgs(device.Path, device.ClassId, device.State, file), TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        return file;
    }

    /// <summary>Loads a .vstpreset into the device (its state becomes the preset's).</summary>
    public static async Task LoadPreset(ProjectSession p, PluginService plugins, string lane, string id, string? file)
    {
        if (file is null || !File.Exists(file)) throw new InvalidOperationException("No such preset file.");
        var device = Device(p, lane, id);
        if (plugins.IsOpen(PluginService.EditorKey(p.OutDir, lane, id))) throw new InvalidOperationException("Close the plug-in's window first.");
        var state = await plugins.Host.CallAsync<StateBlob>(Ops.LoadPreset, new PresetArgs(device.Path, device.ClassId, device.State, file), TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        ChainEndpoints.SetState(p.OutDir, lane, id, state.State);
    }
}
