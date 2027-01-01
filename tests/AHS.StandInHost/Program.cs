using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AHS.Plugins;

// AHS.StandInHost --pipe <name>: answers as the plug-in host does and writes what it holds, one line per request, into
// standin.log beside the first "plug-in" it is given (a file the test made). It keeps a record as the real one does. Note 1 fails, note 2 ends the process, note 3 takes long.
// Every note's begin and end go into renders.log there, with the process and when that began. A plug-in called one-exit, one-fail, one-silent or one-hang
// does that while another process renders with it. What a hand does in a plug-in's window is the request "turn" (Turn).
// Every file that is looked at goes into scan.log beside it, with the process. One called falls takes the process down, falls-later only one
// that looked at others before, fails is answered with an error, and hangs never.
// Playback goes without a plug-in called Broken… until a file with .mended after its name is there, one called Heavy… takes the process down
// as it is loaded a second time, and one called Endless… is never loaded: what is asked for after it waits too. One called Never… is loaded
// for playback, but never for a render. A note of one called Patient… ends only when the render is stopped by its name.
// A plug-in called ill… gives broken sound while no file with .mended after its name is there.
// While a file with .held after a plug-in's name is there, what loads or renders that plug-in waits, and the rest is answered meanwhile.
// A copy of this program called …-silent-… does not answer hello (it says "asked" then), one called …-refuses-… answers it with an error.
// A plug-in loaded for a moment is an instrument when it is called Synth…. One called Fleeting… takes the process down as it is asked for its settings.
// One called Mono… has one input. While a file with .falls or .hangs after a plug-in's name is there, loading it for a moment does that.
// One called Windowless… has no window to open.
// The request "rate" is an output that runs at another rate by itself.
string name = args[Array.IndexOf(args, "--pipe") + 1];
using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
pipe.Connect(10_000);
var utf8 = new UTF8Encoding(false);
using var reader = new StreamReader(pipe, utf8);
using var writer = new StreamWriter(pipe, utf8) { AutoFlush = true, NewLine = "\n" };
if (Array.IndexOf(args, "--states") is >= 0 and var states) StateStore.Folder = args[states + 1];
int place = Array.IndexOf(args, "--record");
var record = place >= 0 ? HostRecord.Create(args[place + 1]) : HostRecord.InMemory();
var recorded = new Dictionary<string, int>();
LiveArrangement? held = null;
int revision = 0;
bool playing = false;
// The song's clock: where it was at a moment, and how fast it goes from there.
double from = 0, speed = 1;
long since = 0;
int rate = 8000;                    // one no project is rendered at: the app does not keep it in its settings
long previewed = 0;                 // when the preview ends (of the Stopwatch)
double Place() => playing ? from + Stopwatch.GetElapsedTime(since).TotalSeconds * speed : from;
string? log = null;
var waiting = new List<string>();
var windows = new Dictionary<string, Window>();
var nothing = new object();         // no answer
bool hangs = false;
var patient = new Dictionary<string, int>();
int looked = 0;
var loaded = new List<string>();    // for a moment, to be put on a track
var one = new object();             // one request at a time, also those that waited

void Answer(string line)
{
    try { writer.WriteLine(line); }
    catch (IOException) { Environment.Exit(0); }          // the app went
}

void Log(string line, string? plugin = null)
{
    waiting.Add(line);
    if (log is null && plugin is not null) log = Path.Combine(Path.GetDirectoryName(plugin)!, "standin.log");
    if (log is null) return;
    Append(log, waiting);
    waiting.Clear();
}

// Several of these processes may write at once: one after the other (Windows alone sees to that, other systems do not).
static void Append(string file, IEnumerable<string> lines)
{
    using var one = new Mutex(false, "ahs-standin-log");
    try { one.WaitOne(); }
    catch (AbandonedMutexException) { /* it ended in the middle: it is ours */ }
    try
    {
        for (int i = 0; ; i++)
            try { File.AppendAllLines(file, lines); return; }
            catch (DirectoryNotFoundException) { return; }        // the test took the folder away: the real host has no log in there to wait for
            catch (IOException) when (i < 500) { Thread.Sleep(2); }
    }
    finally { one.ReleaseMutex(); }
}

static FileStream? Only(string plugin)
{
    try { return new FileStream(plugin + ".used", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
    catch (IOException) { return null; }
}

// Every plug-in playback has.
IEnumerable<(string Lane, LiveDevice Device)> Devices() =>
    held is not { } a ? [] : a.Lanes.SelectMany(l => l.Devices.Append(l.Instrument).OfType<LiveDevice>().Select(d => (l.Id, d)))
        .Concat((a.Groups ?? []).Append(a.Main).OfType<LiveGroup>().SelectMany(g => g.Devices.Select(d => (g.Id, d))))
        .Where(x => !x.d.Path.StartsWith("native:", StringComparison.Ordinal));

// The same as lane/device=state.
IEnumerable<(string Text, string Path)> Holds() => Devices().Select(x => ($"{x.Lane}/{x.Device.Id}={x.Device.State}", x.Device.Path)).Order();

void Record()
{
    var now = Devices().ToDictionary(x => $"{x.Lane}/{x.Device.Id}");
    foreach (string gone in recorded.Keys.Where(k => !now.ContainsKey(k)).ToList()) { record.Gone(recorded[gone]); recorded.Remove(gone); }
    foreach (var (key, x) in now) if (!recorded.ContainsKey(key)) recorded[key] = record.Add(Path.GetFileNameWithoutExtension(x.Device.Path), x.Device.Path, x.Lane, x.Device.Id);
}

// The window's settings go to the app, as those of a plug-in in use do.
void Tell(string key, string? state, bool byApp = false) =>
    writer.WriteLine(Protocol.Event(Ops.SettingsChanged, new DeviceSettings(key, windows[key].Open.ClassId, state, byApp, state is null ? 0 : Stopwatch.GetTimestamp())));

void TellLast(string key)
{
    var (open, state, asked) = windows[key];
    if (asked is "slow") Thread.Sleep(20_000);
    if (asked is "crash") { _ = record.Do(HostStep.SettingsOut, recorded[$"{open.Lane}/{open.Device}"]); Environment.Exit(5); }
    if (asked is null) return;
    windows[key] = windows[key] with { Asked = null };
    Tell(key, state);
    writer.WriteLine(Protocol.Event(Ops.EditorTouched, new EditorTouched(key, false)));
}

// Loaded without end, said as the real host says it after half a minute.
object Endless(int number)
{
    _ = record.Do(HostStep.Load, number);
    var (called, on, at) = record.Of(number)!.Value;
    writer.WriteLine(Protocol.Event(Ops.Slow, new PluginSlow(HostStep.Load, called, on, at, 30)));
    hangs = true;
    return nothing;
}

object? EndlessFor(RenderDevice d) =>
    Path.GetFileName(d.Path) is var called && (called.StartsWith("Endless", StringComparison.Ordinal) || called.StartsWith("Never", StringComparison.Ordinal)) ? Endless(record.Add(Path.GetFileNameWithoutExtension(d.Path), d.Path, "", "")) : null;

object? Do(string op, JsonNode? sent, int id)
{
    if (hangs && !Ops.AtOnce(op)) return nothing;
    T Of<T>() => sent.Deserialize<T>(Protocol.Json)!;
    switch (op)
    {
        case Ops.Hello when Environment.ProcessPath!.Contains("-silent-", StringComparison.Ordinal): writer.WriteLine(Protocol.Event("asked", new { })); return nothing;
        case Ops.Hello when Environment.ProcessPath!.Contains("-refuses-", StringComparison.Ordinal): throw new InvalidOperationException("not now");
        case Ops.Hello: return new HelloResult(Protocol.Version, Environment.ProcessId, "stand-in");
        case Ops.LiveOpen: return new LiveOpenResult(rate, 0, "stand-in");
        case "rate": rate = (int)sent!["to"]!; return null;
        case Ops.LiveLoad:
            held = ArrangementDelta.Resolve(held, revision, Of<LiveArrangement>());
            Record();
            if (Devices().Where(x => Path.GetFileName(x.Device.Path).StartsWith("Endless", StringComparison.Ordinal)).Select(x => $"{x.Lane}/{x.Device.Id}").FirstOrDefault() is { } endless)
                return Endless(recorded[endless]);
            var broken = Devices().Where(x => Path.GetFileName(x.Device.Path).StartsWith("Broken", StringComparison.Ordinal) && !File.Exists(x.Device.Path + ".mended")).ToList();
            // It goes down as it is loaded a second time.
            foreach (var (_, d) in Devices().Where(x => Path.GetFileName(x.Device.Path).StartsWith("Heavy", StringComparison.Ordinal)))
            {
                if (File.Exists(d.Path + ".loaded"))
                {
                    _ = record.Do(HostStep.Load, recorded[Devices().Where(x => x.Device == d).Select(x => $"{x.Lane}/{x.Device.Id}").First()]);
                    Environment.Exit(6);
                }
                File.WriteAllText(d.Path + ".loaded", "");
            }
            if (held.Settings > 0) Log($"settings {held.Settings}");
            var holds = Holds().ToList();
            Log($"load {string.Join(' ', holds.Select(h => h.Text))}|{(held.Song is null ? "no song" : "song")}", holds.Select(h => h.Path).FirstOrDefault());
            return new LiveLoadResult(++revision, [.. broken.Select(x => new LeftOut(x.Lane, x.Device.Id, "could not be loaded: it is broken"))]);
        case Ops.LiveAt: Log($"at {Of<LivePlayArgs>().From}"); return null;
        case Ops.LivePlay: (from, since, playing) = (Of<LivePlayArgs>().From, Stopwatch.GetTimestamp(), true); Log("play"); return null;
        case Ops.LiveStop: (from, playing) = (Place(), false); Log("stop"); return null;
        case Ops.LivePreview:
            var heard = Of<LivePreviewArgs>();
            if (!heard.Over) (from, playing) = (Place(), false);
            previewed = Stopwatch.GetTimestamp() + (heard.End - heard.Start) * Stopwatch.Frequency / rate;
            Log("preview");
            return null;
        case Ops.LiveMix:
            double goes = Of<LiveMix>().Speed;
            if (goes == speed) return null;
            (from, since, speed) = (Place(), Stopwatch.GetTimestamp(), goes);
            Log($"speed {speed.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
            return null;
        case "lengthOf": return StateStore.Bytes(Of<StateBlob>().State).Length;
        // Takes memory, then goes down as a plug-in does that got none, or for another reason.
        case "allocate":
            // As a plug-in takes it, not from .NET, which stops well before a limit of Windows.
            try { for (int i = (int)sent!["megabytes"]!; i > 0; i--) System.Runtime.InteropServices.Marshal.AllocHGlobal(1 << 20); }
            catch (OutOfMemoryException) { /* it goes down */ }
            Environment.Exit(8);
            return null;
        case Ops.LiveRelease: Log("release"); return null;
        case Ops.LiveState: return new LiveState(true, playing, Place(), 0, 0, rate, 0, 0, "stand-in", null, Stopwatch.GetTimestamp() < previewed, []);
        case Ops.OpenEditor:
            var open = Of<OpenEditorArgs>();
            if (open.Title.StartsWith("Windowless", StringComparison.Ordinal)) throw new InvalidOperationException($"{open.Title} has no editor window.");
            if (open.Title.StartsWith("Falls", StringComparison.Ordinal) && open.Back is not null) Environment.Exit(4);
            windows[open.Key] = new(open, open.State, null);
            if (recorded.TryGetValue($"{open.Lane}/{open.Device}", out int shown)) record.Window(shown, true);
            Log($"window {open.Lane}/{open.Device}={open.State}{(open.Back is { } b ? $" back at {b.X},{b.Y}" : "")}{(open.KeepAtEnd ? " asked at the end" : "")}", open.Path);
            return new EditorInfo(open.Key, 100, 100, false, open.Back?.X ?? 300, open.Back?.Y ?? 200);
        case "turn":
            var turn = Of<Turn>();
            if (turn.At is [var x, var y]) writer.WriteLine(Protocol.Event(Ops.EditorMoved, new EditorPlace(turn.Key, x, y)));
            if (turn.State is null) { Tell(turn.Key, null); return null; }
            windows[turn.Key] = windows[turn.Key] with { State = turn.State, Asked = turn.Asked };
            if (turn.Asked is null) Tell(turn.Key, turn.State); else writer.WriteLine(Protocol.Event(Ops.EditorTouched, new EditorTouched(turn.Key, true)));
            return null;
        case Ops.KeepSettings:
            bool surely = Of<KeepSettingsArgs>().Surely;
            foreach (string key in windows.Keys.ToList()) if (surely || !windows[key].Open.KeepAtEnd) TellLast(key);
            return null;
        case Ops.GiveSettings:
            var given = Of<GivenSettings>();
            if (!windows.TryGetValue(given.Key, out var shows) || shows.State == given.State) return null;
            windows[given.Key] = shows with { State = given.State };
            Log($"given {shows.Open.Lane}/{shows.Open.Device}={given.State}");
            return null;
        case Ops.CloseEditor:
            string closing = Of<EditorKey>().Key;
            if (!windows.TryGetValue(closing, out var closed)) return null;
            TellLast(closing);
            windows.Remove(closing);
            if (recorded.TryGetValue($"{closed.Open.Lane}/{closed.Open.Device}", out int hidden)) record.Window(hidden, false);
            writer.WriteLine(Protocol.Event(Ops.EditorClosed, new EditorKey(closing)));
            Log($"closed {closed.Open.Lane}/{closed.Open.Device}");
            return null;
        // Playback's own plug-in is asked, or one is loaded for it, which needs a file.
        case Ops.DeviceParameters:
            var about = Of<DeviceParametersArgs>();
            var has = Devices().FirstOrDefault(x => (x.Lane, x.Device.Id) == (about.Lane, about.Device)).Device;
            if (has is null && about.Path.Length == 0) throw new InvalidOperationException("not installed");
            Log($"asked {Path.GetFileNameWithoutExtension(has?.Path ?? about.Path)}", has?.Path ?? about.Path);
            return new DeviceParametersResult([], null, 0, 0, Inputs(has?.Path ?? about.Path), 2, has is not null);
        // A value set in the app: the settings are the number then, told before the answer.
        case Ops.SetDeviceParameters:
            var set = Of<DeviceParametersArgs>();
            string to = Convert.ToBase64String(BitConverter.GetBytes(set.Values!.Values.First()));
            if (windows.ContainsKey(set.Key)) { windows[set.Key] = windows[set.Key] with { State = to }; Tell(set.Key, to, byApp: true); }
            return new DeviceParametersResult([], windows.ContainsKey(set.Key) ? null : to, 0, 0, 2, 2, windows.ContainsKey(set.Key));
        case Ops.RenderNote:
            var note = Of<RenderNoteArgs>();
            Log($"render with {Holds().Count()} loaded{In(note.BeatsPerBar)}{(note.Bpm == 120 ? "" : FormattableString.Invariant($" at {note.Bpm}"))}", note.Instrument.Path);
            string kind = Path.GetFileNameWithoutExtension(note.Instrument.Path), renders = Path.Combine(Path.GetDirectoryName(note.Instrument.Path)!, "renders.log");
            using (var only = kind.StartsWith("one-", StringComparison.Ordinal) ? Only(note.Instrument.Path) : null)
            {
                bool crowded = kind.StartsWith("one-", StringComparison.Ordinal) && only is null;
                using var self = Process.GetCurrentProcess();
                long began = self.StartTime.ToFileTimeUtc();
                Append(renders, [$"{Environment.ProcessId} begin {note.Note} {began}"]);
                if (EndlessFor(note.Instrument) is { } never) return never;
                if (kind.StartsWith("Patient", StringComparison.Ordinal)) { patient[note.Name ?? ""] = id; return nothing; }
                if (crowded && kind == "one-exit") Environment.Exit(1);
                if (crowded && kind == "one-hang") Thread.Sleep(60_000);
                Thread.Sleep(note.WarmupMs);
                Append(renders, [$"{Environment.ProcessId} end {note.Note} {began}"]);
                if (crowded && kind == "one-fail") throw new InvalidOperationException("only one copy may run");
                if (crowded && kind == "one-silent") { File.WriteAllBytes(note.Output, []); return new RenderResult(441, 44100, 2, 0, 0, false, -200, 1); }
            }
            if (note.Note == 1) throw new InvalidOperationException("the plug-in did not play");
            if (note.Note == 2) Environment.Exit(1);
            if (note.Note == 3) Thread.Sleep(1000);
            Wav(note.Output, 441, note.Note * 100);
            return new RenderResult(441, 44100, 2, 0, 0, false, -6, 1, Ill(note.Instrument) ? [0] : null);
        // Whether the synth plays one note at a time is asked with one of these: it hears nothing.
        case Ops.LiveRender:
            var live = Of<LiveRenderArgs>();
            if (live.Arrangement.Lanes[0].Instrument is { } sounds && EndlessFor(new(sounds.Path, sounds.ClassId, sounds.State)) is { } unheard) return unheard;
            if (live.Arrangement.Lanes[0].Instrument is { } asked && Path.GetFileName(asked.Path).StartsWith("one-", StringComparison.Ordinal))
            {
                using var only = Only(asked.Path);
                if (only is null) Environment.Exit(1);
                Thread.Sleep(200);
            }
            if (live.Arrangement.Lanes.SelectMany(l => l.Devices).FirstOrDefault() is { } first)
                Append(Path.Combine(Path.GetDirectoryName(first.Path)!, "songs.log"), [$"{live.SampleRate}|{live.OnLive}|{live.Arrangement.Song}"]);
            Wav(live.Output, (int)(live.Seconds * 44100), null);
            return null;
        case Ops.CancelRender:
            if (patient.Remove(Of<CancelRenderArgs>().Name, out int waits)) writer.WriteLine(Protocol.Failure(waits, "Stopped."));
            Log("cancel");
            return null;
        // Its effects change nothing.
        case Ops.Render:
            var effects = Of<RenderArgs>();
            Log($"effects {string.Join(' ', effects.Devices.Select(d => Path.GetFileNameWithoutExtension(d.Path)))}{In(effects.BeatsPerBar)}", effects.Devices[0].Path);
            foreach (var d in effects.Devices) if (EndlessFor(d) is { } endlessly) return endlessly;
            File.Copy(effects.Input, effects.Output, overwrite: true);
            var ill = Enumerable.Range(0, effects.Devices.Count).Where(i => Ill(effects.Devices[i])).ToList();
            return new RenderResult(441, 44100, 2, 0, 0, false, -6, 1, ill.Count > 0 ? ill : null);
        case Ops.Scan:
            string file = Of<ScanArgs>().Path, called = Path.GetFileNameWithoutExtension(file);
            Append(Path.Combine(Path.GetDirectoryName(file)!, "scan.log"), [$"{Environment.ProcessId} {called}"]);
            if (called is "falls" || called is "falls-later" && looked > 0) Environment.Exit(3);
            if (called is "hangs") return nothing;
            looked++;
            if (called is "fails") throw new InvalidOperationException("not a plug-in");
            return new List<PluginClass> { new("00", called, "", "", "Audio Module Class", "Fx", false, true) };
        case Ops.Load:
            var asks = Of<LoadArgs>();
            string title = Path.GetFileNameWithoutExtension(asks.Path);
            if (File.Exists(asks.Path + ".falls")) Environment.Exit(3);
            if (File.Exists(asks.Path + ".hangs")) return Endless(record.Add(title, asks.Path, "", ""));
            loaded.Add(title);
            Log($"loaded {title}", asks.Path);
            return new LoadResult(loaded.Count, title, "", title.StartsWith("Synth", StringComparison.Ordinal), 0, 0, Inputs(asks.Path), 2, 0, false);
        case Ops.GetState:
            if (loaded[Of<InstanceArgs>().Instance - 1].Contains("Fleeting", StringComparison.Ordinal)) Environment.Exit(3);
            return new StateBlob(Of<InstanceArgs>().Instance, "Sw==");
        case Ops.Unload: Log($"unloaded {loaded[Of<InstanceArgs>().Instance - 1]}"); return null;
        case Ops.DebugCrash: Environment.Exit(3); return null;
        // A plug-in in use hangs, in its sound or in what is asked of it, and what asked for this waits for it.
        case "hang":
            int hangs = recorded[(string)sent!["key"]!];
            bool sound = (string?)sent["in"] != "remove";
            if (sound) record.Playing(hangs); else _ = record.Do(HostStep.Remove, hangs);
            writer.WriteLine(Protocol.Event(Ops.Stuck, new PluginStuck(sound ? StuckIn.Playback : StuckIn.Window, sound ? 5 : 10)));
            return nothing;
        default: return null;
    }
}

static bool Ill(RenderDevice d) => Path.GetFileName(d.Path).StartsWith("ill", StringComparison.Ordinal) && !File.Exists(d.Path + ".mended");

static int Inputs(string path) => Path.GetFileName(path).StartsWith("Mono", StringComparison.Ordinal) ? 1 : 2;

// A time signature that is not the usual one.
static string In(int beats) => beats == 4 ? "" : $" in {beats}/4";

static void Wav(string file, int frames, int? first)
{
    using var wav = new BinaryWriter(File.Create(file));
    wav.Write("RIFF"u8); wav.Write(36 + frames * 4); wav.Write("WAVEfmt "u8); wav.Write(16);
    wav.Write((short)1); wav.Write((short)2); wav.Write(44100); wav.Write(44100 * 4); wav.Write((short)4); wav.Write((short)16);
    wav.Write("data"u8); wav.Write(frames * 4);
    for (int i = 0; i < frames * 2; i++) wav.Write((short)(first + i ?? 0));
}

while (reader.ReadLine() is { } line)
{
    var message = JsonNode.Parse(line)!;
    int id = (int)message["id"]!;
    string op = (string)message["op"]!;
    if (op == Ops.Quit) { record.Dispose(); return; }
    if (op is Ops.LiveLoad or Ops.LiveRender && Held(op, message["args"]))
    {
        _ = Task.Run(() => { while (Held(op, message["args"])) Thread.Sleep(5); Run(id, op, message["args"]); });
        continue;
    }
    Run(id, op, message["args"]);
}

void Run(int id, string op, JsonNode? args)
{
    lock (one)
    {
        string answer;
        try
        {
            object? done = Do(op, args, id);
            if (ReferenceEquals(done, nothing)) return;
            answer = Protocol.Answer(id, done);
        }
        catch (Exception e) { answer = JsonSerializer.Serialize(new { id, ok = false, error = e.Message }); }
        Answer(answer);
    }
}

static bool Held(string op, JsonNode? args)
{
    var a = op == Ops.LiveLoad ? args.Deserialize<LiveArrangement>(Protocol.Json)! : args.Deserialize<LiveRenderArgs>(Protocol.Json)!.Arrangement;
    return a.Lanes.SelectMany(l => l.Devices.Append(l.Instrument)).Concat((a.Groups ?? []).Append(a.Main).SelectMany(g => g?.Devices ?? [])).Any(d => d is not null && File.Exists(d.Path + ".held"));
}

/// <summary>An open window: how it was opened, the plug-in's settings, and what happens when it is asked for them (null: the app has them).</summary>
record Window(OpenEditorArgs Open, string State, string? Asked);

/// <summary>
/// A hand on a plug-in's window: it has other settings (null: it does not hand them over), told now, or when they are asked for
/// (<see cref="Asked"/>: "tell", "slow" takes 20 s, "crash" goes down over it). <see cref="At"/>: the window is put there.
/// </summary>
record Turn(string Key, string? State, string? Asked = null, int[]? At = null);
