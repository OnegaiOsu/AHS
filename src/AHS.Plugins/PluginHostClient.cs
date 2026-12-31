using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AHS.Plugins;

/// <summary>The host process stopped (crashed, was killed, or hung past the time limit).</summary>
public sealed class PluginHostCrashedException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>The user did not wait for a plug-in any longer: the message says which one, and needs nothing before it.</summary>
    public bool ByUser { get; init; }
}

/// <summary>The host answered with an error (the plug-in refused, or the request was wrong).</summary>
public sealed class PluginHostException(string message) : Exception(message);

/// <summary>
/// Runs AHS.PluginHost in its own process and talks to it over a named pipe. Requests are
/// written one at a time; a reader task matches answers to them by id and passes the host's own
/// messages (an editor window closed, with the plug-in's state) to <see cref="HostEvent"/>.
/// A plug-in that crashes takes only the host down: the calls waiting then throw
/// <see cref="PluginHostCrashedException"/>, and the next call starts a fresh host. Instances
/// loaded before a crash are gone; <see cref="Generation"/> counts the hosts started.
/// </summary>
/// <param name="records">A folder where the host keeps its record while it runs (<see cref="HostRecord"/>), so a crash can name the plug-in; null: without one.</param>
public sealed class PluginHostClient(string hostExe, string? records = null) : IDisposable
{
    /// <summary>One host process, from its start to its end, with its pipe and the requests it was sent: what is done about one host never reaches the next.</summary>
    internal sealed class Run(Process process, NamedPipeServerStream pipe, string? record, int generation)
    {
        private const int First = 8000, Last = 24000;
        private readonly StringBuilder _first = new(), _last = new();
        private int _stopped;
        private int? _code;
        private readonly object _gate = new();
        private int _users;
        private bool _examined, _letGo;

        public NamedPipeServerStream Pipe => pipe;
        public int Generation => generation;
        /// <summary>Requests are written under <see cref="Write"/>, and it goes under it.</summary>
        public StreamWriter? Writer;
        public SemaphoreSlim Write { get; } = new(1, 1);
        public ConcurrentDictionary<int, Asked> Asked { get; } = new();
        public volatile bool Connected;
        /// <summary>It answered Hello with our protocol: only then may requests other than Hello go to it.</summary>
        public volatile bool Ready;
        public bool Running => Connected && Ready && Alive;
        public bool Alive => With(p => !p.HasExited);
        /// <summary>The memory it has now, its plug-ins' included, and the most it had (0: it does not run).</summary>
        public long Bytes => With(p => { p.Refresh(); return p.PrivateMemorySize64; });
        public long PeakBytes => With(p => { p.Refresh(); return p.PeakPagedMemorySize64; });

        /// <summary>Asks the process something. It is not let go of meanwhile; when it was, or it never ran, there is no answer.</summary>
        private T? With<T>(Func<Process, T> ask)
        {
            lock (_gate)
            {
                if (_letGo) return default;
                _users++;
            }
            try { return ask(process); }
            catch (InvalidOperationException) { return default; }
            finally { lock (_gate) if (--_users == 0 && _letGo) process.Dispose(); }
        }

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
        /// <summary>How it ended (null: it has not within that time, or it is not known).</summary>
        public int? ExitCode(int wait)
        {
            if (_code is null && With(p => p.WaitForExit(wait) ? p.ExitCode : (int?)null) is { } code) _code = code;
            return _code;
        }

        /// <summary>Waits until it has ended and all it wrote has come.</summary>
        public Task Exit(CancellationToken cancel) => process.WaitForExitAsync(cancel);

        public void Kill() => With(p => { p.Kill(); return p.WaitForExit(2000); });

        /// <summary>Lets go of the process once it has ended and all about that is read.</summary>
        public void LetGo(bool examined = false)
        {
            bool ended = ExitCode(0) is not null;
            lock (_gate)
            {
                _examined |= examined;
                if (_letGo || !_examined || !ended) return;
                _letGo = true;
                if (_users == 0) process.Dispose();
            }
        }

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

    /// <summary>A request that waits for its answer.</summary>
    /// <param name="Render">What a render is called (<see cref="INamedRender"/>).</param>
    internal sealed record Asked(string Op, DateTime Since, string? Render, TaskCompletionSource<JsonNode?> Answer);

    private readonly SemaphoreSlim _start = new(1, 1);
    private volatile Run? _run;
    private int _nextId;
    // From now on no host is started: an export or a check may still be at it for a moment as the app closes.
    private volatile bool _disposed;

    public string HostExe { get; } = hostExe;
    /// <summary>How many hosts have been started (a new one after each crash).</summary>
    public int Generation => _run?.Generation ?? 0;
    public bool Running => _run is { Running: true };
    /// <summary>The memory the host has now, its plug-ins' included (0: it does not run).</summary>
    public long MemoryBytes => _run is { Running: true } run ? run.Bytes : 0;
    /// <summary>The most memory the host had since it started (0: it does not run).</summary>
    public long PeakMemoryBytes => _run is { Running: true } run ? run.PeakBytes : 0;
    /// <summary>A message the host sent by itself: its "event" name and the rest of it.</summary>
    public event Action<string, JsonObject>? HostEvent;
    /// <summary>The host stopped (its open editors are gone).</summary>
    public event Action? HostStopped;
    /// <summary>It went down by itself, or was ended because it did not answer: what is known of it, some moments after <see cref="HostStopped"/>.</summary>
    public event Action<HostCrash>? HostCrashed;

    /// <summary>Finds the host next to this app: a pluginhost folder (copied by the server's build), or beside it.</summary>
    public static string? FindHost(string baseDirectory)
    {
        foreach (var candidate in new[] { Path.Combine(baseDirectory, "pluginhost", "AHS.PluginHost.exe"), Path.Combine(baseDirectory, "AHS.PluginHost.exe") })
            if (File.Exists(candidate)) return candidate;
        return null;
    }

    /// <summary>
    /// Sends one request and waits for its answer, starting the host first if needed. <paramref name="cancel"/> ends the wait, but not that for
    /// a render with a name once the host has the request: it writes a file until it is through with it, and is told to stop by that name.
    /// </summary>
    /// <remarks>Never resumes on the caller's context: the engine waits on these calls from the app's UI thread.</remarks>
    public async Task<JsonNode?> CallAsync(string op, object? args, TimeSpan timeout, CancellationToken cancel = default) =>
        await AskAsync(await EnsureStartedAsync(cancel).ConfigureAwait(false), op, args, timeout, cancel).ConfigureAwait(false);

    /// <summary>
    /// How long a request may wait while the host shows it is alive (it answers the state on its pipe
    /// thread at once): a long render or load holds the host's UI thread, and the requests queued
    /// behind it are late, not lost.
    /// </summary>
    public static TimeSpan BusyLimit { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Sends a request to this host, and to no other: when it is gone, the request fails.</summary>
    /// <param name="stopWhenLate">False: a host that is late is left as it is (the liveness probe, Hello).</param>
    private async Task<JsonNode?> AskAsync(Run run, string op, object? args, TimeSpan timeout, CancellationToken cancel, bool stopWhenLate = true)
    {
        int id = Interlocked.Increment(ref _nextId);
        var answer = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        run.Asked[id] = new(op, DateTime.UtcNow, (args as INamedRender)?.Name, answer);
        try
        {
            await run.Write.WaitAsync(cancel).ConfigureAwait(false);
            // From here on the request goes out whole: the rest of half a line would be the beginning of the next one.
            try
            {
                // The host may have been stopped meanwhile (Kill clears the writer under this same gate).
                if (run is not { Connected: true, Writer: { } writer }) throw Crashed(run, null);
                await writer.WriteLineAsync(Protocol.Request(id, op, args)).ConfigureAwait(false);
                await writer.FlushAsync().ConfigureAwait(false);
            }
            catch (IOException e) { throw Crashed(run, e); }
            catch (ObjectDisposedException e) { throw Crashed(run, e); }
            catch (InvalidOperationException e) { throw Crashed(run, e); }
            finally { run.Write.Release(); }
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
                    if ((DateTime.UtcNow - started < BusyLimit || Loading(run)) && op != Ops.LiveState && await AliveAsync(run).ConfigureAwait(false)) continue;
                    if (!run.Crashing) run.NoAnswer = $"{op} went unanswered for {(DateTime.UtcNow - started).TotalSeconds:0} s";
                    Kill(run);
                    throw new PluginHostCrashedException($"A plug-in did not answer for {(DateTime.UtcNow - started).TotalSeconds:0} s and was stopped.");
                }
            }
        }
        finally { run.Asked.TryRemove(id, out _); }
    }

    public async Task<T> CallAsync<T>(string op, object? args, TimeSpan timeout, CancellationToken cancel = default) =>
        As<T>(await CallAsync(op, args, timeout, cancel).ConfigureAwait(false));

    private static T As<T>(JsonNode? answer) => answer.Deserialize<T>(Protocol.Json) ?? throw new PluginHostException("A plug-in gave no answer.");

    /// <summary>Loads a plug-in for a moment, to ask it something. It is unloaded as this is disposed.</summary>
    public async Task<Momentary> LoadAsync(LoadArgs args, TimeSpan timeout)
    {
        var run = await EnsureStartedAsync(CancellationToken.None).ConfigureAwait(false);
        return new(this, run, As<LoadResult>(await AskAsync(run, Ops.Load, args, timeout, CancellationToken.None).ConfigureAwait(false)));
    }

    /// <summary>A plug-in loaded for a moment. It is in one host: when that is gone, so is the plug-in, and no other host is started for it.</summary>
    public sealed class Momentary : IAsyncDisposable
    {
        private readonly PluginHostClient _client;
        private readonly Run _run;
        public LoadResult Plugin { get; }

        internal Momentary(PluginHostClient client, Run run, LoadResult plugin) => (_client, _run, Plugin) = (client, run, plugin);

        /// <summary>Its settings, as <see cref="StateBlob.State"/>.</summary>
        public async Task<string> StateAsync(TimeSpan timeout) =>
            As<StateBlob>(await _client.AskAsync(_run, Ops.GetState, new InstanceArgs(Plugin.Instance), timeout, CancellationToken.None).ConfigureAwait(false)).State;

        public async ValueTask DisposeAsync()
        {
            if (!_run.Running) return;
            try { await _client.AskAsync(_run, Ops.Unload, new InstanceArgs(Plugin.Instance), TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(false); }
            catch (Exception e) when (e is PluginHostException or PluginHostCrashedException) { /* what was asked of it counts, not that it did not go well */ }
        }
    }

    private static PluginHostCrashedException Crashed(Run run, Exception? inner) => run.StoppedByUser is { } stopped ? new(stopped, inner) { ByUser = true } :
        new($"The plug-ins stopped.{ExitInfo(run)}", inner);

    /// <summary>
    /// Whether the host that got a request still answers. Never asks another: that would not know the request, and its caller would
    /// wait out the busy limit for nothing.
    /// </summary>
    private async Task<bool> AliveAsync(Run run)
    {
        if (!run.Running) return false;
        try
        {
            await AskAsync(run, Ops.LiveState, null, TimeSpan.FromSeconds(3), CancellationToken.None, stopWhenLate: false).ConfigureAwait(false);
            return run.Running;
        }
        catch (Exception e) when (e is TimeoutException or PluginHostException or PluginHostCrashedException) { return false; }
    }

    /// <summary>The host that runs, or a new one.</summary>
    private async Task<Run> EnsureStartedAsync(CancellationToken cancel)
    {
        if (_run is { Running: true } runs) return runs;
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _start.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            if (_run is { Running: true } other) return other;
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_run is { } before)
            {
                Kill(before);
                // It is gone before its reader saw it: said here, so nobody takes the next host's windows for lost.
                Gone(before);
            }
            return await StartAsync(cancel).ConfigureAwait(false);
        }
        finally { _start.Release(); }
    }

    /// <summary>Starts a host and waits until it answers. When that fails, for whatever reason, no process is left.</summary>
    private async Task<Run> StartAsync(CancellationToken cancel)
    {
        Run? run = null;
        NamedPipeServerStream? pipe = null;
        bool connecting = false;
        try
        {
            if (!File.Exists(HostExe)) throw new FileNotFoundException("A file of AHS is missing. Install AHS again.", HostExe);
            string name = $"{Named}{Environment.ProcessId}-{Guid.NewGuid():N}";
            pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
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
            var process = Process.Start(start) ?? throw new PluginHostCrashedException("The plug-ins could not be started.");
            run = new Run(process, pipe, record, Generation + 1);
            var mine = run;
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) mine.Wrote(e.Data); };
            process.BeginErrorReadLine();
            process.OutputDataReceived += (_, _) => { };
            process.BeginOutputReadLine();
            _run = run;
            ObjectDisposedException.ThrowIf(_disposed, this);      // closed just before it was there to be ended
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            {
                limit.CancelAfter(TimeSpan.FromSeconds(15));
                connecting = true;
                await pipe.WaitForConnectionAsync(limit.Token).ConfigureAwait(false);
                connecting = false;
            }
            var utf8 = new UTF8Encoding(false);
            run.Writer = new StreamWriter(pipe, utf8, 1 << 16, leaveOpen: true) { NewLine = "\n" };
            var reader = new StreamReader(pipe, utf8, false, 1 << 16, leaveOpen: true);
            run.Connected = true;
            _ = Task.Run(() => ReadLoop(reader, mine));
            // Both sides must speak the same protocol, before any other caller's request goes out (they wait on _start).
            var hello = As<HelloResult>(await AskAsync(run, Ops.Hello, null, TimeSpan.FromSeconds(15), cancel, stopWhenLate: false).ConfigureAwait(false));
            if (hello.Version != Protocol.Version)
            {
                Kill(run);
                throw new PluginHostCrashedException("AHS's files don't match. Install AHS again.");
            }
            run.Ready = true;
            return run;
        }
        catch (Exception e)
        {
            if (run is null) { pipe?.Dispose(); throw; }
            bool given = e is OperationCanceledException && cancel.IsCancellationRequested;
            // Why it is ended, if it still runs. One that the caller gave up, or that the app does not need any more, did nothing wrong.
            if (!given && !_disposed && !run.Ending && !run.Crashing && run.Alive)
                run.NoAnswer = e switch
                {
                    OperationCanceledException when connecting => "it did not connect within 15 s",
                    TimeoutException => "it did not answer hello within 15 s",
                    _ => $"it could not be started: {e.Message}",
                };
            Kill(run);
            Gone(run);
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (given || e is PluginHostCrashedException) throw;
            throw new PluginHostCrashedException("The plug-ins could not be started.", e);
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
                    if (!run.Asked.TryGetValue(id, out var asked)) continue;     // a call that timed out earlier
                    if ((bool?)message["ok"] == true) asked.Answer.TrySetResult(message["result"]);
                    else asked.Answer.TrySetException(new PluginHostException((string?)message["error"] ?? "A plug-in failed."));
                }
                catch (Exception e) when (e is InvalidOperationException or FormatException) { /* a malformed answer: skipped */ }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { /* the host went */ }
        catch (Exception e) { run.Wrote($"The pipe reader failed: {e.Message}"); }
        finally
        {
            // Whatever ended the reader, the callers waiting on this host hear it (they would otherwise wait out the busy limit).
            run.Connected = false;
            run.Ready = false;
            foreach (var asked in run.Asked.Values) asked.Answer.TrySetException(Crashed(run, null));
            Gone(run);
        }
    }

    /// <summary>What a host's windows' thread is in now (null: it is not known).</summary>
    private static RecordedMark? Doing(Run run) => run.Record is { } file ? HostRecord.Read(file)?.Ui : null;
    private static bool Loading(Run run) => Doing(run) is { Plugin: not null, Step: var step } && PluginSlow.Loads(step);

    /// <summary>
    /// The user does not wait any longer for a plug-in: the host is ended, and what was in it comes back as after a crash. False: it is
    /// out of that step by now, and nothing was done.
    /// </summary>
    /// <param name="before">Called just before, when it is still in it.</param>
    public bool Stop(PluginSlow slow, Action? before = null)
    {
        if (_run is not { Running: true } run || Doing(run) is not { Plugin: { } plugin } now
            || now.Step != slow.Step && !(PluginSlow.Loads(now.Step) && PluginSlow.Loads(slow.Step)) || (plugin.Name, plugin.Lane, plugin.Device) != (slow.Name, slow.Lane, slow.Device)) return false;
        before?.Invoke();
        run.Stuck = new(StuckIn.Window, slow.Seconds) { ByUser = true };
        run.StoppedByUser = slow.Stopped;
        run.NoAnswer = $"the user stopped {slow.Name} {PluginSlow.After(slow.Seconds, slow.Step)}";
        Kill(run);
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
        if (_run is not { Running: true } run) return true;       // it is over
        var asked = run.Asked.ToList();
        if (asked.FirstOrDefault(w => w.Value.Render == name) is not { Key: > 0 } mine) return true;       // so is that
        if (asked.Any(w => w.Key < mine.Key && !Ops.AtOnce(w.Value.Op))) return false;
        int seconds = (int)(DateTime.UtcNow - mine.Value.Since).TotalSeconds;
        run.Stuck = new(StuckIn.Window, seconds) { ByUser = true, Cancelled = true };
        run.NoAnswer = $"the user cancelled {mine.Value.Op}, which had not ended after {seconds} s";
        Kill(run);
        return true;
    }

    /// <summary>The host was ended because the user did not wait for one of its plug-ins, and none was started since.</summary>
    public bool EndedByUser => !Running && _run is { Stuck.ByUser: true };

    /// <summary>Nothing gets a plug-in out of a call it hangs in but the end of its process. What was in it comes back as after a crash.</summary>
    private void EndStuck(Run run, PluginStuck stuck)
    {
        run.Stuck = stuck;
        run.NoAnswer = $"{(stuck.In == StuckIn.Window ? "a plug-in had not come back from a call" : "a block of sound had not ended")} after {stuck.Seconds} s";
        _ = Task.Run(() => Kill(run));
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
            finally { Remove(run.Record); run.Memory?.Dispose(); run.LetGo(examined: true); }
        });
    }

    /// <summary>Waits until a host has ended and all it wrote has come (null: it is not known how it ended).</summary>
    private static async Task<int?> Exit(Run run)
    {
        try
        {
            // A program that a plug-in started may hold its end of the pipe open for longer.
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await run.Exit(limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { /* what there is */ }
        }
        catch (InvalidOperationException) { /* let go of meanwhile */ }
        return run.ExitCode(0);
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
    private const string Named = "ahs-plugins-", OldNamed = "hsassist-plugins-";

    /// <summary>Clears away the records of hosts whose app went down before them (it would have read them).</summary>
    private void Tidy()
    {
        // Those of 0.2.3 and earlier too.
        foreach (string start in new[] { Named, OldNamed })
        foreach (string old in Directory.EnumerateFiles(records!, $"{start}*{HostRecord.Extension}"))
        {
            if (!int.TryParse(Path.GetFileName(old)[start.Length..].Split('-')[0], out int app) || app == Environment.ProcessId) continue;
            try { using var alive = Process.GetProcessById(app); }
            catch (ArgumentException) { Remove(old); }
        }
    }

    private static void Remove(string? record)
    {
        try { if (record is not null) File.Delete(record); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* cleared away another time */ }
    }

    private static string ExitInfo(Run run) =>
        run.ExitCode(500) is { } code ? $" Exit code 0x{code:X8}{(code == unchecked((int)0xC0000005) ? " (access violation in the plug-in)" : "")}." : "";

    /// <summary>Stops the host now (the app closing, when the host does not answer in time).</summary>
    public void Terminate() { if (_run is { } run) Kill(run); }

    /// <summary>The requests waiting for an answer now, and since when (a freeze report).</summary>
    public IReadOnlyList<(string Op, double Seconds)> Waiting =>
        _run is not { } run ? [] : [.. run.Asked.Values.Select(a => (a.Op, (DateTime.UtcNow - a.Since).TotalSeconds))];

    /// <summary>Ends this host, however late that is asked for: the ones after it are not touched.</summary>
    private static void Kill(Run run)
    {
        run.Connected = false;
        run.Ready = false;
        bool alive = run.Alive;
        // It would go on, and it answered: ended because it is not needed any more, which is no crash. Known before its pipe goes.
        if (alive && run is { NoAnswer: null, Crashing: false }) run.Ending = true;
        // The writer goes under the write gate, so a request being written never sees it disposed under it (bounded:
        // a write stuck on a broken pipe does not keep the host from being stopped).
        bool gate = run.Write.Wait(TimeSpan.FromSeconds(2));
        try
        {
            try { run.Writer?.Dispose(); } catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { /* the pipe broke first: nothing left to flush */ }
            run.Writer = null;
        }
        finally { if (gate) run.Write.Release(); }
        try { run.Pipe.Dispose(); } catch (IOException) { /* same */ }
        if (alive) run.Kill();
        run.LetGo();
    }

    public void Dispose()
    {
        _disposed = true;
        End();
        Remove(_run?.Record);
    }

    /// <summary>Ends the host: it closes what it has, and is stopped when that takes too long. The next request starts another, unless this is closed.</summary>
    public void End()
    {
        if (_run is not { } run) return;
        run.Ending = true;
        try
        {
            if (run.Running && run.Write.Wait(500))
            {
                try
                {
                    if (run.Writer is { } writer) { writer.WriteLine(Protocol.Request(Interlocked.Increment(ref _nextId), Ops.Quit, null)); writer.Flush(); }
                }
                finally { run.Write.Release(); }
                run.ExitCode(1500);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { /* it went already */ }
        finally { Kill(run); }         // always: never leave a host process behind
    }
}
