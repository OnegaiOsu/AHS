using AHS.Core.Automation;
using AHS.Core.Audio;
using AHS.Core.Effects;
using AHS.Osu;
using AHS.Osu.Effects;
using AHS.Plugins;

namespace AHS.Server;

/// <summary>
/// Each lane's plug-in chain (chains.json in the project folder), the routes that change it, and
/// the offline render the export uses: the lane's sample through its active devices, in the
/// plug-in host.
/// </summary>
public static class ChainEndpoints
{
    public static string PathOf(ProjectSession p) => Path.Combine(p.OutDir, ChainFile.DefaultName);
    /// <summary>The project's chains, to change.</summary>
    public static ChainFile Load(ProjectSession p) => Load(PathOf(p));
    private static ChainFile Load(string path) => new(new Dictionary<string, LaneChain>(ChainSaves.Read(path).Lanes, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// How many times this program has written the project's chains: the edits (counted by <see cref="ChainFile"/>, or as they are asked for by
    /// <see cref="ChainSaves"/>) and the undos, which put a whole file back. Without the undos, one that follows another within the same
    /// moment of the file's time was not seen.
    /// </summary>
    public static long Saves(string path) => ChainSaves.Count(path);

    /// <inheritdoc cref="ChainSaves.Stamp"/>
    public static AHS.Core.IO.FileStamp Stamp(string path) => ChainSaves.Stamp(path);

    /// <summary>Saves the project's changed chains. With a built-in effect in them it is not for the versions that do not know those.</summary>
    internal static void Save(ProjectSession p, ChainFile chains)
    {
        if (chains.Lanes.Values.Any(c => c.Devices.Any(d => BuiltInEffect.Of(d.Path) is not null))) p.NeedsFormat(ProjectFormat.WithEffects);
        ChainSaves.Save(PathOf(p), chains);
    }

    /// <summary>The project's chains to read (shared, parsed again only when the file changed); a change starts from <see cref="Load"/>.</summary>
    public static ChainFile Read(ProjectSession p) => ChainSaves.Read(PathOf(p));

    /// <summary>
    /// The project's chains as a step to undo has them when there are very large settings in them: the whole text with those by their names,
    /// and the names (null: there are none, and the file is the text).
    /// </summary>
    public static (byte[] Text, IReadOnlyList<string> States)? NamedText(string outDir)
    {
        var chains = ChainSaves.Read(Path.Combine(outDir, ChainFile.DefaultName));
        return chains.Kept.Distinct().ToList() is { Count: > 0 } states ? (chains.ToNamed(), states) : null;
    }

    /// <summary>Puts such a text back.</summary>
    public static void PutBack(string outDir, ReadOnlySpan<byte> named)
    {
        var chains = ChainFile.FromNamed(named);
        lock (Gate) ChainSaves.Save(Path.Combine(outDir, ChainFile.DefaultName), chains);
    }

    /// <summary>Puts the file back.</summary>
    /// <inheritdoc cref="ChainSaves.PutBack"/>
    public static void PutBack(string outDir, Action<string>? write)
    {
        lock (Gate) ChainSaves.PutBack(Path.Combine(outDir, ChainFile.DefaultName), write);
    }

    /// <inheritdoc cref="ChainSaves.Failed"/>
    public static event Action<string, string?>? NotSaved { add => ChainSaves.Failed += value; remove => ChainSaves.Failed -= value; }

    /// <summary>Waits until the project's own file has every edit of its devices. Throws an <see cref="IOException"/> with the reason when it cannot be written.</summary>
    public static void Written(string outDir) => ChainSaves.Wait(Path.Combine(outDir, ChainFile.DefaultName));

    /// <inheritdoc cref="ChainSaves.WaitForAll"/>
    public static bool AllWritten(TimeSpan most) => ChainSaves.WaitForAll(most);
    /// <summary>How renders end, and the rate plug-ins run at: the one playback last ran at.</summary>
    public static RenderRules Rules()
    {
        var settings = AppSettings.Load();
        return new(CapSeconds: settings.TailCapSeconds, Rate: Playback.NativeEngine.SaneRate(settings.EngineRate));
    }
    private static readonly TimeSpan RenderTimeout = TimeSpan.FromSeconds(120);

    /// <summary>
    /// The chain as a function the bouncer calls once per distinct sound. Built-in devices run here; each run of plug-ins between them goes to the host as a float WAV at playback's
    /// rate and comes back rendered. What a render reports (clipping, a tail cut at the cap) becomes an export warning.
    /// </summary>
    /// <param name="automation">The devices' automated parameters while the sound plays.</param>
    /// <param name="bpm">The song's tempo where the sound plays, for tempo-synced plug-ins (delays, LFOs).</param>
    /// <param name="beatsPerBar">The song's time signature, for the same.</param>
    public static Func<AudioBuffer, AudioBuffer> Renderer(PluginService? plugins, string lane, LaneChain chain, RenderRules rules,
                                                          string folder, List<ApplyWarning> notes,
                                                          IReadOnlyList<DeviceMotion>? automation = null, double bpm = 120, int beatsPerBar = 4)
    {
        // By device ("deviceId:parameterId" names a parameter).
        var moving = (automation ?? [])
            .Select(m => (Parts: m.Key.Split(':'), Motion: m))
            .Where(x => x.Parts.Length == 2 && uint.TryParse(x.Parts[1], out _))
            .GroupBy(x => x.Parts[0])
            .ToDictionary(g => g.Key, g => g.Select(x => (Id: uint.Parse(x.Parts[1]), x.Motion)).ToList());
        // Consecutive plug-ins render in one host call; a built-in device splits the run.
        var steps = new List<(ChainDevice? Native, List<ChainDevice> Plugins)>();
        foreach (var d in chain.Active)
        {
            if (LaneChain.IsNative(d)) steps.Add((d, []));
            else if (steps.Count > 0 && steps[^1].Native is null) steps[^1].Plugins.Add(d);
            else steps.Add((null, [d]));
        }
        return audio =>
        {
            if (AHS.Core.Effects.BrokenSound.Silenced(audio.Channels) is { } silenced)
            {
                notes.Add(BrokenMark.OfSample(lane));
                audio = new AudioBuffer(audio.SampleRate, silenced);
            }
            foreach (var (native, run) in steps)
                audio = native is not null ? BuiltIn(lane, native, moving.GetValueOrDefault(native.Id) ?? [], rules, notes, audio) : RenderInHost(plugins, lane, run, rules, folder, notes, audio, moving, bpm, beatsPerBar);
            return audio;
        };
    }

    /// <summary>A sound through a built-in device. The effects run at playback's rate, as plug-ins do; one that changes nothing leaves the sound at its own.</summary>
    private static AudioBuffer BuiltIn(string lane, ChainDevice d, List<(uint Id, DeviceMotion Motion)> moving, RenderRules rules, List<ApplyWarning> notes, AudioBuffer audio)
    {
        if (BuiltInEffect.Of(d.Path) is not null && (moving.Count > 0 || !NativeDevices.Create(d.Path, d.State).Neutral)) audio = Resampler.Resample(audio, rules.Rate);
        return NativeDevices.Process(d.Path, d.State, moving.ToDictionary(x => x.Id, x => x.Motion.Start),
                                     [.. moving.SelectMany(x => x.Motion.Moves.Skip(1).Select(m => (m.Seconds, x.Id, m.Value)))], audio,
                                     new(rules.ThresholdDb, rules.HoldMs, rules.CapSeconds), () => notes.Add(StillRings(lane, d.Name, rules)), () => notes.Add(BrokenMark.Of(lane, d.Name)));
    }

    private static ApplyWarning StillRings(string lane, string devices, RenderRules rules) =>
        new("plugin-tail", $"{lane}: {devices} rings longer than {rules.CapSeconds:0.##} s and is cut there (Settings > Plug-ins).");

    /// <summary>Why there is no sound: what failed, and what the host says about it; or only that the user stopped a plug-in.</summary>
    internal static InvalidOperationException NotRendered(string what, Exception e) =>
        new(e is PluginHostCrashedException { ByUser: true } ? $"{e.Message} Turn it off or try again." : $"{what}: {e.Message}", e);

    /// <summary>A file the host was rendering into goes. A process that was ended just before may still hold on to it for a moment.</summary>
    internal static void Discard(string file)
    {
        for (int i = 0; ; i++)
            try { File.Delete(file); return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { if (i == 10) return; Thread.Sleep(50); }
    }

    private static AudioBuffer RenderInHost(PluginService? plugins, string lane, List<ChainDevice> run, RenderRules rules,
                                            string folder, List<ApplyWarning> notes, AudioBuffer audio,
                                            Dictionary<string, List<(uint Id, DeviceMotion Motion)>> moving, double bpm, int beatsPerBar)
    {
        if (plugins is null) throw new InvalidOperationException($"{lane}: its plug-ins could not be started.");
        var devices = run.Select(d => moving.TryGetValue(d.Id, out var own)
            ? new RenderDevice(d.File, d.ClassId, d.State, own.ToDictionary(x => x.Id, x => x.Motion.Start),
                               [.. own.Where(x => x.Motion.Moves.Count > 0).Select(x => new ParameterRamp(x.Id, [.. x.Motion.Moves.Select(m => m.Seconds)], [.. x.Motion.Moves.Select(m => m.Value)]))])
            : new RenderDevice(d.File, d.ClassId, d.State)).ToList();
        string names = string.Join(" → ", run.Select(d => d.Name));
        Directory.CreateDirectory(folder);
        audio = Resampler.Resample(audio, rules.Rate);
        string id = Guid.NewGuid().ToString("N")[..12];
        string input = Path.Combine(folder, $"in-{id}.wav"), output = Path.Combine(folder, $"out-{id}.wav");
        try
        {
            AudioFile.WriteWav(input, audio);
            var result = plugins.Render(Ops.Render, new RenderArgs(devices, input, output, rules, Bpm: bpm, BeatsPerBar: beatsPerBar), RenderTimeout);
            if (result.PeakDb > 0)
                notes.Add(new("plugin-clip", $"{lane}: {names} clips at +{result.PeakDb:0.0} dBFS. Turn it down or add the Limiter."));
            if (result.TailCapped)
                notes.Add(StillRings(lane, names, rules));
            foreach (int at in result.Broken ?? []) notes.Add(BrokenMark.Of(lane, run[at].Name));
            return AudioFile.Read(output);
        }
        catch (Exception e) when (e is PluginHostException or PluginHostCrashedException)
        {
            throw NotRendered($"{lane}: rendering through {names} failed", e);
        }
        finally
        {
            Discard(input);
            Discard(output);
        }
    }

    /// <summary>One lock for every change to chains.json (the routes, the app, and states from closing windows).</summary>
    internal static readonly object Gate = new();

    /// <summary>A device of the lane by id: one of its effects, or its instrument.</summary>
    public static ChainDevice? Find(LaneChain chain, string id) =>
        chain.Devices.FirstOrDefault(d => d.Id == id) ?? (chain.Instrument?.Id == id ? chain.Instrument : null);

    /// <summary>A device as the project has it. Null: it is gone, also when its track is (whose devices stay saved, <see cref="TrackLeftovers"/>).</summary>
    public static ChainDevice? There(ProjectSession p, string lane, string id) =>
        lane == Playback.MainTrack.Id || p.Instruments.Contains(lane) || MidiTracks.Read(p).Tracks.Any(t => t.Lane == lane) || TrackGroups.Load(p).Any(g => g.Key == lane)
            ? Find(Read(p).Of(lane), id) : null;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Homeless = new(StringComparer.Ordinal);

    /// <summary>A device's last settings (its <see cref="PluginService.EditorKey"/>) came when the project's folder was moved or deleted already.</summary>
    internal static bool NoFolder(string key) => Homeless.ContainsKey(key);

    /// <inheritdoc cref="SetStates"/>
    public static void SetState(string outDir, string lane, string id, string state) => SetStates(outDir, [new(lane, id, null, state)]);

    /// <summary>
    /// Devices' settings as their plug-ins have them now. The same settings (see <see cref="PluginState"/>) change nothing: the project
    /// is not edited, and its rendered sounds stay the ones of the state it has. A device that is gone, or has another plug-in by now, is passed over.
    /// </summary>
    /// <remarks>Those for a project whose folder is gone are in no file: <see cref="NoFolder"/> has them.</remarks>
    public static void SetStates(string outDir, IReadOnlyList<KeptSettings> all)
    {
        lock (Gate)
        {
            string path = Path.Combine(outDir, ChainFile.DefaultName);
            var chains = Load(path);
            bool changed = false;
            foreach (var kept in all)
            {
                var chain = chains.Of(kept.Lane);
                string key = PluginService.EditorKey(outDir, kept.Lane, kept.Device);
                Homeless.TryRemove(key, out _);
                if (Find(chain, kept.Device) is not { } device)
                {
                    // Not one that was taken out of the project.
                    if (!Directory.Exists(outDir)) Homeless[key] = true;
                    continue;
                }
                if (kept.ClassId is { } plugin && device.ClassId != plugin || PluginState.Same(device.State, kept.State)) continue;
                var next = device with { State = kept.State };
                chains.Lanes[kept.Lane] = ReferenceEquals(device, chain.Instrument) ? chain with { Instrument = next } : chain with { Devices = [.. chain.Devices.Select(d => ReferenceEquals(d, device) ? next : d)] };
                changed = true;
            }
            // Written while knobs are turned, so often, and off the app's own thread: it waits for the disk.
            if (changed) ChainSaves.Save(path, chains, toDisk: true);
        }
    }

    /// <summary>
    /// The song's tempo where a sound plays, and where in its bar (in beats, to 1/96), for the transport a
    /// rendered sound runs on: the beat grid's local tempo (its beat around that time), 120 without a grid.
    /// </summary>
    public static (double Bpm, double PhaseBeats, int BeatsPerBar) MusicalAt(ProjectSession p, double time) => MusicalAt(p.Grid, time);

    /// <inheritdoc cref="MusicalAt(ProjectSession, double)"/>
    public static (double Bpm, double PhaseBeats, int BeatsPerBar) MusicalAt(AHS.Core.Beats.BeatGrid? grid, double time)
    {
        if (grid is null || grid.BeatTimes.Count < 2) return (120, 0, 4);
        int perBar = Math.Max(1, grid.BeatsPerBar);
        double beat = grid.BeatPosition(time);
        int b = (int)Math.Floor(beat);
        double secondsPerBeat = grid.TimeAt(b + 1) - grid.TimeAt(b);
        double bpm = secondsPerBeat > 1e-3 ? Math.Round(60 / secondsPerBeat, 2) : 120;
        double phase = Math.Round((beat % perBar + perBar) % perBar * 96) / 96;
        return (bpm, phase >= perBar ? 0 : phase, perBar);
    }

    /// <summary>
    /// An instrument's automated parameters during a note: its values at the note's start, and the ones that
    /// change while it sounds (null when none change: the start values say it all).
    /// </summary>
    public static (Dictionary<uint, double> Start, List<ParameterRamp>? Ramps) InstrumentAutomation(AutomationFile automation, string lane, ChainDevice instrument,
                                                                                                  double time, double seconds)
    {
        var start = automation.DeviceValuesAt(lane, time)
            .Where(kv => kv.Key.Split(':') is [var device, var id] && device == instrument.Id && uint.TryParse(id, out _))
            .ToDictionary(kv => uint.Parse(kv.Key.Split(':')[1]), kv => kv.Value);
        var ramps = new List<ParameterRamp>();
        foreach (uint id in start.Keys)
        {
            var span = automation.DeviceSpan(lane, $"{instrument.Id}:{id}", time, seconds);
            if (span.Count > 1) ramps.Add(new ParameterRamp(id, [.. span.Select(x => x.Seconds)], [.. span.Select(x => x.Value)]));
        }
        return (start, ramps.Count > 0 ? ramps : null);
    }

    /// <summary>Whether a drum lane's instrument has automated parameters: its note is then each hit's own.</summary>
    internal static bool NoteAutomated(AutomationFile automation, ChainFile chains, string lane) =>
        chains.Of(lane).Instrument is { } instrument && automation.Devices.TryGetValue(lane, out var curves)
        && curves.Keys.Any(k => k.StartsWith(instrument.Id + ":", StringComparison.Ordinal));

    /// <summary>The part of a note's cache name its transport and changing automation make.</summary>
    private static string MotionKey(double bpm, double phase, int perBar, List<ParameterRamp>? ramps) =>
        FormattableString.Invariant($"|t{bpm}|ph{phase}/{perBar}") +
        (ramps is null ? "" : "|r" + string.Join(';', ramps.Select(r => $"{r.Id}=" + string.Join(',', r.Seconds.Zip(r.Values, (t, v) => FormattableString.Invariant($"{t}:{v}"))))));

    private static string Hash(string text, int length) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..length].ToLowerInvariant();

    /// <summary>
    /// A rendered note that sounds the same as one rendered before for another place in the bar (an instrument
    /// whose sound does not follow the transport) points at that one, so the export keeps one file for both.
    /// </summary>
    private static string? SameAs(string path)
    {
        string alias = path + ".same";
        if (!File.Exists(alias)) return null;
        // Beside it, wherever the project's folder is now.
        string target = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileName(File.ReadAllText(alias).Trim()));
        return PackedSound.Exists(target) ? RenderCache.Ask(target) : null;
    }

    /// <summary>Keeps a rendered note, unless an earlier render of the same note (its family: how their files' names begin) sounds the same: that one takes its place.</summary>
    /// <returns>The sound to use.</returns>
    internal static string Keep(string path, AudioBuffer audio, string family)
    {
        foreach (string other in Directory.EnumerateFiles(Path.GetDirectoryName(path)!, family + "*").Select(PackedSound.NameOf)
                     .Where(f => f.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) && !f.Equals(path, StringComparison.OrdinalIgnoreCase) && !f.Contains(".float.", StringComparison.OrdinalIgnoreCase))
                     .Distinct(StringComparer.OrdinalIgnoreCase).Take(64))
        {
            try { if (!PackedSound.Same(other, audio, SameToOsu)) continue; }
            catch (Exception e) when (e is IOException or InvalidDataException or FormatException) { continue; }
            File.WriteAllText(path + ".same", other);
            return other;
        }
        SampleBouncer.Save(path, audio);
        return path;
    }

    /// <summary>Within 16-bit rounding (what the exported file has): the same file to osu!.</summary>
    internal const float SameToOsu = 2f / 32768;

    /// <summary>Tempos closer than this to one that more of the song has count as that one: not heard in a one-shot, and each would be a file.</summary>
    private const double SameTempo = 0.01;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AHS.Core.Beats.BeatGrid, double[]> Tempos = [];

    /// <summary>The tempo a drum lane's instrument plays its note at for a hit: the song's there (null: the one most of it has), 120 without a grid.</summary>
    internal static double NoteTempo(AHS.Core.Beats.BeatGrid? grid, double? time)
    {
        if (grid is not { Segments.Count: > 0, BeatTimes.Count: >= 2 }) return MusicalAt(grid, time ?? 0).Bpm;
        var segments = grid.Segments;
        double[] tempos = Tempos.GetValue(grid, static grid =>
        {
            var all = grid.Segments;
            var (own, kept) = (new double[all.Count], new List<double>());
            foreach (int i in Enumerable.Range(0, all.Count).OrderByDescending(i => all[i].BeatCount * all[i].SecondsPerBeat))
            {
                double bpm = all[i].SecondsPerBeat > 1e-3 ? Math.Round(all[i].Bpm, 2) : 120;
                int near = kept.FindIndex(x => Math.Abs(x - bpm) <= SameTempo * x);
                if (near < 0) kept.Add(bpm);
                own[i] = near < 0 ? bpm : kept[near];
            }
            return own;
        });
        int at = 0;
        if (time is { } t)
        {
            int beat = (int)Math.Floor(Math.Clamp(grid.BeatPosition(t) + 1e-9, 0, grid.BeatTimes.Count - 1));
            while (at + 1 < segments.Count && segments[at + 1].FirstBeat <= beat) at++;
        }
        else for (int i = 1; i < segments.Count; i++) if (Lasts(i) > Lasts(at)) at = i;
        return tempos[at];

        double Lasts(int i) => segments[i].BeatCount * segments[i].SecondsPerBeat;
    }

    /// <summary>
    /// The lane's instrument note as a one-shot file (rendered in the host when missing
    /// and <paramref name="render"/>), or null when the lane plays its sample. It is played at the song's tempo at
    /// <paramref name="time"/> (a hit's; <see cref="NoteTempo"/>). When <paramref name="automation"/> moves the instrument's
    /// parameters, they are rendered into it as they are at that hit and change while the note sounds.
    /// </summary>
    public static string? NoteFile(ProjectSession p, PluginService? plugins, string lane, bool render, List<ApplyWarning>? notes = null,
                                   double? time = null, AutomationFile? automation = null)
    {
        var chain = Read(p).Of(lane);
        var rules = Rules();
        if (chain.Instrument is { Bypass: false } missing && !LaneChain.Installed(missing))
            notes?.Add(new("instrument-missing", $"{TrackNames.Of(p, lane)}: {missing.Name} is not installed, so the lane plays its sample."));
        if (chain.NoteKey(rules) is not { } key || chain.Instrument is not { } instrument) return null;
        string name = string.Concat(instrument.Name.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').Take(20));
        // A drum lane's note is one sound for every hit: the transport runs at the song's tempo and time signature from the hit,
        // but not from its place in the bar (that would make a file per place); only another tempo and automation make variants.
        var (bpm, _, perBar) = MusicalAt(p, time ?? 0);
        bool automated = time is not null && automation is not null && NoteAutomated(automation, Read(p), lane);
        if (!automated) bpm = NoteTempo(p.Grid, time);
        Dictionary<uint, double>? parameters = null;
        List<ParameterRamp>? ramps = null;
        if (automated && time is { } t)
        {
            (parameters, ramps) = InstrumentAutomation(automation!, lane, instrument, t, chain.LengthSeconds + Math.Min(2, rules.CapSeconds));
            if (parameters.Count == 0) parameters = null;
        }
        string variant = !automated && perBar == 4 && bpm == 120 ? "" : "-" + Hash(MotionKey(bpm, 0, perBar, ramps) +
            (parameters is null ? "" : "|s" + string.Join(';', parameters.OrderBy(kv => kv.Key).Select(kv => FormattableString.Invariant($"{kv.Key}={kv.Value}")))), 8);
        string path = RenderCache.Ask(Path.Combine(OsuEndpoints.WorkFolder(p), SampleBouncer.Folder, "notes", $"{name}-n{chain.Note}-{key}{variant}.wav"));
        if (SameAs(path) is { } same) { BrokenMark.Tell(same, notes, () => TrackNames.Of(p, lane)); return same; }
        if (PackedSound.Exists(path)) { BrokenMark.Tell(path, notes, () => TrackNames.Of(p, lane)); return path; }
        if (!render && !RenderAhead.Looking) return path;
        string temp = path + ".float.wav";
        var note = new RenderNoteArgs(new(instrument.File, instrument.ClassId, instrument.State, parameters), chain.Note, chain.Velocity, chain.LengthSeconds,
                                      temp, rules, rules.Rate, WarmupMs: chain.WarmupMs, Bpm: bpm, BeatsPerBar: perBar, Ramps: ramps);
        if (!render) { RenderAhead.Want(note); return path; }
        if (plugins is null) throw new InvalidOperationException("The plug-ins could not be started.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var taking = ExportProgress.Current?.Taking();
        try
        {
            var result = plugins.Render(Ops.RenderNote, note, TimeSpan.FromSeconds(180));
            if (result.PeakDb < -100)
                notes?.Add(new("instrument-silent", $"{TrackNames.Of(p, lane)}: {instrument.Name} is silent on note {chain.Note}. Load a sound in its window."));
            if (result.PeakDb > 0)
                notes?.Add(new("instrument-clip", $"{TrackNames.Of(p, lane)}: {instrument.Name} clips at +{result.PeakDb:0.0} dBFS. Turn it down."));
            var audio = AudioFile.Read(temp);
            string done = path;
            if (variant.Length > 0) done = Keep(path, audio, $"{name}-n{chain.Note}-{key}-");
            else SampleBouncer.Save(path, audio);
            return Marked(path, done, result, notes, TrackNames.Of(p, lane), instrument);
        }
        catch (Exception e) when (e is PluginHostException or PluginHostCrashedException)
        {
            throw NotRendered($"{TrackNames.Of(p, lane)}: {instrument.Name} failed to play its note", e);
        }
        finally { Discard(temp); }
    }

    /// <summary>A note that was just rendered, with a mark beside it and a warning when its instrument gave broken sound.</summary>
    /// <param name="kept">The sound that is used for it: its own, or an earlier one that sounds the same (<see cref="Keep"/>).</param>
    private static string Marked(string path, string kept, RenderResult result, List<ApplyWarning>? notes, string track, ChainDevice instrument)
    {
        ApplyWarning[] said = result.Broken is { Count: > 0 } ? [BrokenMark.Of(track, instrument.Name)] : [];
        if (said.Length > 0 || kept == path) BrokenMark.Set(kept, said, track);
        if (notes is not null) notes.AddRange(said.Except(notes));
        return kept;
    }

    /// <summary>
    /// One MIDI note as the track's instrument plays it, rendered once into the bounce cache (named by
    /// the instrument, its state, the note, the velocity to 1/100 and the length to 10 ms, its automation,
    /// and the song's tempo and place in the bar at <paramref name="time"/>: a tempo-synced LFO sounds
    /// there as in the song). A note that comes out the same at another place in the bar shares that file.
    /// </summary>
    public static string MidiNoteFile(ProjectSession p, PluginService? plugins, LaneChain chain, ChainDevice instrument,
                                      int pitch, double velocity, double length, bool render, List<ApplyWarning>? notes = null,
                                      Dictionary<uint, double>? parameters = null, double? time = null, List<ParameterRamp>? ramps = null, string? track = null)
    {
        var rules = Rules();
        velocity = Math.Round(Math.Clamp(velocity, 0.01, 1), 2);
        length = Math.Round(Math.Max(0.01, length), 2);
        var (bpm, phase, perBar) = time is { } t ? MusicalAt(p, t) : (120, 0, 4);
        string automated = parameters is { Count: > 0 } ? "|s" + string.Join(';', parameters.OrderBy(kv => kv.Key).Select(kv => FormattableString.Invariant($"{kv.Key}={kv.Value}"))) : "";
        string text = FormattableString.Invariant($"midinote{ChainFile.Version}|{rules}|{instrument.Path.ToLowerInvariant()}|{instrument.ClassId}|{ChainFile.StateDigest(instrument.State)}|{pitch}|{velocity}|{length}|{chain.WarmupMs}|roll{chain.Roll}{automated}");
        string key = Hash(text, 12);
        string motion = Hash(MotionKey(bpm, phase, perBar, ramps), 8);
        string name = string.Concat(instrument.Name.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').Take(20));
        string family = $"{name}-n{pitch}-v{(int)Math.Round(velocity * 100)}-{key}";
        string path = RenderCache.Ask(Path.Combine(OsuEndpoints.WorkFolder(p), SampleBouncer.Folder, "notes", $"{family}-{motion}.wav"));
        track ??= instrument.Name;
        if (SameAs(path) is { } same) { BrokenMark.Tell(same, notes, () => track); return same; }
        if (PackedSound.Exists(path)) { BrokenMark.Tell(path, notes, () => track); return path; }
        if (!render && !RenderAhead.Looking) return path;
        string temp = path + ".float.wav";
        var asked = new RenderNoteArgs(new(instrument.File, instrument.ClassId, instrument.State, parameters is { Count: > 0 } ? parameters : null), pitch, velocity, length,
                                       temp, rules, rules.Rate, WarmupMs: chain.WarmupMs, Bpm: bpm, PhaseBeats: phase, BeatsPerBar: perBar, Ramps: ramps);
        if (!render) { RenderAhead.Want(asked); return path; }
        if (plugins is null) throw new InvalidOperationException("The plug-ins could not be started.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var taking = ExportProgress.Current?.Taking();
        try
        {
            var result = plugins.Render(Ops.RenderNote, asked, TimeSpan.FromSeconds(180));
            if (result.PeakDb < -100)
                notes?.Add(new("instrument-silent", $"{instrument.Name} is silent on note {pitch}. Load a sound in its window."));
            return Marked(path, Keep(path, AudioFile.Read(temp), family + "-"), result, notes, track, instrument);
        }
        catch (Exception e) when (e is PluginHostException or PluginHostCrashedException)
        {
            throw NotRendered($"{instrument.Name} failed to play note {pitch}", e);
        }
        finally { Discard(temp); }
    }

    /// <summary>The lane's first sample as the audition plays it into the plug-in: its sample box, as float WAV.</summary>
    internal static string AuditionSample(ProjectSession p, PluginService plugins, string lane)
    {
        string? note = NoteFile(p, plugins, lane, render: true);
        string source = note ?? p.LaneSamples(lane).Files.FirstOrDefault() ?? throw new InvalidOperationException("This lane has no sample to play.");
        // The sample box is the sample's: an instrument's note plays whole.
        var trim = (note is null ? ClipEndpoints.Load(p).GetValueOrDefault(lane) : null) ?? new SampleTrim();
        var audio = SampleBouncer.Trim(AudioFile.Read(source), trim);
        string folder = Path.Combine(OsuEndpoints.WorkFolder(p), "audition");
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, $"{string.Concat(lane.Where(char.IsLetterOrDigit))}.wav");
        AudioFile.WriteWav(path, audio);
        return path;
    }


    public sealed record AddDevice(string Path, string ClassId, int? Index);
    public sealed record InstrumentSettings(int? Note, double? Velocity, double? LengthSeconds, int? WarmupMs, bool? Bypass);
}

/// <summary>
/// Changes to a project's plug-in chains (chains.json), as plain calls: the web routes and the app
/// both use these. A message for the user comes as an <see cref="InvalidOperationException"/>.
/// </summary>
public static class Chains
{
    private static object Gate => ChainEndpoints.Gate;

    public static ChainFile Load(ProjectSession p) => ChainEndpoints.Load(p);
    /// <inheritdoc cref="ChainEndpoints.Read"/>
    public static ChainFile Read(ProjectSession p) => ChainEndpoints.Read(p);

    private static ChainFile Change(ProjectSession p, string lane, Func<List<ChainDevice>, List<ChainDevice>> change)
    {
        lock (Gate)
        {
            var chains = Load(p);
            var current = chains.Of(lane);
            var next = change([.. current.Devices]);
            if (next.Count == 0 && current.Instrument is null) chains.Lanes.Remove(lane);
            else chains.Lanes[lane] = current with { Devices = next };
            ChainEndpoints.Save(p, chains);
            return chains;
        }
    }

    private static ChainDevice Device(ProjectSession p, string lane, string id) =>
        ChainEndpoints.Find(ChainEndpoints.Read(p).Of(lane), id) ?? throw new InvalidOperationException("No such device.");

    /// <summary>Opens the device's editor window (on the instance live playback plays, even before Play), or brings it to the front.</summary>
    /// <param name="back">It was open before the plug-ins went down, here on the screen: it comes back without taking the keyboard.</param>
    public static async Task OpenEditor(ProjectSession p, PluginService plugins, Playback.NativeEngine engine, string lane, string id, EditorPlace? back = null)
    {
        try { engine.Prepare(p); }
        catch (Exception e) when (e is PluginHostException or PluginHostCrashedException or InvalidOperationException or IOException) { /* the window still opens */ }
        var device = Device(p, lane, id);
        string key = PluginService.EditorKey(p.OutDir, lane, id);
        var opened = await plugins.Host.CallAsync<EditorInfo>(Ops.OpenEditor,
            new OpenEditorArgs(key, device.File, device.ClassId, device.State, $"{device.Name} · {TrackNames.Of(p, lane)}", plugins.Owner, lane, id,
                               back, plugins.AskedAtEnd(device.File)), TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        plugins.EditorOpened(key, device.ClassId, new(key, opened.X, opened.Y));
    }

    public static Task CloseEditor(ProjectSession p, PluginService plugins, string lane, string id) =>
        plugins.Host.CallAsync(Ops.CloseEditor, new EditorKey(PluginService.EditorKey(p.OutDir, lane, id)), TimeSpan.FromSeconds(10));

    /// <summary>Hear: the lane's sample through the lane's chain as the open windows have it now (rendered in about 0.2 s), on the app's output. Returns render notes.</summary>
    public static async Task<List<string>> Audition(ProjectSession p, PluginService plugins, Playback.NativeEngine engine, string lane)
    {
        await Task.Run(() => plugins.KeepSettings()).ConfigureAwait(false);
        var chain = ChainEndpoints.Read(p).Of(lane);
        if (chain.Active.Count == 0) throw new InvalidOperationException("Every device here is off.");
        string input = ChainEndpoints.AuditionSample(p, plugins, lane);
        string output = Path.ChangeExtension(input, ".fx.wav");
        var notes = new List<ApplyWarning>();
        var rendered = await Task.Run(() => ChainEndpoints.Renderer(plugins, TrackNames.Of(p, lane), chain, ChainEndpoints.Rules(), Path.Combine(OsuEndpoints.WorkFolder(p), "audition"), notes)(AudioFile.Read(input))).ConfigureAwait(false);
        AudioFile.WriteWav(output, rendered);
        engine.Preview(output, 0, 0, 0, $"chain:{lane}");
        return notes.Select(n => n.Text).ToList();
    }

    /// <summary>Adds a plug-in (or a built-in device) at the end of the lane's chain, or at <paramref name="index"/>, with its default state.</summary>
    public static async Task AddDevice(ProjectSession p, PluginService plugins, string lane, string path, string classId, int? index)
    {
        if (NativeDevices.IsNative(path))
        {
            var native = new ChainDevice(Guid.NewGuid().ToString("N")[..8], path, "", NativeDevices.NameOf(path), "AHS", NativeDevices.DefaultState(path));
            Change(p, lane, list => { list.Insert(Math.Clamp(index ?? list.Count, 0, list.Count), native); return list; });
            return;
        }
        var there = await plugins.Host.LoadAsync(new LoadArgs(path, classId, 44100, 512), TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        await using (there.ConfigureAwait(false))
        {
            var loaded = there.Plugin;
            if (loaded.IsInstrument) throw new InvalidOperationException($"{loaded.Name} is an instrument. Put it on a MIDI track.");
            string state = await there.StateAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            var device = new ChainDevice(Guid.NewGuid().ToString("N")[..8], path, classId, loaded.Name, loaded.Vendor, state);
            Change(p, lane, list => { list.Insert(Math.Clamp(index ?? list.Count, 0, list.Count), device); return list; });
        }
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
        if (!LaneChain.Installed(device)) throw new InvalidOperationException($"{device.Name} is not installed.");
        string key = PluginService.EditorKey(p.OutDir, lane, id);
        var result = await plugins.Host.CallAsync<DeviceParametersResult>(values is null ? Ops.DeviceParameters : Ops.SetDeviceParameters,
            new DeviceParametersArgs(device.File, device.ClassId, device.State, key, values, lane, id), TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        // A plug-in in use tells its settings itself, before it answers.
        if (result.State is { } state) ChainEndpoints.SetState(p.OutDir, lane, id, state);
        else if (values is { Count: > 0 }) plugins.Settings.Flush(TimeSpan.FromSeconds(10));
        return result;
    }

    /// <summary>The lane's instrument: a plug-in instrument plays the lane's note instead of its sample.</summary>
    public static async Task SetInstrument(ProjectSession p, PluginService plugins, string lane, string path, string classId)
    {
        var there = await plugins.Host.LoadAsync(new LoadArgs(path, classId, 44100, 512), TimeSpan.FromSeconds(60)).ConfigureAwait(false);
        await using (there.ConfigureAwait(false))
        {
            var loaded = there.Plugin;
            if (!loaded.IsInstrument) throw new InvalidOperationException($"{loaded.Name} is an effect, not an instrument.");
            string state = await there.StateAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            var device = new ChainDevice("instrument", path, classId, loaded.Name, loaded.Vendor, state);
            lock (Gate)
            {
                var chains = Load(p);
                int note = p.Lanes.FirstOrDefault(l => l.Id.Equals(lane, StringComparison.OrdinalIgnoreCase))?.Note ?? 60;
                chains.Lanes[lane] = chains.Of(lane) with { Instrument = device, Note = note };
                ChainEndpoints.Save(p, chains);
            }
        }
    }

    public static void InstrumentSettings(ProjectSession p, string lane, ChainEndpoints.InstrumentSettings request)
    {
        lock (Gate)
        {
            var chains = Load(p);
            var chain = chains.Of(lane);
            if (chain.Instrument is not { } instrument) throw new InvalidOperationException("There is no instrument here.");
            chains.Lanes[lane] = chain with
            {
                Note = Math.Clamp(request.Note ?? chain.Note, 0, 127),
                Velocity = Math.Clamp(request.Velocity ?? chain.Velocity, 0.01, 1),
                LengthSeconds = Math.Clamp(request.LengthSeconds ?? chain.LengthSeconds, 0.01, 10),
                WarmupMs = Math.Clamp(request.WarmupMs ?? chain.WarmupMs, 0, 30000),
                Instrument = instrument with { Bypass = request.Bypass ?? instrument.Bypass },
            };
            ChainEndpoints.Save(p, chains);
        }
    }

    public static void RemoveInstrument(ProjectSession p, string lane)
    {
        lock (Gate)
        {
            var chains = Load(p);
            var chain = chains.Of(lane) with { Instrument = null };
            if (chain.Devices.Count == 0) chains.Lanes.Remove(lane); else chains.Lanes[lane] = chain;
            ChainEndpoints.Save(p, chains);
        }
    }

    /// <summary>Re-roll: every sound of the lane renders anew on the next export.</summary>
    public static void Reroll(ProjectSession p, string lane)
    {
        lock (Gate)
        {
            var chains = Load(p);
            if (!chains.Lanes.TryGetValue(lane, out var chain)) throw new InvalidOperationException("There are no plug-ins here.");
            chains.Lanes[lane] = chain with { Roll = chain.Roll + 1 };
            ChainEndpoints.Save(p, chains);
        }
    }

    /// <summary>Saves the device's state as a .vstpreset (in the project's presets folder unless a file is given); returns the file.</summary>
    public static async Task<string> SavePreset(ProjectSession p, PluginService plugins, string lane, string id, string? file)
    {
        await Task.Run(() => plugins.KeepSettings()).ConfigureAwait(false);
        var device = Device(p, lane, id);
        string name = string.Concat($"{TrackNames.Of(p, lane)} {device.Name}".Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        file ??= Path.Combine(p.OutDir, "presets", $"{name}.vstpreset");
        await plugins.Host.CallAsync<StateBlob>(Ops.SavePreset, new PresetArgs(device.File, device.ClassId, device.State, file), TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        return file;
    }

    /// <summary>Loads a .vstpreset into the device (its state becomes the preset's).</summary>
    public static async Task LoadPreset(ProjectSession p, PluginService plugins, string lane, string id, string? file)
    {
        if (file is null || !File.Exists(file)) throw new InvalidOperationException("No such preset file.");
        if (plugins.IsOpen(PluginService.EditorKey(p.OutDir, lane, id))) throw new InvalidOperationException("Close the plug-in's window first.");
        // What its window told as it closed comes before the preset, not over it.
        await Task.Run(() => plugins.Settings.Flush(TimeSpan.FromSeconds(10))).ConfigureAwait(false);
        var device = Device(p, lane, id);
        var state = await plugins.Host.CallAsync<StateBlob>(Ops.LoadPreset, new PresetArgs(device.File, device.ClassId, device.State, file), TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        ChainEndpoints.SetState(p.OutDir, lane, id, state.State);
    }
}
