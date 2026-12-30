using System.Diagnostics;

namespace HSAssist.Server.Playback;

/// <summary>
/// A render in the plug-in host that a cancel stops whenever it comes. A cancel sent once, to whatever renders at that
/// moment, was lost while the host was still starting or the render still waiting there; here the render has a name, and
/// the host is told until it has heard it or the render is over. A plug-in that hangs hears nothing: its process is ended.
/// </summary>
internal static class StoppableRender
{
    /// <summary>Runs the render and waits until the host is done with it, stopped or not (it writes a file until then).</summary>
    /// <param name="render">Asks the host for the render, under the name given.</param>
    /// <param name="stop">Tells the host to stop the render of that name; false: it could not be told now.</param>
    /// <param name="end">Ends the host when it has not come back from the render of that name <paramref name="patience"/> after the cancel; false: it has not begun it, and will not.</param>
    /// <param name="cancel">Stops it: this then throws <see cref="OperationCanceledException"/>, whatever the host answered.</param>
    public static T Run<T>(Func<string, Task<T>> render, Func<string, bool> stop, Func<string, bool> end, TimeSpan patience, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        string name = Guid.NewGuid().ToString("N");
        var running = render(name);
        try { Task.WaitAny([running], cancel); }
        catch (OperationCanceledException)
        {
            var clock = Stopwatch.StartNew();
            bool told = false;
            while (!running.IsCompleted && clock.Elapsed < patience)
            {
                told = told || stop(name);
                Task.WaitAny([running], 50);
            }
            if (!running.IsCompleted && !end(name))
            {
                _ = running.ContinueWith(t => t.Exception, TaskScheduler.Default);
                throw;
            }
        }
        T result;
        try { result = running.GetAwaiter().GetResult(); }
        catch (Exception e) when (cancel.IsCancellationRequested && e is not OutOfMemoryException) { throw new OperationCanceledException(e.Message, e, cancel); }
        cancel.ThrowIfCancellationRequested();
        return result;
    }
}
