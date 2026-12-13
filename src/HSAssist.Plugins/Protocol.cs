using System.Text.Json;
using System.Text.Json.Nodes;

namespace HSAssist.Plugins;

/// <summary>
/// The pipe protocol between the app and HSAssist.PluginHost: one JSON object per line each way.
/// A request is <c>{"id":1,"op":"load","args":{...}}</c>; its answer is
/// <c>{"id":1,"ok":true,"result":{...}}</c> or <c>{"id":1,"ok":false,"error":"..."}</c>.
/// </summary>
public static class Protocol
{
    /// <summary>Both sides must agree on this; the app checks it with hello.</summary>
    public const int Version = 1;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Request(int id, string op, object? args) =>
        new JsonObject { ["id"] = id, ["op"] = op, ["args"] = args is null ? null : JsonSerializer.SerializeToNode(args, Json) }.ToJsonString();

    public static string Answer(int id, object? result) =>
        new JsonObject { ["id"] = id, ["ok"] = true, ["result"] = result is null ? null : JsonSerializer.SerializeToNode(result, Json) }.ToJsonString();

    public static string Event(string name, object payload)
    {
        var node = JsonSerializer.SerializeToNode(payload, Json)!.AsObject();
        node["event"] = name;
        return node.ToJsonString();
    }

    public static string Failure(int id, string error) =>
        new JsonObject { ["id"] = id, ["ok"] = false, ["error"] = error }.ToJsonString();
}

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
    public const string OpenEditor = "openEditor";
    public const string EditorState = "editorState";
    public const string CloseEditor = "closeEditor";
    public const string SavePreset = "savePreset";
    public const string DeviceParameters = "deviceParameters";
    public const string SetDeviceParameters = "setDeviceParameters";
    public const string LoadPreset = "loadPreset";
    /// <summary>Event: an editor window closed; carries "key" and "state" (base64).</summary>
    public const string EditorClosed = "editorClosed";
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
public sealed record RenderDevice(string Path, string ClassId, string State, Dictionary<uint, double>? Parameters = null);

/// <summary>
/// Renders <see cref="Input"/> (a WAV file) through the devices in order and writes
/// <see cref="Output"/> (32-bit float WAV), each device's latency removed and its tail kept by the rules.
/// </summary>
public sealed record RenderArgs(List<RenderDevice> Devices, string Input, string Output, RenderRules Rules, int BlockSize = 512);

public sealed record RenderResult(int Frames, int SampleRate, int Channels, int LatencyTrimmed, double TailSeconds, bool TailCapped, double PeakDb, double Milliseconds);

/// <summary>
/// Opens (or brings to the front) the editor of a chain device: a live instance with this state, in
/// a window owned by <see cref="Owner"/> (the app's main window handle, 0 for none).
/// </summary>
public sealed record OpenEditorArgs(string Key, string Path, string ClassId, string State, string Title, long Owner);

public sealed record EditorKey(string Key);

public sealed record EditorInfo(string Key, int Width, int Height, bool Reused);


/// <summary>A plug-in with a state, and a .vstpreset file to write it to or read a state from.</summary>
public sealed record PresetArgs(string Path, string ClassId, string State, string File);

/// <summary>
/// A chain device's parameters: from its open window's live instance when <see cref="Key"/> names an
/// open one, else from a short-lived instance at <see cref="State"/>. <see cref="Values"/> (parameter
/// id to normalised value) are set first when given.
/// </summary>
public sealed record DeviceParametersArgs(string Path, string ClassId, string State, string? Key, Dictionary<uint, double>? Values = null);

/// <summary>The device's parameters, its state after any change, and what it reports about itself.</summary>
public sealed record DeviceParametersResult(List<ParameterInfo> Parameters, string State, int LatencySamples, int TailSamples,
                                            int Inputs, int Outputs, bool Live);

/// <summary>
/// Plays one note on an instrument (a fresh instance with this state) and writes what it sounds:
/// the note held for <see cref="LengthSeconds"/>, then its release until the tail rules end it.
/// <see cref="Musical"/> gives the instrument a playing transport at <see cref="Bpm"/> (some synths
/// need one). <see cref="WarmupMs"/> keeps feeding silence that long first, for instruments that
/// load their samples in the background (Addictive Drums). The result is a one-shot sample of the note.
/// </summary>
public sealed record RenderNoteArgs(RenderDevice Instrument, int Note, double Velocity, double LengthSeconds, string Output,
                                    RenderRules Rules, int SampleRate = 44100, int BlockSize = 512, bool Musical = true, double Bpm = 120,
                                    int WarmupBlocks = 2, int WarmupMs = 0);
