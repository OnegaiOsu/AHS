using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using AHS.Plugins;
using NAudio.Vst3;

namespace AHS.PluginHost.Tests;

/// <summary>
/// The plug-in host as it runs, but in the test's process: its thread with the message loop and the requests on it, on a desktop of its
/// own, so nobody sees the windows. Every plug-in is the stand-in (<see cref="StandIn"/>).
/// </summary>
internal sealed class Rig : IDisposable
{
    private readonly IDisposable _standIn = StandIn.Install();
    private readonly string _folder = Directory.CreateTempSubdirectory("ahs-rig-").FullName;
    private readonly Thread _ui;
    private readonly TaskCompletionSource _runs = new();
    private Exception? _failed;

    public HostThread Thread { get; private set; } = null!;
    public Plugins Plugins { get; private set; } = null!;
    /// <summary>What the app was told by itself.</summary>
    public ConcurrentQueue<JsonObject> Events { get; } = new();

    public Rig()
    {
        _ui = new Thread(() =>
        {
            try
            {
                nint desktop = CreateDesktop($"ahs-tests-{Environment.ProcessId}", 0, 0, 0, 0x10000000, 0);
                if (desktop == 0 || !SetThreadDesktop(desktop)) throw new InvalidOperationException($"No desktop of its own: {Marshal.GetLastPInvokeError()}");
                ImmDisableIME(0);           // or each window of a second thread waits 2 s for the text service, which is not on this desktop
                using var thread = Thread = new HostThread();
                thread.Follow();
                Plugins = new Plugins(thread) { Send = line => Events.Enqueue(JsonNode.Parse(line)!.AsObject()) };
                _runs.SetResult();
                Application.Run();
                Vst3Module.ExitAll();
            }
            catch (Exception e) { _failed = e; _runs.TrySetException(e); }
        }) { IsBackground = true, Name = "host" };      // not an STA thread as in the host: that has a window before it begins, and cannot go to another desktop
        _ui.Start();
        _runs.Task.GetAwaiter().GetResult();
    }

    /// <summary>A plug-in's file.</summary>
    public string File(string name)
    {
        string file = Path.Combine(_folder, $"{name}.vst3");
        if (!System.IO.File.Exists(file)) System.IO.File.WriteAllBytes(file, []);
        return file;
    }

    /// <summary>What a request has with it, as it comes in.</summary>
    public static JsonText Sent(object? args) => new(JsonSerializer.SerializeToUtf8Bytes(args, Protocol.Json));

    /// <summary>A request of the app's, as it comes in.</summary>
    public Task<JsonNode?> Ask(string op, object? args = null)
    {
        var sent = Sent(args);
        var answer = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Thread.Post(() =>
        {
            try { answer.SetResult(JsonSerializer.SerializeToNode(Plugins.Handle(op, sent), Protocol.Json)); }
            catch (Exception e) { answer.SetException(e); }
        }, Plugins.With(op));
        return answer.Task;
    }

    public JsonNode? Get(string op, object? args = null) => Done(Ask(op, args), op);

    /// <summary>The answer, which has to come soon.</summary>
    public static JsonNode? Done(Task<JsonNode?> answer, string what)
    {
        Until(() => answer.IsCompleted, what);
        return answer.GetAwaiter().GetResult();
    }

    /// <summary>Playback without a device, with these plug-ins on one lane.</summary>
    public Task<JsonNode?> Load(params LiveDevice[] devices) =>
        Ask(Ops.LiveLoad, new LiveArrangement(null, [], [new LiveLane("lane", [.. devices])], [], [], 4, 10));

    public LiveDevice Device(string id, string state = "") => new(id, File(id), StandIn.ClassId, state, false);

    public Task<JsonNode?> Open(string device, string state = "", bool live = true) =>
        Ask(Ops.OpenEditor, new OpenEditorArgs($"key/{device}", File(device), StandIn.ClassId, state, device, 0, live ? "lane" : null, live ? device : null));

    public static void Until(Func<bool> so, string what, double seconds = 10)
    {
        var waited = Stopwatch.StartNew();
        while (!so())
        {
            if (waited.Elapsed.TotalSeconds > seconds) Assert.Fail($"Not within {seconds} s: {what}. So far: {string.Join("; ", StandIn.Log)}");
            System.Threading.Thread.Sleep(5);
        }
    }

    public int Told(string name) => Events.Count(e => (string?)e["event"] == name);

    /// <summary>A message for a window, as Windows puts it in the queue.</summary>
    public static void Message(nint window, int message, nint w = 0, nint l = 0) => Assert.True(PostMessage(window, message, w, l));

    /// <summary>The X of the window a plug-in's own is in.</summary>
    public static void PressX(StandInComponent plugin) => Message(plugin.Holder, 0x0112, 0xF060);       // WM_SYSCOMMAND, SC_CLOSE

    /// <summary>The end, as the host's program does it.</summary>
    public void End()
    {
        Thread.Post(() => Thread.WhenFree(() =>
        {
            Plugins.Dispose();
            Application.ExitThread();
        }));
        Assert.True(_ui.Join(10_000), "the host does not end");
        if (_failed is { } failed) ExceptionDispatchInfo.Throw(failed);
    }

    public void Dispose()
    {
        try { if (_ui.IsAlive) End(); }
        finally
        {
            _standIn.Dispose();
            Directory.Delete(_folder, recursive: true);
        }
    }

    [DllImport("user32.dll", EntryPoint = "CreateDesktopW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateDesktop(string name, nint device, nint mode, uint flags, uint access, nint security);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(nint desktop);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(nint window, int message, nint w, nint l);
    [DllImport("imm32.dll")]
    private static extern bool ImmDisableIME(uint thread);
}
