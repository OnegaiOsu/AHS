using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using HSAssist.Plugins;

namespace HSAssist.PluginHost;

/// <summary>
/// HSAssist.PluginHost --pipe NAME --parent PID. Connects to the app's pipe and answers its
/// requests one at a time. Plug-ins are created and called on this process's UI thread (STA, with
/// a message loop), as VST3 editors and controllers expect; the pipe is read on another thread.
/// The host quits when the app does.
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (Arg(args, "--probe") is not null) return Probe.Run(args);
        string? pipe = Arg(args, "--pipe");
        if (pipe is null) { Console.Error.WriteLine("Usage: HSAssist.PluginHost --pipe NAME [--parent PID]   or   --probe <vst3 path> [--class ID] [--matrix] [--editor] (see Probe.cs)"); return 2; }
        ApplicationConfiguration.Initialize();
        // An exception in a window event (a plug-in's editor) is reported to the app, never shown as
        // WinForms' own error dialog, which would sit in front of the plug-in window and block it.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Console.Error.WriteLine($"UI thread: {e.Exception}");

        using var ui = new Control();
        ui.CreateControl();                 // a window handle, so work can be posted to this thread
        var plugins = new Plugins(ui);
        var serve = new Serve(pipe, ui, plugins);
        plugins.Send = serve.Send;

        if (int.TryParse(Arg(args, "--parent"), out int parent))
            _ = Task.Run(async () =>
            {
                try { await Process.GetProcessById(parent).WaitForExitAsync(); }
                catch (ArgumentException) { /* already gone */ }
                Environment.Exit(0);
            });

        var reader = new Thread(serve.Run) { IsBackground = true, Name = "pipe" };
        reader.Start();
        Application.Run();
        plugins.Dispose();
        return 0;
    }

    private static string? Arg(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

}

/// <summary>
/// The pipe: requests in, answers and events out, one line each. The pipe is opened overlapped
/// (asynchronous): on a synchronous handle Windows runs one I/O at a time, so a write (a window's
/// closed event, from the UI thread) waited behind the reader's pending read until the app sent
/// its next request, freezing the plug-in window. Lines go out through a queue on their own
/// thread, so neither the UI thread nor the audio thread ever waits on the pipe.
/// </summary>
internal sealed class Serve(string name, Control ui, Plugins plugins)
{
    private readonly System.Collections.Concurrent.BlockingCollection<string> _out = new();

    /// <summary>Queues a line for the app; returns at once.</summary>
    public void Send(string line)
    {
        try { _out.Add(line); }
        catch (InvalidOperationException) { /* the pipe closed */ }
    }

    /// <summary>The host's end of the app's pipe, overlapped so a write never waits behind a pending read.</summary>
    internal static NamedPipeClientStream Connect(string pipeName, int timeoutMs = 10_000)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        pipe.Connect(timeoutMs);
        return pipe;
    }

    public void Run()
    {
        using var pipe = Connect(name);
        // Requests run on the UI thread in order, but the pipe is not held while they do: the reader
        // goes on reading, so the state and Stop (answered on this thread) never wait behind them.
        _post = work => ui.BeginInvoke(work);
        Run(pipe, request => plugins.Handle(request.Op, request.Args), plugins);
        ui.BeginInvoke(Application.Exit);
    }

    /// <summary>Serves one connected pipe: reads requests, runs each with <paramref name="handle"/>, writes answers and queued events.</summary>
    internal void Run(Stream pipe, Func<(string Op, JsonNode? Args), object?> handle, Plugins? fast = null)
    {
        _fast = fast;
        var utf8 = new UTF8Encoding(false);
        var writer = new StreamWriter(pipe, utf8) { NewLine = "\n", AutoFlush = true };
        var writing = new Thread(() =>
        {
            try { foreach (string line in _out.GetConsumingEnumerable()) writer.WriteLine(line); }
            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { /* the app went */ }
        }) { IsBackground = true, Name = "pipe writer" };
        writing.Start();
        using var reader = new StreamReader(pipe, utf8);
        try { Loop(reader, handle); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { /* the app went */ }
        _out.CompleteAdding();
        writing.Join(2000);
    }

    private Plugins? _fast;
    private Action<Action>? _post;

    /// <summary>
    /// Requests that only read the live engine's state, stop it, play it, set its mix or sound a sample or notes are answered here, on the pipe
    /// thread, at once: a plug-in window or a load busy on the UI thread can never hold up the
    /// position, the meters or Stop. Everything else runs on the UI thread in order, as before.
    /// </summary>
    private static bool Fast(string op) => op is Ops.LiveState or Ops.LiveStop or Ops.CancelRender or Ops.LivePlay or Ops.LiveMix or Ops.LivePreview or Ops.LiveNotes;

    private void Loop(StreamReader reader, Func<(string Op, JsonNode? Args), object?> handle)
    {
        while (reader.ReadLine() is { } line)
        {
            int id = 0;
            string answer;
            try
            {
                var request = JsonNode.Parse(line)!.AsObject();
                id = (int?)request["id"] ?? 0;
                string op = (string?)request["op"] ?? "";
                if (op == Ops.Quit) { Send(Protocol.Answer(id, null)); break; }
                if (_fast is not null && Fast(op)) answer = Protocol.Answer(id, _fast.HandleFast(op, request["args"]));
                else if (_post is { } post)
                {
                    int requestId = id;
                    var args = request["args"];
                    int stops = _fast?.Stops ?? 0;
                    post(() =>
                    {
                        string done;
                        // A Play that waited behind a busy plug-in while Stop came does not start.
                        if (op == Ops.LivePlay && _fast is not null && _fast.Stops != stops) { Send(Protocol.Answer(requestId, null)); return; }
                        try { done = Protocol.Answer(requestId, handle((op, args))); }
                        catch (Exception e)
                        {
                            var inner = e is System.Reflection.TargetInvocationException { InnerException: { } i } ? i : e;
                            done = Protocol.Failure(requestId, inner.Message);
                        }
                        Send(done);
                    });
                    continue;
                }
                else answer = Protocol.Answer(id, handle((op, request["args"])));
            }
            catch (Exception e)
            {
                var inner = e is System.Reflection.TargetInvocationException { InnerException: { } i } ? i : e;
                answer = Protocol.Failure(id, inner.Message);
            }
            Send(answer);
        }
    }
}
