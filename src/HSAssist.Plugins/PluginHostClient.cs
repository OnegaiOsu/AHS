using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HSAssist.Plugins;

/// <summary>The host process stopped (crashed, was killed, or hung past the time limit).</summary>
public sealed class PluginHostCrashedException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>The user did not wait for a plug-in any longer: the message says which one, and needs nothing before it.</summary>
    public bool ByUser { get; init; }
}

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
/// <param name="records">A folder where the host keeps its record while it runs (<see cref="HostRecord"/>), so a crash can name the plug-in; null: without one.</param>
public sealed class PluginHostClient(string hostExe, string? records = null) : IDisposable
{
    /// <summary>One host process, from its start to its end.</summary>
    private sealed class Run(Process process, string? record)
    {
        private const int First = 8000, Last = 24000;
        private readonly StringBuilder _first = new(), _last = new();
        private int _stopped;

        public Process Process => process;
        public int Id { get; } = process.Id;
        public string? Record => record;
        /// <summary>The most memory it may have (null: there is no limit).</summary>
        public MemoryLimit? Memory { get; } = MemoryLimit.On(process);
        /// <summary>The app ends it because it did not answer: what, and for how long.</summary>
        public volatile string? NoAnswer;
        /// <summary>The app ends it because one of its plug-ins hangs.</summary>
        public volatile PluginStuck? Stuck;
        /// <summary>The user did not wait for a plug-in any longer: which, and after how long, as a sentence.</summary>
        public volatile string? StoppedByUser;
        /// <summary>The app ends it because it needs no host any more.</summary>
        public volatile bool Ending;
        /// <summary>It is crashing: Windows keeps the process for some seconds to look at it, and it answers nothing meanwhile.</summary>
        public volatile bool Crashing;
        /// <summary>True for the first who sees that it is gone.</summary>
        public bool Stopped() => Interlocked.Exchange(ref _stopped, 1) == 0;

        public void Wrote(string line)
        {
            if (HostCrash.IsEnd(line)) Crashing = true;
            lock (_first)
            {
                if (_first.Length < First) { _first.AppendLine(line); return; }
                _last.AppendLine(line);
                if (_last.Length > Last * 2) _last.Remove(0, _last.Length - Last);
            }
        }

        /// <summary>What it wrote to stderr: the beginning, and the end (where a crash is).</summary>
        public string Errors { get { lock (_first) return _last.Length == 0 ? _first.ToString() : $"{_first}…{Environment.NewLine}{_last}"; } }
    }

    private readonly SemaphoreSlim _start = new(1, 1);
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonNode?>> _pending = new();
    private volatile Run? _run;
    private Process? _process => _run?.Process;
    private NamedPipeServerStream? _pipe;
    private StreamWriter? _writer;
    private int _nextId;
    private volatile bool _connected;
    // The host answered Hello with our protocol: only then may requests other than Hello go to it.
    private volatile bool _ready;
    // From now on no host is started: an export or a check may still be at it for a moment as the app closes.
    private volatile bool _disposed;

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
    /// <summary>A message the host sent by itself: its "event" name and the rest of it.</summary>
    public event Action<string, JsonObject>? HostEvent;
    /// <summary>The host stopped (its open editors are gone).</summary>
    public event Action? HostStopped;
    /// <summary>It went down by itself, or was ended because it did not answer: what is known of it, some moments after <see cref="HostStopped"/>.</summary>
    public event Action<HostCrash>? HostCrashed;

    /// <summary>Finds the host next to this app: a pluginhost folder (copied by the server's build), or beside it.</summary>
    public static string? FindHost(string baseDirectory)
    {
        foreach (var candidate in new[] { Path.Combine(baseDirectory, "pluginhost", "HSAssist.PluginHost.exe"), Path.Combine(baseDirectory, "HSAssist.PluginHost.exe") })
            if (File.Exists(candidate)) return candidate;
        return null;
    }

    /// <summary>
    /// Sends one request and waits for its answer, starting the host first if needed. <paramref name="cancel"/> ends the wait, but not that for
    /// a render with a name once the host has the request: it writes a file until it is through with it, and is told to stop by that name.
    /// </summary>
    /// <remarks>Never resumes on the caller's context: the engine waits on these calls from the app's UI thread.</remarks>
    public Task<JsonNode?> CallAsync(string op, object? args, TimeSpan timeout, CancellationToken cancel = default) =>
        CallAsync(op, args, timeout, cancel, stopWhenLate: true, autoStart: true);

    /// <summary>
    /// How long a request may wait while the host shows it is alive (it answers the state on its pipe
    /// thread at once): a long render or load holds the host's UI thread, and the requests queued
    /// behind it are late, not lost.
    /// </summary>
    public static TimeSpan BusyLimit { get; set; } = TimeSpan.FromMinutes(15);

    /// <param name="autoStart">False: only the host running now (the liveness probe, Hello); never starts another.</param>
    private async Task<JsonNode?> CallAsync(string op, object? args, TimeSpan timeout, CancellationToken cancel, bool stopWhenLate, bool autoStart)
    {
        if (autoStart) await EnsureStartedAsync(cancel).ConfigureAwait(false);
        int generation = Generation;
        int id = Interlocked.Increment(ref _nextId);
        var answer = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = answer;
        _waitingOps[id] = (op, DateTime.UtcNow, (args as INamedRender)?.Name);
        try
        {
            await _write.WaitAsync(cancel).ConfigureAwait(false);
            // From here on the request goes out whole: the rest of half a line would be the beginning of the next one.
            try
            {
                // The host may have been stopped meanwhile (Kill clears the writer under this same gate).
                var writer = _writer;
                if (writer is null || !_connected || Generation != generation) throw Crashed(op, null);
                await writer.WriteLineAsync(Protocol.Request(id, op, args)).ConfigureAwait(false);
                await writer.FlushAsync().ConfigureAwait(false);
            }
            catch (IOException e) { throw Crashed(op, e); }
            catch (ObjectDisposedException e) { throw Crashed(op, e); }
            catch (InvalidOperationException e) { throw Crashed(op, e); }
            finally { _write.Release(); }
            if (args is INamedRender { Name: not null }) cancel = CancellationToken.None;
            var started = DateTime.UtcNow;
            while (true)
            {
                try { return await answer.Task.WaitAsync(timeout, cancel).ConfigureAwait(false); }
                catch (TimeoutException)
                {
                    if (!stopWhenLate) throw;
                    // Busy, not stuck: the host still answers at once on its pipe thread. Wait on. A plug-in that is being loaded has all the
                    // time it needs: the user is told how long it takes by now, and may stop it (Stop).
                    if ((DateTime.UtcNow - started < BusyLimit || Loading) && op != Ops.LiveState && await AliveAsync(generation).ConfigureAwait(false)) continue;
                    if (_run is { Crashing: false } late && Generation == generation) late.NoAnswer = $"{op} went unanswered for {(DateTime.UtcNow - started).TotalSeconds:0} s";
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

    private PluginHostCrashedException Crashed(string op, Exception? inner) => _run?.StoppedByUser is { } stopped ? new(stopped, inner) { ByUser = true } :
        new($"The plug-in host stopped during {op}.{ExitInfo()}{(_run?.NoAnswer is { } why ? $" (stopped by the app: {why})" : "")}", inner);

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
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _start.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            if (Running) return;
            ObjectDisposedException.ThrowIf(_disposed, this);
            Kill();
            // It is gone before its reader saw it: said here, so nobody takes the next host's windows for lost.
            if (_run is { } before) Gone(before);
            if (!File.Exists(HostExe)) throw new FileNotFoundException("The plug-in host is missing; build src\\HSAssist.Server again.", HostExe);
            string name = $"{Named}{Environment.ProcessId}-{Guid.NewGuid():N}";
            var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var start = new ProcessStartInfo(HostExe)
            {
                ArgumentList = { "--pipe", name, "--parent", $"{Environment.ProcessId}", "--states", StateStore.Folder, "--plugins", PluginList.Installed.File },
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,         // plug-ins log to stdout; kept out of the app's console
                WorkingDirectory = Path.GetDirectoryName(HostExe)!,
            };
            string? record = null;
            if (records is not null)
            {
                Directory.CreateDirectory(records);
                Tidy();
                start.ArgumentList.Add("--record");
                start.ArgumentList.Add(record = Path.Combine(records, $"{name}{HostRecord.Extension}"));
            }
            var process = Process.Start(start) ?? throw new PluginHostCrashedException("The plug-in host did not start.");
            var run = new Run(process, record);
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) run.Wrote(e.Data); };
            process.BeginErrorReadLine();
            process.OutputDataReceived += (_, _) => { };
            process.BeginOutputReadLine();
            _run = run;
            _pipe = pipe;
            Generation++;
            if (_disposed) { Kill(); throw new ObjectDisposedException(nameof(PluginHostClient)); }      // closed just before it was there to be ended
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            {
                limit.CancelAfter(TimeSpan.FromSeconds(15));
                try { await pipe.WaitForConnectionAsync(limit.Token).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    bool given = cancel.IsCancellationRequested;
                    if (!given) run.NoAnswer = "it did not connect within 15 s";
                    Kill();
                    Gone(run);
                    if (given) throw;
                    throw new PluginHostCrashedException("The plug-in host did not connect within 15 s.");
                }
            }
            var utf8 = new UTF8Encoding(false);
            _writer = new StreamWriter(pipe, utf8, 1 << 16, leaveOpen: true) { NewLine = "\n" };
            var reader = new StreamReader(pipe, utf8, false, 1 << 16, leaveOpen: true);
            _connected = true;
            _ = Task.Run(() => ReadLoop(reader, run));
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
            if (_run is { } silent) silent.NoAnswer = "it did not answer hello within 15 s";
            Kill();
            throw new PluginHostCrashedException("The plug-in host did not answer hello within 15 s.");
        }
        finally
        {
            _start.Release();
        }
    }

    private async Task ReadLoop(StreamReader reader, Run run)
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
                    try
                    {
                        string what = name.GetValueKind() == JsonValueKind.String ? (string?)name ?? "" : "";
                        if (what == Ops.Stuck) EndStuck(run, message.Deserialize<PluginStuck>(Protocol.Json)!);
                        else HostEvent?.Invoke(what, message);
                    }
                    catch (Exception e) { run.Wrote($"The app failed on {name}: {e.Message}"); }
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
        catch (Exception e) { run.Wrote($"The pipe reader failed: {e.Message}"); }
        finally
        {
            // Whatever ended the reader, the callers waiting on this host hear it (they would otherwise wait out the busy limit).
            if (ReferenceEquals(run, _run))
            {
                _connected = false;
                _ready = false;
                foreach (var waiting in _pending.Values) waiting.TrySetException(Crashed("a request", null));
            }
            Gone(run);
        }
    }

    /// <summary>What the host's windows' thread is in now (null: it is not known).</summary>
    private RecordedMark? Doing => _run?.Record is { } file ? HostRecord.Read(file)?.Ui : null;
    private bool Loading => Doing is { Plugin: not null, Step: var step } && PluginSlow.Loads(step);

    /// <summary>
    /// The user does not wait any longer for a plug-in: the host is ended, and what was in it comes back as after a crash. False: it is
    /// out of that step by now, and nothing was done.
    /// </summary>
    /// <param name="before">Called just before, when it is still in it.</param>
    public bool Stop(PluginSlow slow, Action? before = null)
    {
        if (_run is not { } run || !Running || Doing is not { Plugin: { } plugin } now
            || now.Step != slow.Step && !(PluginSlow.Loads(now.Step) && PluginSlow.Loads(slow.Step)) || (plugin.Name, plugin.Lane, plugin.Device) != (slow.Name, slow.Lane, slow.Device)) return false;
        before?.Invoke();
        run.Stuck = new(StuckIn.Window, slow.Seconds) { ByUser = true };
        run.StoppedByUser = slow.Stopped;
        run.NoAnswer = $"the user stopped {slow.Name} {PluginSlow.After(slow.Seconds, slow.Step)}";
        if (ReferenceEquals(run, _run)) Kill();
        return true;
    }

    /// <summary>
    /// The user cancelled a render, and the host, which was told, does not come back from it: a plug-in hangs in it, or takes long over
    /// something that cannot be stopped. The host is ended, and what else was in it comes back as after a crash. False: it is still at
    /// something asked for before, and nothing was done. It does not begin that render any more.
    /// </summary>
    /// <param name="name">What the render is called (<see cref="INamedRender"/>).</param>
    public bool EndRender(string name)
    {
        var asked = _waitingOps.ToList();
        if (_run is not { } run || !Running || asked.FirstOrDefault(w => w.Value.Render == name) is not { Key: > 0 } mine) return true;       // it is over
        if (asked.Any(w => w.Key < mine.Key && !Ops.AtOnce(w.Value.Op))) return false;
        int seconds = (int)(DateTime.UtcNow - mine.Value.Since).TotalSeconds;
        run.Stuck = new(StuckIn.Window, seconds) { ByUser = true, Cancelled = true };
        run.NoAnswer = $"the user cancelled {mine.Value.Op}, which had not ended after {seconds} s";
        if (ReferenceEquals(run, _run)) Kill();
        return true;
    }

    /// <summary>The host was ended because the user did not wait for one of its plug-ins, and none was started since.</summary>
    public bool EndedByUser => !Running && _run is { Stuck.ByUser: true };

    /// <summary>Nothing gets a plug-in out of a call it hangs in but the end of its process. What was in it comes back as after a crash.</summary>
    private void EndStuck(Run run, PluginStuck stuck)
    {
        run.Stuck = stuck;
        run.NoAnswer = $"{(stuck.In == StuckIn.Window ? "a plug-in had not come back from a call" : "a block of sound had not ended")} after {stuck.Seconds} s";
        _ = Task.Run(() => { if (ReferenceEquals(run, _run)) Kill(); });
    }

    /// <summary>A host is gone: said once, however many notice; when it was not to be, what is known of it follows.</summary>
    private void Gone(Run run)
    {
        if (!run.Stopped()) return;
        var at = DateTime.UtcNow;
        bool meant = run.Ending;
        try { HostStopped?.Invoke(); } catch (Exception) { /* a handler's own failure */ }
        _ = Task.Run(async () =>
        {
            try
            {
                int? code = await Exit(run).ConfigureAwait(false);
                if (!meant && HostCrashed is { } told && Examine(run, at, code) is { } crash) told(crash);
            }
            catch (Exception) { /* a handler's own failure */ }
            finally { Remove(run.Record); run.Memory?.Dispose(); }
        });
    }

    /// <summary>Waits until a host has ended and all it wrote has come (null: it is not known how it ended).</summary>
    private static async Task<int?> Exit(Run run)
    {
        try
        {
            // A program that a plug-in started may hold its end of the pipe open for longer.
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await run.Process.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { /* what there is */ }
            return run.Process.HasExited ? run.Process.ExitCode : null;
        }
        catch (InvalidOperationException) { return null; }       // let go of meanwhile
    }

    /// <summary>What a host that went down has left: its record, what it wrote at the end, and what Windows says about it. Null: it ended as it should.</summary>
    private static HostCrash? Examine(Run run, DateTime at, int? code)
    {
        var record = run.Record is { } file ? HostRecord.Read(file) : null;
        if (record is { Ended: true } && code is null or 0) return null;
        // Windows writes down the ones that crashed (their exit codes are negative), not one that was ended or ended itself.
        var windows = run.NoAnswer is null && code < 0 ? WindowsCrash.Of(run.Id, TimeSpan.FromSeconds(3)) : null;
        return new(at, code, run.NoAnswer, run.Errors, windows, record, run.Stuck) { MemoryLimit = run.Memory is { Reached: true } memory ? memory.Bytes : 0 };
    }

    /// <summary>The name of a host's pipe and record: which app it belongs to, and one of its own.</summary>
    private const string Named = "hsassist-plugins-";

    /// <summary>Clears away the records of hosts whose app went down before them (it would have read them).</summary>
    private void Tidy()
    {
        foreach (string old in Directory.EnumerateFiles(records!, $"{Named}*{HostRecord.Extension}"))
        {
            if (!int.TryParse(Path.GetFileName(old)[Named.Length..].Split('-')[0], out int app) || app == Environment.ProcessId) continue;
            try { using var alive = Process.GetProcessById(app); }
            catch (ArgumentException) { Remove(old); }
        }
    }

    private static void Remove(string? record)
    {
        try { if (record is not null) File.Delete(record); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* cleared away another time */ }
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
    private readonly ConcurrentDictionary<int, (string Op, DateTime Since, string? Render)> _waitingOps = new();

    private void Kill()
    {
        _connected = false;
        _ready = false;
        var run = _run;
        bool runs = false;
        try { runs = run is { Process.HasExited: false }; }
        catch (InvalidOperationException) { /* let go of already */ }
        // It would go on, and it answered: ended because it is not needed any more, which is no crash. Known before its pipe goes.
        if (runs && run is { NoAnswer: null, Crashing: false }) run.Ending = true;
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
        try { if (runs) { run!.Process.Kill(); run.Process.WaitForExit(2000); } }
        catch (InvalidOperationException) { /* already gone */ }
    }

    public void Dispose()
    {
        _disposed = true;
        End();
        Remove(_run?.Record);
        _process?.Dispose();
    }

    /// <summary>Ends the host: it closes what it has, and is stopped when that takes too long. The next request starts another, unless this is closed.</summary>
    public void End()
    {
        if (_run is { } run) run.Ending = true;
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
        finally { Kill(); }         // always: never leave a host process behind
    }
}
