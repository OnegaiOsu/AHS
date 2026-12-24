using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HSAssist.Plugins;

/// <summary>The host process stopped (crashed, was killed, or hung past the time limit).</summary>
public sealed class PluginHostCrashedException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The host answered with an error (the plug-in refused, or the request was wrong).</summary>
public sealed class PluginHostException(string message) : Exception(message);

/// <summary>
/// Runs HSAssist.PluginHost in its own process and talks to it over a named pipe. Requests are
/// written one at a time; a reader task matches answers to them by id and passes the host's own
/// messages (an editor window closed, with the plug-in's state) to <see cref="HostEvent"/>.
/// A plug-in that crashes takes only the host down: the calls waiting then throw
/// <see cref="PluginHostCrashedException"/>, and the next call starts a fresh host. Instances
/// loaded before a crash are gone; <see cref="Generation"/> counts the hosts started.
/// </summary>
public sealed class PluginHostClient(string hostExe) : IDisposable
{
    private readonly SemaphoreSlim _start = new(1, 1);
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonNode?>> _pending = new();
    private Process? _process;
    private NamedPipeServerStream? _pipe;
    private StreamWriter? _writer;
    private int _nextId;
    private volatile bool _connected;
    // The host answered Hello with our protocol: only then may requests other than Hello go to it.
    private volatile bool _ready;
    private readonly object _errorsGate = new();

    public string HostExe { get; } = hostExe;
    /// <summary>How many hosts have been started (a new one after each crash).</summary>
    public int Generation { get; private set; }
    public bool Running => _connected && _ready && _process is { HasExited: false };
    /// <summary>The memory the host has now, its plug-ins' included (0: it does not run).</summary>
    public long MemoryBytes
    {
        get
        {
            try { if (Running && _process is { } p) { p.Refresh(); return p.PrivateMemorySize64; } }
            catch (InvalidOperationException) { /* it went */ }
            return 0;
        }
    }
    /// <summary>The most memory the host had since it started (0: it does not run).</summary>
    public long PeakMemoryBytes
    {
        get
        {
            try { if (Running && _process is { } p) { p.Refresh(); return p.PeakPagedMemorySize64; } }
            catch (InvalidOperationException) { /* it went */ }
            return 0;
        }
    }
    /// <summary>The host's stderr from its last run, for a crash report.</summary>
    public string LastErrors { get { lock (_errorsGate) return _lastErrors; } private set { lock (_errorsGate) _lastErrors = value; } }
    private string _lastErrors = "";
    /// <summary>A message the host sent by itself: its "event" name and the rest of it.</summary>
    public event Action<string, JsonObject>? HostEvent;
    /// <summary>The host stopped (its open editors are gone).</summary>
    public event Action? HostStopped;

    /// <summary>Finds the host next to this app: a pluginhost folder (copied by the server's build), or beside it.</summary>
    public static string? FindHost(string baseDirectory)
    {
        foreach (var candidate in new[] { Path.Combine(baseDirectory, "pluginhost", "HSAssist.PluginHost.exe"), Path.Combine(baseDirectory, "HSAssist.PluginHost.exe") })
            if (File.Exists(candidate)) return candidate;
        return null;
    }

    /// <summary>Sends one request and waits for its answer, starting the host first if needed.</summary>
    /// <remarks>Never resumes on the caller's context: the engine waits on these calls from the app's UI thread.</remarks>
    public Task<JsonNode?> CallAsync(string op, object? args, TimeSpan timeout, CancellationToken cancel = default) =>
        CallAsync(op, args, timeout, cancel, stopWhenLate: true, autoStart: true);

    /// <summary>
    /// How long a request may wait while the host shows it is alive (it answers the state on its pipe
    /// thread at once): a long render or load holds the host's UI thread, and the requests queued
    /// behind it are late, not lost.
    /// </summary>
    public static TimeSpan BusyLimit { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Why the host was last stopped by the app (a request that went unanswered), for the error a caller sees.</summary>
    public string? LastStop { get; private set; }

    /// <param name="autoStart">False: only the host running now (the liveness probe, Hello); never starts another.</param>
    private async Task<JsonNode?> CallAsync(string op, object? args, TimeSpan timeout, CancellationToken cancel, bool stopWhenLate, bool autoStart)
    {
        if (autoStart) await EnsureStartedAsync(cancel).ConfigureAwait(false);
        int generation = Generation;
        int id = Interlocked.Increment(ref _nextId);
        var answer = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = answer;
        _waitingOps[id] = (op, DateTime.UtcNow);
        try
        {
            await _write.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                // The host may have been stopped meanwhile (Kill clears the writer under this same gate).
                var writer = _writer;
                if (writer is null || !_connected || Generation != generation) throw Crashed(op, null);
                await writer.WriteLineAsync(Protocol.Request(id, op, args).AsMemory(), cancel).ConfigureAwait(false);
                await writer.FlushAsync(cancel).ConfigureAwait(false);
            }
            catch (IOException e) { throw Crashed(op, e); }
            catch (ObjectDisposedException e) { throw Crashed(op, e); }
            catch (InvalidOperationException e) { throw Crashed(op, e); }
            finally { _write.Release(); }
            var started = DateTime.UtcNow;
            while (true)
            {
                try { return await answer.Task.WaitAsync(timeout, cancel).ConfigureAwait(false); }
                catch (TimeoutException)
                {
                    if (!stopWhenLate) throw;
                    // Busy, not stuck: the host still answers at once on its pipe thread. Wait on.
                    if (DateTime.UtcNow - started < BusyLimit && op != Ops.LiveState && await AliveAsync(generation).ConfigureAwait(false)) continue;
                    LastStop = $"{op} went unanswered for {(DateTime.UtcNow - started).TotalSeconds:0} s";
                    Kill();
                    throw new PluginHostCrashedException($"The plug-in host did not answer {op} within {(DateTime.UtcNow - started).TotalSeconds:0} s, so it was stopped.");
                }
            }
        }
        finally
        {
            _pending.TryRemove(id, out _);
            _waitingOps.TryRemove(id, out _);
        }
    }

    public async Task<T> CallAsync<T>(string op, object? args, TimeSpan timeout, CancellationToken cancel = default)
    {
        var node = await CallAsync(op, args, timeout, cancel).ConfigureAwait(false);
        return node.Deserialize<T>(Protocol.Json) ?? throw new PluginHostException($"The plug-in host's answer to {op} was empty.");
    }

    private PluginHostCrashedException Crashed(string op, Exception? inner) =>
        new($"The plug-in host stopped during {op}.{ExitInfo()}{(LastStop is { } why ? $" (stopped by the app: {why})" : "")}", inner);

    /// <summary>
    /// Whether the host that got a request (its <paramref name="generation"/>) still answers. Never starts a new
    /// host: one started here would not know the request, and its caller would wait out the busy limit for nothing.
    /// </summary>
    private async Task<bool> AliveAsync(int generation)
    {
        if (!Running || Generation != generation) return false;
        try
        {
            await CallAsync(Ops.LiveState, null, TimeSpan.FromSeconds(3), CancellationToken.None, stopWhenLate: false, autoStart: false).ConfigureAwait(false);
            return Running && Generation == generation;
        }
        catch (Exception e) when (e is TimeoutException or PluginHostException or PluginHostCrashedException) { return false; }
    }

    private async Task EnsureStartedAsync(CancellationToken cancel)
    {
        if (Running) return;
        await _start.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            if (Running) return;
            Kill();
            if (!File.Exists(HostExe)) throw new FileNotFoundException("The plug-in host is missing; build src\\HSAssist.Server again.", HostExe);
            string name = $"hsassist-plugins-{Environment.ProcessId}-{Guid.NewGuid():N}";
            var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var errors = new StringBuilder();
            var process = Process.Start(new ProcessStartInfo(HostExe, $"--pipe {name} --parent {Environment.ProcessId}")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,         // plug-ins log to stdout; kept out of the app's console
                WorkingDirectory = Path.GetDirectoryName(HostExe)!,
            }) ?? throw new PluginHostCrashedException("The plug-in host did not start.");
            LastErrors = "";
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (errors) { if (errors.Length < 8000) errors.AppendLine(e.Data); LastErrors = errors.ToString(); } };
            process.BeginErrorReadLine();
            process.OutputDataReceived += (_, _) => { };
            process.BeginOutputReadLine();
            _process = process;
            _pipe = pipe;
            Generation++;
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            {
                limit.CancelAfter(TimeSpan.FromSeconds(15));
                try { await pipe.WaitForConnectionAsync(limit.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
                {
                    Kill();
                    throw new PluginHostCrashedException("The plug-in host did not connect within 15 s.");
                }
            }
            var utf8 = new UTF8Encoding(false);
            _writer = new StreamWriter(pipe, utf8, 1 << 16, leaveOpen: true) { NewLine = "\n" };
            var reader = new StreamReader(pipe, utf8, false, 1 << 16, leaveOpen: true);
            _connected = true;
            _ = Task.Run(() => ReadLoop(reader, process));
            // Both sides must speak the same protocol, before any other caller's request goes out (they wait on _start).
            var node = await CallAsync(Ops.Hello, null, TimeSpan.FromSeconds(15), cancel, stopWhenLate: false, autoStart: false).ConfigureAwait(false);
            var hello = node.Deserialize<HelloResult>(Protocol.Json) ?? throw new PluginHostCrashedException("The plug-in host's answer to hello was empty.");
            if (hello.Version != Protocol.Version)
            {
                Kill();
                throw new PluginHostCrashedException($"The plug-in host speaks protocol {hello.Version}, the app {Protocol.Version}; build them together.");
            }
            _ready = true;
        }
        catch (TimeoutException)
        {
            Kill();
            throw new PluginHostCrashedException("The plug-in host did not answer hello within 15 s.");
        }
        finally
        {
            _start.Release();
        }
    }

    private async Task ReadLoop(StreamReader reader, Process process)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                // A line that is not a message object (garbage a plug-in printed, "null") is skipped, never the end of the reader.
                JsonObject? message;
                try { message = JsonNode.Parse(line) as JsonObject; }
                catch (JsonException) { continue; }
                if (message is null) continue;
                if (message["event"] is { } name)
                {
                    try { HostEvent?.Invoke(name.GetValueKind() == JsonValueKind.String ? (string?)name ?? "" : "", message); }
                    catch (Exception e) { lock (_errorsGate) _lastErrors += $"\nEvent handler failed: {e.Message}"; }
                    continue;
                }
                try
                {
                    int id = (int?)message["id"] ?? 0;
                    if (!_pending.TryGetValue(id, out var waiting)) continue;     // a call that timed out earlier
                    if ((bool?)message["ok"] == true) waiting.TrySetResult(message["result"]);
                    else waiting.TrySetException(new PluginHostException((string?)message["error"] ?? "The plug-in host failed."));
                }
                catch (Exception e) when (e is InvalidOperationException or FormatException) { /* a malformed answer: skipped */ }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { /* the host went */ }
        catch (Exception e) { lock (_errorsGate) _lastErrors += $"\nThe pipe reader failed: {e.Message}"; }
        finally
        {
            // Whatever ended the reader, the callers waiting on this host hear it (they would otherwise wait out the busy limit).
            if (ReferenceEquals(process, _process))
            {
                _connected = false;
                _ready = false;
                foreach (var waiting in _pending.Values) waiting.TrySetException(Crashed("a request", null));
                try { HostStopped?.Invoke(); } catch (Exception) { /* a handler's own failure */ }
            }
        }
    }

    private string ExitInfo()
    {
        try
        {
            if (_process is { } p && p.WaitForExit(500))
                return $" Exit code 0x{p.ExitCode:X8}{(p.ExitCode == unchecked((int)0xC0000005) ? " (access violation in the plug-in)" : "")}.";
        }
        catch (InvalidOperationException) { /* never started */ }
        return "";
    }

    /// <summary>Stops the host now (the app closing, when the host does not answer in time).</summary>
    public void Terminate() => Kill();

    /// <summary>The requests waiting for an answer now, and since when (a freeze report).</summary>
    public IReadOnlyList<(string Op, double Seconds)> Waiting =>
        _waitingOps.Select(kv => (kv.Value.Op, (DateTime.UtcNow - kv.Value.Since).TotalSeconds)).ToList();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, (string Op, DateTime Since)> _waitingOps = new();

    private void Kill()
    {
        _connected = false;
        _ready = false;
        // The writer goes under the write gate, so a request being written never sees it disposed under it (bounded:
        // a write stuck on a broken pipe does not keep the host from being stopped).
        bool gate = _write.Wait(TimeSpan.FromSeconds(2));
        try
        {
            try { _writer?.Dispose(); } catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { /* the pipe broke first: nothing left to flush */ }
            _writer = null;
        }
        finally { if (gate) _write.Release(); }
        try { _pipe?.Dispose(); } catch (IOException) { /* same */ }
        _pipe = null;
        try { if (_process is { HasExited: false }) { _process.Kill(); _process.WaitForExit(2000); } }
        catch (InvalidOperationException) { /* already gone */ }
    }

    public void Dispose()
    {
        try
        {
            if (Running && _write.Wait(500))
            {
                try
                {
                    if (_writer is { } writer) { writer.WriteLine(Protocol.Request(Interlocked.Increment(ref _nextId), Ops.Quit, null)); writer.Flush(); }
                }
                finally { _write.Release(); }
                _process?.WaitForExit(1500);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { /* it went already */ }
        finally
        {
            // Always: never leave a host process behind.
            Kill();
            _process?.Dispose();
        }
    }
}
