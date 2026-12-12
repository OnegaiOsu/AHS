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
        string? pipe = Arg(args, "--pipe");
        if (pipe is null) { Console.Error.WriteLine("Usage: HSAssist.PluginHost --pipe NAME [--parent PID]"); return 2; }
        ApplicationConfiguration.Initialize();

        using var ui = new Control();
        ui.CreateControl();                 // a window handle, so work can be posted to this thread
        var plugins = new Plugins(ui);

        if (int.TryParse(Arg(args, "--parent"), out int parent))
            _ = Task.Run(async () =>
            {
                try { await Process.GetProcessById(parent).WaitForExitAsync(); }
                catch (ArgumentException) { /* already gone */ }
                Environment.Exit(0);
            });

        var reader = new Thread(() => Serve(pipe, ui, plugins)) { IsBackground = true, Name = "pipe" };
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

    private static void Serve(string name, Control ui, Plugins plugins)
    {
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut);
        pipe.Connect(10_000);
        var utf8 = new UTF8Encoding(false);
        using var reader = new StreamReader(pipe, utf8);
        using var writer = new StreamWriter(pipe, utf8) { NewLine = "\n", AutoFlush = true };
        while (reader.ReadLine() is { } line)
        {
            int id = 0;
            string answer;
            try
            {
                var request = JsonNode.Parse(line)!.AsObject();
                id = (int?)request["id"] ?? 0;
                string op = (string?)request["op"] ?? "";
                if (op == Ops.Quit) { writer.WriteLine(Protocol.Answer(id, null)); break; }
                var args = request["args"];
                object? result = ui.Invoke(() => plugins.Handle(op, args));
                answer = Protocol.Answer(id, result);
            }
            catch (Exception e)
            {
                var inner = e is System.Reflection.TargetInvocationException { InnerException: { } i } ? i : e;
                answer = Protocol.Failure(id, inner.Message);
            }
            writer.WriteLine(answer);
        }
        ui.BeginInvoke(Application.Exit);
    }
}
