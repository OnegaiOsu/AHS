using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HSAssist.Plugins;

// HSAssist.StandInHost --pipe <name>: answers as the plug-in host does and writes what it holds, one line per request, into
// standin.log beside the first "plug-in" it is given (a file the test made). Note 1 fails, note 2 ends the process, note 3 takes long.
string name = args[Array.IndexOf(args, "--pipe") + 1];
using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
pipe.Connect(10_000);
var utf8 = new UTF8Encoding(false);
using var reader = new StreamReader(pipe, utf8);
using var writer = new StreamWriter(pipe, utf8) { AutoFlush = true, NewLine = "\n" };
LiveArrangement? held = null;
int revision = 0;
bool playing = false;
string? log = null;
var waiting = new List<string>();
var editors = new Dictionary<string, string>();

void Log(string line, string? plugin = null)
{
    waiting.Add(line);
    if (log is null && plugin is not null) log = Path.Combine(Path.GetDirectoryName(plugin)!, "standin.log");
    if (log is null) return;
    File.AppendAllLines(log, waiting);
    waiting.Clear();
}

// Every plug-in playback has, as lane/device=state.
IEnumerable<(string Text, string Path)> Holds() =>
    held is not { } a ? [] : a.Lanes.SelectMany(l => l.Devices.Append(l.Instrument).OfType<LiveDevice>().Select(d => (l.Id, d)))
        .Concat((a.Groups ?? []).Append(a.Main).OfType<LiveGroup>().SelectMany(g => g.Devices.Select(d => (g.Id, d))))
        .Where(x => !x.d.Path.StartsWith("native:", StringComparison.Ordinal))
        .Select(x => ($"{x.Id}/{x.d.Id}={x.d.State}", x.d.Path)).Order();

object? Do(string op, JsonNode? sent)
{
    T Of<T>() => sent.Deserialize<T>(Protocol.Json)!;
    switch (op)
    {
        case Ops.Hello: return new HelloResult(Protocol.Version, Environment.ProcessId, "stand-in");
        // A rate no project is rendered at: the app does not keep it in its settings.
        case Ops.LiveOpen: return new LiveOpenResult(8000, 0, "stand-in");
        case Ops.LiveLoad:
            held = ArrangementDelta.Resolve(held, revision, Of<LiveArrangement>());
            var holds = Holds().ToList();
            Log($"load {string.Join(' ', holds.Select(h => h.Text))}|{(held.Song is null ? "no song" : "song")}", holds.Select(h => h.Path).FirstOrDefault());
            return new LiveLoadResult(++revision);
        case Ops.LiveAt: Log($"at {Of<LivePlayArgs>().From}"); return null;
        case Ops.LivePlay: playing = true; Log("play"); return null;
        case Ops.LiveStop: playing = false; Log("stop"); return null;
        case Ops.LiveRelease: Log("release"); return null;
        case Ops.LiveState: return new LiveState(true, playing, 0, 0, 0, 8000, 0, 0, "stand-in", null, false, []);
        case Ops.OpenEditor:
            var open = Of<OpenEditorArgs>();
            editors[open.Key] = open.State;
            return new EditorInfo(open.Key, 100, 100, false);
        // A knob was turned in the window since it opened.
        case Ops.EditorState: return new StateBlob(0, editors[Of<EditorKey>().Key] = "VFVSTkVE");
        case Ops.RenderNote:
            var note = Of<RenderNoteArgs>();
            Log($"render with {Holds().Count()} loaded", note.Instrument.Path);
            if (note.Note == 1) throw new InvalidOperationException("the plug-in did not play");
            if (note.Note == 2) Environment.Exit(1);
            if (note.Note == 3) Thread.Sleep(1000);
            using (var wav = new BinaryWriter(File.Create(note.Output)))
            {
                const int frames = 441;
                wav.Write("RIFF"u8); wav.Write(36 + frames * 4); wav.Write("WAVEfmt "u8); wav.Write(16);
                wav.Write((short)1); wav.Write((short)2); wav.Write(44100); wav.Write(44100 * 4); wav.Write((short)4); wav.Write((short)16);
                wav.Write("data"u8); wav.Write(frames * 4);
                for (int i = 0; i < frames * 2; i++) wav.Write((short)(note.Note * 100 + i));
            }
            return new RenderResult(441, 44100, 2, 0, 0, false, -6, 1);
        default: return null;
    }
}

while (reader.ReadLine() is { } line)
{
    var message = JsonNode.Parse(line)!;
    int id = (int)message["id"]!;
    string op = (string)message["op"]!;
    if (op == Ops.Quit) return;
    string answer;
    try { answer = Protocol.Answer(id, Do(op, message["args"])); }
    catch (Exception e) { answer = JsonSerializer.Serialize(new { id, ok = false, error = e.Message }); }
    writer.WriteLine(answer);
}
