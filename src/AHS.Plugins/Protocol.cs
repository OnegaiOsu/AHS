using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AHS.Plugins;

/// <summary>
/// The pipe protocol between the app and AHS.PluginHost: one JSON object per line each way.
/// A request is <c>{"id":1,"op":"load","args":{...}}</c>; its answer is
/// <c>{"id":1,"ok":true,"result":{...}}</c> or <c>{"id":1,"ok":false,"error":"..."}</c>.
/// </summary>
public static class Protocol
{
    /// <summary>Both sides must agree on this; the app checks it with hello.</summary>
    public const int Version = 7;     // 4: knobsSet; 5: cancelRender names its render; 6: settingsChanged, keepSettings; 7: large settings by name (StateStore)

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Written straight to text: an arrangement is megabytes, and building it as a tree of nodes first doubled the work.
    public static string Request(int id, string op, object? args) =>
        $"{{\"id\":{id},\"op\":{JsonSerializer.Serialize(op, Json)},\"args\":{(args is null ? "null" : JsonSerializer.Serialize(args, args.GetType(), Json))}}}";

    public static string Answer(int id, object? result) =>
        $"{{\"id\":{id},\"ok\":true,\"result\":{(result is null ? "null" : JsonSerializer.Serialize(result, result.GetType(), Json))}}}";

    public static string Event(string name, object payload)
    {
        // Its name is put in at the end of what is written once.
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(payload, payload.GetType(), Json);
        if (body is not [(byte)'{', .., (byte)'}']) throw new ArgumentException("An event is an object.", nameof(payload));
        string end = $"{(body.Length > 2 ? "," : "")}\"event\":{JsonSerializer.Serialize(name, Json)}}}";
        var most = body.AsMemory(0, body.Length - 1);
        return string.Create(Encoding.UTF8.GetCharCount(most.Span) + end.Length, (most, end), static (to, from) =>
            from.end.CopyTo(to[Encoding.UTF8.GetChars(from.most.Span, to)..]));
    }

    public static string Failure(int id, string error) =>
        new JsonObject { ["id"] = id, ["ok"] = false, ["error"] = error }.ToJsonString();
}

/// <summary>A piece of a message as it came. The one who knows what it is reads it as that, straight from the text.</summary>
public readonly struct JsonText(ReadOnlyMemory<byte> utf8)
{
    /// <summary>Null when there is nothing, or a null.</summary>
    public T? As<T>() => utf8.IsEmpty ? default : JsonSerializer.Deserialize<T>(utf8.Span, Protocol.Json);
}

/// <summary>A line of the pipe, read just far enough to know whose it is.</summary>
/// <param name="Event">The name of an event; null for a request or an answer.</param>
/// <param name="Body">A request's args, an answer's result, or an event's whole line.</param>
public readonly record struct PipeMessage(int Id, string? Op, bool Ok, string? Error, string? Event, JsonText Body)
{
    /// <exception cref="JsonException">The line is no JSON object.</exception>
    public static PipeMessage Read(string line)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(line);
        var json = new Utf8JsonReader(utf8);
        if (!json.Read() || json.TokenType != JsonTokenType.StartObject) throw new JsonException("The line is no message.");
        var message = new PipeMessage();
        while (json.Read() && json.TokenType == JsonTokenType.PropertyName)
        {
            bool id = json.ValueTextEquals("id"u8), op = json.ValueTextEquals("op"u8), ok = json.ValueTextEquals("ok"u8), error = json.ValueTextEquals("error"u8),
                 name = json.ValueTextEquals("event"u8), body = json.ValueTextEquals("args"u8) || json.ValueTextEquals("result"u8);
            json.Read();
            int start = (int)json.TokenStartIndex;
            string? text = (op || error || name) && json.TokenType == JsonTokenType.String ? json.GetString() : null;
            if (id && json.TokenType == JsonTokenType.Number && json.TryGetInt32(out int number)) message = message with { Id = number };
            else if (op) message = message with { Op = text };
            else if (ok) message = message with { Ok = json.TokenType == JsonTokenType.True };
            else if (error) message = message with { Error = text };
            else if (name && json.TokenType != JsonTokenType.Null) message = message with { Event = text ?? "" };
            json.Skip();
            if (body) message = message with { Body = new(utf8.AsMemory(start, (int)json.BytesConsumed - start)) };
        }
        json.Read();            // nothing may follow
        return message.Event is null ? message : message with { Body = new(utf8) };
    }
}

/// <summary>How far a render is (<see cref="Ops.Progress"/>).</summary>
/// <param name="Op">What is rendered.</param>
public sealed record RenderedSoFar(string Op, double Fraction);

/// <summary>Operation names.</summary>
public static class Ops
{
    public const string Hello = "hello";
    public const string Scan = "scan";
    public const string Load = "load";
    public const string Unload = "unload";
    public const string Parameters = "parameters";
    public const string SetParameter = "setParameter";
    public const string GetState = "getState";
    public const string SetState = "setState";
    public const string Render = "render";
    public const string RenderNote = "renderNote";
    public const string Benchmark = "benchmark";
    public const string LiveOpen = "liveOpen";
    public const string AsioInfo = "asioInfo";
    public const string AsioPanel = "asioPanel";
    /// <summary>Keeps the host's UI thread busy for some milliseconds (a stuck plug-in, for checks).</summary>
    public const string DebugBusy = "debugBusy";
    /// <summary>Takes the host down as a plug-in's wild pointer does (for checks).</summary>
    public const string DebugCrash = "debugCrash";
    public const string LiveClose = "liveClose";
    public const string LiveRelease = "liveRelease";
    public const string LiveLoad = "liveLoad";
    public const string LivePlay = "livePlay";
    public const string LiveStop = "liveStop";
    /// <summary>The playhead stands at a place while nothing plays (<see cref="LivePlayArgs"/>): automated parameters are as they are there.</summary>
    public const string LiveAt = "liveAt";
    public const string LiveMix = "liveMix";
    public const string LiveState = "liveState";
    public const string LivePreview = "livePreview";
    /// <summary>Notes played now on a lane's instrument (a chord heard as it is drawn).</summary>
    public const string LiveNotes = "liveNotes";
    /// <summary>Event: the rate or buffer was changed in the ASIO driver's own panel and the output follows it (a <see cref="LiveOutput"/>).</summary>
    public const string OutputChanged = "outputChanged";
    /// <summary>Event: how far a bounce or render is, 0 to 1 (a <see cref="RenderedSoFar"/>).</summary>
    public const string Progress = "progress";
    /// <summary>Stops a render by its name (<see cref="CancelRenderArgs"/>), whether it runs, waits or is still to come (answered at once, on the pipe thread).</summary>
    public const string CancelRender = "cancelRender";

    /// <summary>
    /// Requests that only read the live engine's state, stop it, play it, set its mix, sound a sample or notes, or stop a render: the host answers
    /// them at once, on its pipe thread. Everything else waits its turn on the thread the plug-ins are called on.
    /// </summary>
    public static bool AtOnce(string op) => op is LiveState or LiveStop or CancelRender or LivePlay or LiveAt or LiveMix or LivePreview or LiveNotes;
    public const string LiveBounce = "liveBounce";
    public const string LiveRender = "liveRender";
    public const string OpenEditor = "openEditor";
    /// <summary>What was changed in open windows and is not told yet is told now (<see cref="KeepSettingsArgs"/>): its <see cref="SettingsChanged"/> events come before the answer.</summary>
    public const string KeepSettings = "keepSettings";
    public const string CloseEditor = "closeEditor";
    public const string SavePreset = "savePreset";
    public const string DeviceParameters = "deviceParameters";
    public const string SetDeviceParameters = "setDeviceParameters";
    public const string LoadPreset = "loadPreset";
    /// <summary>
    /// Event: a plug-in in use has other settings now (a <see cref="DeviceSettings"/>). A moment after something was changed in its
    /// window, when another window comes to the front, before the window closes, and as the app sets a value.
    /// </summary>
    public const string SettingsChanged = "settingsChanged";
    /// <summary>Event: something was done in an editor window, or what it changed is told (an <see cref="Plugins.EditorTouched"/>).</summary>
    public const string EditorTouched = "editorTouched";
    /// <summary>Event: an editor window was moved (a <see cref="EditorPlace"/>).</summary>
    public const string EditorMoved = "editorMoved";
    /// <summary>Event: an editor window closed (an <see cref="EditorKey"/>). What was changed in it was told before.</summary>
    public const string EditorClosed = "editorClosed";
    /// <summary>Event: a knob turned in a live plug-in's own window (a <see cref="KnobMove"/>).</summary>
    public const string KnobMoved = "knobMoved";
    /// <summary>Event: a plug-in set several knobs at once in its own window (a <see cref="KnobsSet"/>).</summary>
    public const string KnobsSet = "knobsSet";
    /// <summary>The settings the project has now, after an undo, for a window with a plug-in of its own (a <see cref="GivenSettings"/>). Playback's get theirs with the arrangement.</summary>
    public const string GiveSettings = "giveSettings";
    /// <summary>Event: a plug-in does not come back from a call (a <see cref="PluginStuck"/>); the app ends the host then.</summary>
    public const string Stuck = "stuck";
    /// <summary>Event: a plug-in takes long over a step that may take long (a <see cref="PluginSlow"/>); the app offers to stop it.</summary>
    public const string Slow = "slow";
    public const string Quit = "quit";
}

public sealed record HelloResult(int Version, int ProcessId, string Library);

/// <summary>One class (plug-in) inside a VST3 module.</summary>
public sealed record PluginClass(string ClassId, string Name, string Vendor, string Version, string Category,
                                 string SubCategories, bool IsInstrument, bool IsEffect);

public sealed record ScanArgs(string Path);

public sealed record LoadArgs(string Path, string ClassId, int SampleRate, int BlockSize);

/// <summary>A loaded plug-in instance in the host.</summary>
public sealed record LoadResult(int Instance, string Name, string Vendor, bool IsInstrument, int LatencySamples, int TailSamples,
                                int Inputs, int Outputs, int ParameterCount, bool HasEditor);

public sealed record InstanceArgs(int Instance);

public sealed record SetParameterArgs(int Instance, uint Id, double Value);

/// <summary>A parameter the user can see and change (not hidden, read-only, bypass or program change).</summary>
public sealed record ParameterInfo(uint Id, string Title, string Units, int StepCount, double Default, double Value,
                                   bool Automatable, string Display);

/// <summary>A plug-in's whole state (component and controller), base64 in JSON.</summary>
public sealed record StateBlob(int Instance, string State);

/// <summary>One device of a chain to render: a fresh instance with this state, then these parameter values (automation at the hit).</summary>
/// <param name="Ramps">Automated parameters that move while the sound goes in, on top of the values at its start.</param>
public sealed record RenderDevice(string Path, string ClassId, string State, Dictionary<uint, double>? Parameters = null, List<ParameterRamp>? Ramps = null);

/// <summary>
/// Renders <see cref="Input"/> (a WAV file) through the devices in order and writes
/// <see cref="Output"/> (32-bit float WAV), each device's latency removed and its tail kept by the rules.
/// </summary>
/// <param name="Bpm">The song's tempo where the sound plays: tempo-synced effects (delays, LFOs) follow it, on a transport that runs with the sound.</param>
/// <param name="Name">What <see cref="Ops.CancelRender"/> calls it (null: it is not stopped).</param>
/// <param name="BeatsPerBar">The song's time signature, in quarters.</param>
public sealed record RenderArgs(List<RenderDevice> Devices, string Input, string Output, RenderRules Rules, int BlockSize = 512, double Bpm = 120, string? Name = null, int BeatsPerBar = 4) : INamedRender;

/// <param name="Broken">Which of its plug-ins (their places in the request; 0: a note's instrument) gave broken sound, which was silenced there. Null: none.</param>
public sealed record RenderResult(int Frames, int SampleRate, int Channels, int LatencyTrimmed, double TailSeconds, bool TailCapped, double PeakDb, double Milliseconds,
                                  List<int>? Broken = null);

/// <summary>
/// Opens (or brings to the front) the editor of a chain device: a live instance with this state, in
/// a window owned by <see cref="Owner"/> (the app's main window handle, 0 for none). When live playback
/// holds an instance of that lane device (<see cref="Lane"/>, <see cref="Device"/>), the window edits it.
/// </summary>
/// <param name="Back">It was open before the plug-ins had to be loaded again: it comes back at its place, without taking the keyboard (null: it is opened by hand).</param>
/// <param name="KeepAtEnd">Its settings are asked for only when they are surely needed (<see cref="KeepSettingsArgs"/>): it went down while it handed them over.</param>
public sealed record OpenEditorArgs(string Key, string Path, string ClassId, string State, string Title, long Owner,
                                   string? Lane = null, string? Device = null, EditorPlace? Back = null, bool KeepAtEnd = false);

public sealed record EditorKey(string Key);

public sealed record GivenSettings(string Key, string State);

/// <summary>Where a window is on the screen (its top left corner).</summary>
public sealed record EditorPlace(string Key, int X, int Y);

/// <param name="On">Something was done in the window, and what it changed, if anything, is to come. False: it came (<see cref="Ops.SettingsChanged"/>), or it was nothing.</param>
public sealed record EditorTouched(string Key, bool On);

/// <param name="Surely">They are needed (an export, the window closes): also from a plug-in that is asked only then.</param>
public sealed record KeepSettingsArgs(bool Surely = true);

/// <summary>A plug-in's settings as they are now; they are the device's from here on.</summary>
/// <param name="Key">The device, as its window is called (<see cref="OpenEditorArgs.Key"/>).</param>
/// <param name="ClassId">The plug-in: the device may have been given another one meanwhile.</param>
/// <param name="State">As <see cref="StateBlob.State"/>; null: the plug-in does not hand them over, the ones before stay.</param>
/// <param name="ByApp">The app set a value; false: they were changed in the plug-in's window.</param>
/// <param name="At">When playback's plug-in had them, for <see cref="LiveArrangement.Settings"/> (0: playback has none).</param>
public sealed record DeviceSettings(string Key, string ClassId, string? State, bool ByApp = false, long At = 0);

/// <param name="X">Its left edge on the screen, and <paramref name="Y"/> its top.</param>
public sealed record EditorInfo(string Key, int Width, int Height, bool Reused, int X = 0, int Y = 0);


/// <summary>A plug-in with a state, and a .vstpreset file to write it to or read a state from.</summary>
public sealed record PresetArgs(string Path, string ClassId, string State, string File);

/// <summary>
/// A chain device's parameters: from the instance its window (<see cref="Key"/>) or playback has, else from a
/// short-lived one at <see cref="State"/>. <see cref="Values"/> (parameter id to normalised value) are set first when given.
/// </summary>
public sealed record DeviceParametersArgs(string Path, string ClassId, string State, string Key, Dictionary<uint, double>? Values = null,
                                         string? Lane = null, string? Device = null);

/// <summary>The device's parameters and what it reports about itself.</summary>
/// <param name="State">Its settings after values were set on a short-lived instance; else null (a <see cref="Ops.SettingsChanged"/> event tells them).</param>
public sealed record DeviceParametersResult(List<ParameterInfo> Parameters, string? State, int LatencySamples, int TailSamples,
                                            int Inputs, int Outputs, bool Live);

/// <summary>
/// Plays one note on an instrument (a fresh instance with this state) and writes what it sounds:
/// the note held for <see cref="LengthSeconds"/>, then its release until the tail rules end it.
/// <see cref="Musical"/> gives the instrument a playing transport at <see cref="Bpm"/> (some synths
/// need one). <see cref="WarmupMs"/> keeps feeding silence that long first, for instruments that
/// load their samples in the background (Addictive Drums). The result is a one-shot sample of the note.
/// The transport stands at the note while the instrument warms up and runs from the note on, block by block,
/// at <see cref="Bpm"/> from <see cref="PhaseBeats"/> (the note's place in its bar, in beats), so a
/// tempo-synced LFO moves through the note as it does in the song. <see cref="Ramps"/> change automated
/// parameters during the note (each from the note's start, seconds), on top of the values at its start.
/// </summary>
/// <param name="Name">What <see cref="Ops.CancelRender"/> calls it (null: it is not stopped).</param>
public sealed record RenderNoteArgs(RenderDevice Instrument, int Note, double Velocity, double LengthSeconds, string Output,
                                    RenderRules Rules, int SampleRate = 44100, int BlockSize = 512, bool Musical = true, double Bpm = 120,
                                    int WarmupBlocks = 2, int WarmupMs = 0, double PhaseBeats = 0, int BeatsPerBar = 4,
                                    List<ParameterRamp>? Ramps = null, string? Name = null) : INamedRender;

/// <summary>An automated parameter's values during a rendered sound: <see cref="Values"/>[i] from <see cref="Seconds"/>[i] (after the sound's start) on.</summary>
public sealed record ParameterRamp(uint Id, double[] Seconds, double[] Values)
{
    /// <summary>The value at a time after the sound's start (the first before its first point).</summary>
    public double At(double seconds)
    {
        if (Values.Length == 0) return 0;
        int lo = 0, hi = Seconds.Length - 1;
        if (seconds <= Seconds[0]) return Values[0];
        while (lo < hi) { int mid = (lo + hi + 1) / 2; if (Seconds[mid] <= seconds) lo = mid; else hi = mid - 1; }
        return Values[lo];
    }
}

/// <summary>Times each device's process() over <see cref="Seconds"/> of signal in blocks of <see cref="BlockSize"/> (instruments get a note every 250 ms).</summary>
public sealed record BenchmarkArgs(List<RenderDevice> Devices, int SampleRate = 48000, int BlockSize = 128, double Seconds = 10);

/// <summary>Per device: microseconds per block (mean, 99th percentile, worst), against the block's real-time budget.</summary>
public sealed record BenchmarkResult(double BudgetMicroseconds, List<DeviceTiming> Devices);
public sealed record DeviceTiming(string Name, bool Instrument, double MeanMicroseconds, double P99Microseconds, double MaxMicroseconds);

// ---- Live playback: the arrangement plays in the plug-in host, lanes through their live chains ----

/// <summary>
/// The output to open: "wasapi" (shared), "wasapi-exclusive" or "asio", a device or driver name (empty:
/// default), and the buffer; or "offline": no device, the engine runs only for <see cref="Ops.LiveBounce"/>, at the rate given (0: 48 kHz).
/// </summary>
/// <summary>The output: driver, device, buffer size in frames (0: the driver's own) and sample rate (0: the device's).</summary>
public sealed record LiveOutput(string Driver = "wasapi", string Device = "", int LatencyMs = 10, int BufferFrames = 0, int SampleRate = 0);

/// <summary>What an ASIO driver offers: the rates it takes, its buffer sizes, and what it runs at now.</summary>
public sealed record AsioInfo(string Driver, int[] SampleRates, int CurrentRate, int BufferMin, int BufferMax, int BufferPreferred, int BufferGranularity);

public sealed record AsioArgs(string Driver);

public sealed record LiveOpenResult(int SampleRate, int LatencyFrames, string Name);

/// <summary>A device of a lane's live chain (its id is the chain device's, so a window and an automation curve find it).</summary>
public sealed record LiveDevice(string Id, string Path, string ClassId, string State, bool Bypass);

/// <summary>
/// An automated parameter of a lane's, group's or Main's device: its curve over the song (points as three lists, 0..1), which
/// playback follows all the time. The value is rounded to <see cref="Step"/> (0: not), as the export's is.
/// </summary>
/// <param name="Holds">The points that keep their value until the next one (their numbers).</param>
public sealed record LiveCurve(string Device, uint Parameter, double[] Times, double[] Values, int[] Holds, double Step);

/// <summary>A lane: its effects in order, and an instrument that plays its note instead of samples (null: samples).</summary>
/// <param name="Level">How loud osu! plays the lane's kind of sound against a hitnormal. It comes after the lane's devices, before its group's.</param>
public sealed record LiveLane(string Id, List<LiveDevice> Devices, LiveDevice? Instrument = null, int Note = 60, double NoteSeconds = 0.25, string? Group = null, string? Audio = null,
                              List<LiveCurve>? Curves = null, float Level = 1);

/// <summary>
/// A group of lanes (its id is "group:" and the group's): with devices it is a bus (its lanes' output is summed, the
/// devices run on the sum, then its level), without it only carries the group's level over its lanes. Its lanes name it in <see cref="LiveLane.Group"/>.
/// </summary>
public sealed record LiveGroup(string Id, List<LiveDevice> Devices, List<LiveCurve>? Curves = null);

/// <summary>
/// One hit: when, on which lane (index into the lanes), the sample (a float WAV at the engine's rate;
/// null on an instrument lane), its sample box in frames, its gain per side (velocity, osu! volume,
/// box gain and pan), its speed (pitch) and the instrument velocity. A MIDI track's note gives its own pitch and length (<see cref="Note"/>,
/// <see cref="NoteSeconds"/>); a drum lane's instrument plays the lane's note. <see cref="PostGain"/> is the
/// lane's level after its chain from this hit on (osu! applies a hit's volume to the finished file), and so are
/// <see cref="PanL"/> and <see cref="PanR"/> its pan there. The fades (frames) are the short ones at a cut start and end.
/// A hit with a sample on an instrument lane plays the sample in the instrument's place.
/// </summary>
public sealed record LiveHit(double Time, int Lane, string? Sample, int Start, int End, float Left, float Right, double Step,
                             float Velocity, int? Note = null, double? NoteSeconds = null,
                             float PostGain = 1, float PanL = 1, float PanR = 1, int FadeIn = 0, int FadeOut = 0);

public sealed record LiveTrack(string Name, string Path);

/// <summary>
/// The hitnormal that is added where a moment has none: the project's default one, or the one of the player's skin. Which moments
/// those are is decided as each comes, by what is heard then, as mutes and faders move while it plays. It is as loud as osu!'s
/// volume line there (the moment's loudest sound, up to 100 %), and no device works on it: in osu! it is a file of its own.
/// </summary>
/// <param name="Sounds">Its sounds: the skin has one for each sample set.</param>
/// <param name="Skin">It is the skin's, which only the line turns down: never under osu!'s quietest one.</param>
/// <param name="Level">Its level where no hitnormal is heard.</param>
/// <param name="UnderSynths">Its level where only synths are heard, one of them as the hitnormal (0: not there).</param>
/// <param name="Normals">The lanes that play as hitnormals (indices into the lanes).</param>
/// <param name="Synths">The lanes that are synths.</param>
/// <param name="Times">The moments, in seconds and in order.</param>
/// <param name="Which">For each moment its sound (an index into the sounds).</param>
/// <param name="Lanes">For each moment the lanes that sound there.</param>
/// <param name="Levels">For each of those how loud, before the lane's fader, its group's and Main's.</param>
public sealed record LiveFill(LiveFillSound[] Sounds, bool Skin, float Level, float UnderSynths, int[] Normals, int[] Synths, double[] Times, int[] Which, int[][] Lanes, float[][] Levels);

/// <summary>A sound of <see cref="LiveFill"/>: a float WAV at the engine's rate that starts at frame <paramref name="Start"/>, faded in over <paramref name="FadeIn"/>.</summary>
public sealed record LiveFillSound(string Sample, int Start = 0, int FadeIn = 0);

/// <summary>
/// Everything a play needs; audio files are float WAV at the engine's rate. A patch (<see cref="KeepLanes"/>, <see cref="KeepGroups"/>
/// or <see cref="KeepFill"/>) leaves out what did not change since <see cref="BaseRevision"/>: the named lanes come as bare
/// ids without devices or hits, and the host takes them from the arrangement it holds.
/// </summary>
/// <param name="Settings">
/// The latest <see cref="DeviceSettings.At"/> that is in it. A plug-in whose settings were told after that keeps them: the ones here are
/// from before, and the next arrangement has them.
/// </param>
/// <param name="Level">How loud osu! plays a hitnormal: what the lanes' sum is turned down to, after Main.</param>
public sealed record LiveArrangement(string? Song, List<LiveTrack> Stems, List<LiveLane> Lanes, List<LiveHit> Hits,
                                     List<double> Beats, int BeatsPerBar, double SongSeconds, List<LiveGroup>? Groups = null, LiveGroup? Main = null,
                                     List<string>? KeepLanes = null, bool KeepGroups = false, int BaseRevision = 0, long Settings = 0,
                                     LiveFill? Fill = null, bool KeepFill = false, float Level = 1);

/// <summary>What the host answers to a loaded arrangement: which revision it now holds (a patch names the one it builds on).</summary>
/// <param name="LeftOut">The plug-ins that could not be loaded: the rest plays without them.</param>
public sealed record LiveLoadResult(int Revision = 0, List<LeftOut>? LeftOut = null);

/// <summary>A device playback goes without, and why ("it could not be loaded: …").</summary>
public sealed record LeftOut(string Lane, string Device, string Why);

/// <summary>
/// Gains (linear, squared from the sliders), lane mutes, the loop and the click. Without <see cref="Limit"/> nothing holds the output
/// under full scale (a render limited later); without <see cref="Fill"/> only the lanes are heard (one is soloed). At a
/// <see cref="Speed"/> under 1 the finished mix is played slower, at its own pitch (never in a render).
/// </summary>
public sealed record LiveMix(double Master, double Song, double Pattern, Dictionary<string, double> Stems, Dictionary<string, double> Lanes,
                             List<string> MutedLanes, double[]? Loop, bool Metronome, Dictionary<string, double>? Pans = null, bool Limit = true, bool Fill = true, double Speed = 1);

public sealed record LivePlayArgs(double From);

/// <summary>
/// A hand on a knob of a live plug-in's own window: which one, and what it did since the last of these for it (they come about
/// 30 times a second until it lets go).
/// </summary>
/// <param name="Lane">The lane, group or Main the device is on.</param>
/// <param name="Steps">As <see cref="ParameterInfo.StepCount"/>.</param>
/// <param name="Began">The first one of this move.</param>
/// <param name="Ended">The last one: the hand is off.</param>
/// <param name="ByHand">The plug-in said the mouse took hold of it; false: it only reported new values.</param>
/// <param name="From">The value before the move.</param>
public sealed record KnobMove(string Lane, string Device, uint Parameter, string Title, int Steps, bool Automatable,
                              bool Began, bool Ended, bool ByHand, double From, List<KnobPoint> Points);

/// <summary>
/// Several knobs set in one go in a plug-in's own window, which is no turning of any of them: a preset, or a click that sets a
/// few (an equaliser's band added). Their curves play on and nothing is recorded; their values are to be read anew.
/// </summary>
/// <param name="Shown">Of a click that set a few, the first one that slides; null for a preset.</param>
public sealed record KnobsSet(string Lane, string Device, KnobMove? Shown);

/// <summary>A knob's value (0..1), and the song time heard as it was set (null: stopped).</summary>
public sealed record KnobPoint(double? Time, double Value);

/// <summary>What a plug-in does not come back from: a block of sound, in playback or in a render, or something on the windows' thread.</summary>
public enum StuckIn { Playback, Render, Window }

/// <summary>A plug-in has been in the same call for so long.</summary>
public sealed record PluginStuck(StuckIn In, int Seconds)
{
    /// <summary>The user stopped it: it may only have been slow.</summary>
    public bool ByUser { get; init; }
    /// <summary>The user cancelled what waited for it, and meant no plug-in: it is not left out for that.</summary>
    public bool Cancelled { get; init; }
}

/// <summary>A plug-in has been in one step for so long (0 seconds: it is out of it again).</summary>
/// <param name="Lane">The track it is on, and <paramref name="Device"/> its place there ("": it is loaded for something else).</param>
/// <param name="Answers">It lets messages in: it may show a window of its own and wait for the user.</param>
public sealed record PluginSlow(HostStep Step, string Name, string Lane, string Device, int Seconds, bool Answers = false)
{
    /// <summary>Such a step is part of loading a plug-in: without it, the plug-in is not there.</summary>
    public static bool Loads(HostStep step) => step is HostStep.Load or HostStep.SettingsIn or HostStep.WarmUp;

    /// <summary>What it is at, as in "after 40 s of loading".</summary>
    public static string Doing(HostStep step) => step switch
    {
        HostStep.Load => "loading",
        HostStep.SettingsIn => "taking its settings",
        HostStep.WarmUp => "warming up",
        HostStep.OpenWindow => "opening its window",
        HostStep.Message => "handling something done in its window",
        HostStep.Render => "rendering",
        _ => "at work",
    };

    /// <summary>What is said when the user does not wait for it any longer.</summary>
    public string Stopped => $"{Name} was stopped {After(Seconds, Step)}.";

    /// <summary>When it was stopped: "after 40 s of loading".</summary>
    public static string After(int seconds, HostStep step) => Doing(step) is var doing && doing != Doing(HostStep.None) ? $"after {seconds} s of {doing}" : $"after {seconds} s";
}

public sealed record LiveNotesArgs(string Lane, int[] Pitches, float Velocity, double Seconds);

public sealed record LivePreviewArgs(string Path, int Start = 0, int End = 0, float Gain = 1, bool Over = false);

/// <summary>The engine now: transport, CPU (share of the buffer's time the callback took), latencies, errors, per-device CPU.</summary>
public sealed record LiveState(bool Open, bool Playing, double Position, double CpuPercent, double PeakCpuPercent, int SampleRate,
                               int OutputLatencyFrames, int PluginLatencyFrames, string Output, string? Error, bool Previewing,
                               Dictionary<string, double> DeviceCpu, Dictionary<string, double>? Meters = null,
                               int Late = 0, int Overrun = 0, double MaxGapMs = 0, int Gc0 = 0, int Gc2 = 0);

/// <summary>Plays the loaded arrangement from <see cref="From"/> for <see cref="Seconds"/> into a float WAV, as the output would hear it, in callbacks of <see cref="BlockFrames"/>.</summary>
public sealed record LiveBounceArgs(double From, double Seconds, string Output, int BlockFrames = 256);

/// <summary>Plays an arrangement on a separate, offline live engine (its own instances) into a float WAV: the live side of the live versus export check.</summary>
/// <param name="OnLive">Render on playback's own engine and plug-ins (playback stopped: its output is let go, and the next Play opens it), not a second set of instances.</param>
/// <param name="SampleRate">The separate engine's rate, which the arrangement's audio files are at.</param>
/// <param name="Name">What <see cref="Ops.CancelRender"/> calls it (null: it is not stopped).</param>
public sealed record LiveRenderArgs(LiveArrangement Arrangement, LiveMix Mix, double From, double Seconds, string Output, bool OnLive = false, int SampleRate = 48000, string? Name = null) : INamedRender;

/// <summary>A render into a file that can be stopped by its name. The host writes the file until it is through with it, stopped or not.</summary>
public interface INamedRender { string? Name { get; } }

/// <summary>The render to stop, by its <see cref="INamedRender.Name"/>.</summary>
public sealed record CancelRenderArgs(string Name);

/// <summary>How long a render lets automated parameter values settle before its sound starts.</summary>
public static class RenderSettle
{
    public static double Seconds { get; set; } = 1.0;

    public static int Blocks(bool automated, int sampleRate, int blockSize) =>
        automated ? (int)Math.Ceiling(Seconds * sampleRate / Math.Max(1, blockSize)) : 0;
}
