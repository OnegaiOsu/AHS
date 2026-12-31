using System.IO.Pipes;
using System.Text;

namespace AHS.PluginHost.Tests;

/// <summary>
/// The host's pipe end. Regression: on a synchronous pipe a line sent from another thread (a plug-in
/// window's closed event, from the UI thread) waited behind the reader's pending read until the app's
/// next request, so the window froze on close and Windows ended the host. Alone: it measures time.
/// </summary>
[Collection("Alone")]
public sealed class PipeTests
{
    [Fact]
    public async Task A_line_sent_while_the_reader_waits_arrives_at_once()
    {
        string name = $"ahs-test-{Guid.NewGuid():N}";
        using var app = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var waiting = app.WaitForConnectionAsync();
        using var hostEnd = Serve.Connect(name, 5000);         // the host's own way of opening its end
        await waiting;

        var serve = new Serve(name, null!, null!);
        var running = new Thread(() => serve.Run(hostEnd, _ => null)) { IsBackground = true };
        running.Start();
        await Task.Delay(300);                     // the host's reader is now blocked waiting for a request

        var sent = System.Diagnostics.Stopwatch.StartNew();
        await Task.Run(() => serve.Send("{\"event\":\"editorClosed\",\"key\":\"k\"}"));   // as the UI thread would
        using var reader = new StreamReader(app, new UTF8Encoding(false), false, 1024, leaveOpen: true);
        var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("{\"event\":\"editorClosed\",\"key\":\"k\"}", line);
        Assert.True(sent.ElapsedMilliseconds < 1000, $"took {sent.ElapsedMilliseconds} ms");

        // A request still gets its answer.
        using var writer = new StreamWriter(app, new UTF8Encoding(false), 1024, leaveOpen: true) { NewLine = "\n", AutoFlush = true };
        await writer.WriteLineAsync("{\"id\":7,\"op\":\"hello\",\"args\":null}");
        var answer = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Contains("\"id\":7", answer);
        await writer.WriteLineAsync("{\"id\":8,\"op\":\"quit\",\"args\":null}");
        running.Join(3000);
    }
}
