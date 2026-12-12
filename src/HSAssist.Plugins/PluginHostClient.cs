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
/// Runs HSAssist.PluginHost in its own process and talks to it over a named pipe, one request at a
/// time. A plug-in that crashes takes only the host down: the call that was running throws
/// <see cref="PluginHostCrashedException"/>, and the next call starts a fresh host. Instances
/// loaded before a crash are gone; <see cref="Generation"/> counts the hosts started, so callers
/// can tell their instance ids are stale.
/// </summary>
public sealed class PluginHostClient(string hostExe) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _process;
    private NamedPipeServerStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private int _nextId;

    public string HostExe { get; } = hostExe;
    /// <summary>How many hosts have been started (a new one after each crash).</summary>
    public int Generation { get; private set; }
    public bool Running => _process is { HasExited: false };
    /// <summary>The host's stderr from its last run, for a crash report.</summary>
    public string LastErrors { get; private set; } = "";

    /// <summary>Finds the host next to this app: a pluginhost folder (copied by the server's build), or beside it.</summary>
    public static string? FindHost(string baseDirectory)
    {
        foreach (var candidate in new[] { Path.Combine(baseDirectory, "pluginhost", "HSAssist.PluginHost.exe"), Path.Combine(baseDirectory, "HSAssist.PluginHost.exe") })
            if (File.Exists(candidate)) return candidate;
        return null;
    }

    /// <summary>Sends one request and waits for its answer, starting the host first if needed.</summary>
    public async Task<JsonNode?> CallAsync(string op, object? args, TimeSpan timeout, CancellationToken cancel = default)
    {
        await _gate.WaitAsync(cancel);
        try
        {
            if (!Running || _pipe is not { IsConnected: true }) await StartAsync(cancel);
            int id = ++_nextId;
            try
            {
                await _writer!.WriteLineAsync(Protocol.Request(id, op, args).AsMemory(), cancel);
                await _writer.FlushAsync(cancel);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                limit.CancelAfter(timeout);
                while (true)
                {
                    string? line = await _reader!.ReadLineAsync(limit.Token)
                        ?? throw new PluginHostCrashedException($"The plug-in host stopped during {op}.{ExitInfo()}");
                    var answer = JsonNode.Parse(line)!.AsObject();
                    if ((int?)answer["id"] != id) continue;       // an answer to a call that timed out earlier
                    if ((bool?)answer["ok"] == true) return answer["result"];
                    throw new PluginHostException((string?)answer["error"] ?? "The plug-in host failed.");
                }
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                Kill();
                throw new PluginHostCrashedException($"The plug-in host did not answer {op} within {timeout.TotalSeconds:0} s, so it was stopped.");
            }
            catch (IOException e)
            {
                Kill();
                throw new PluginHostCrashedException($"The plug-in host stopped during {op}.{ExitInfo()}", e);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<T> CallAsync<T>(string op, object? args, TimeSpan timeout, CancellationToken cancel = default)
    {
        var node = await CallAsync(op, args, timeout, cancel);
        return node.Deserialize<T>(Protocol.Json) ?? throw new PluginHostException($"The plug-in host's answer to {op} was empty.");
    }

    private async Task StartAsync(CancellationToken cancel)
    {
        Kill();
        if (!File.Exists(HostExe)) throw new FileNotFoundException("The plug-in host is missing; build src\\HSAssist.Server again.", HostExe);
        string name = $"hsassist-plugins-{Environment.ProcessId}-{Guid.NewGuid():N}";
        _pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var errors = new StringBuilder();
        _process = Process.Start(new ProcessStartInfo(HostExe, $"--pipe {name} --parent {Environment.ProcessId}")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,         // plug-ins log to stdout; kept out of the app's console
            WorkingDirectory = Path.GetDirectoryName(HostExe)!,
        }) ?? throw new PluginHostCrashedException("The plug-in host did not start.");
        _process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (errors) { if (errors.Length < 8000) errors.AppendLine(e.Data); LastErrors = errors.ToString(); } };
        _process.BeginErrorReadLine();
        _process.OutputDataReceived += (_, _) => { };
        _process.BeginOutputReadLine();
        Generation++;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel))
        {
            limit.CancelAfter(TimeSpan.FromSeconds(15));
            try { await _pipe.WaitForConnectionAsync(limit.Token); }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                Kill();
                throw new PluginHostCrashedException("The plug-in host did not connect within 15 s.");
            }
        }
        var utf8 = new UTF8Encoding(false);
        _reader = new StreamReader(_pipe, utf8, false, 1 << 16, leaveOpen: true);
        _writer = new StreamWriter(_pipe, utf8, 1 << 16, leaveOpen: true) { NewLine = "\n" };
        // Hello checks both sides speak the same protocol (outside the gate's request path).
        int id = ++_nextId;
        await _writer.WriteLineAsync(Protocol.Request(id, Ops.Hello, null));
        await _writer.FlushAsync(cancel);
        string? line = await _reader.ReadLineAsync(cancel);
        var hello = line is null ? null : JsonNode.Parse(line)?["result"].Deserialize<HelloResult>(Protocol.Json);
        if (hello?.Version != Protocol.Version)
        {
            Kill();
            throw new PluginHostCrashedException($"The plug-in host speaks protocol {hello?.Version.ToString() ?? "?"}, the app {Protocol.Version}; build them together.");
        }
    }

    private string ExitInfo()
    {
        try
        {
            if (_process is { HasExited: true } p)
                return $" Exit code 0x{p.ExitCode:X8}{(p.ExitCode == unchecked((int)0xC0000005) ? " (access violation in the plug-in)" : "")}.";
        }
        catch (InvalidOperationException) { /* never started */ }
        return "";
    }

    private void Kill()
    {
        _reader?.Dispose(); _writer?.Dispose(); _pipe?.Dispose();
        _reader = null; _writer = null; _pipe = null;
        try { if (_process is { HasExited: false }) { _process.Kill(); _process.WaitForExit(2000); } }
        catch (InvalidOperationException) { /* already gone */ }
        _process?.Dispose();
        _process = null;
    }

    public void Dispose()
    {
        if (Running && _writer is not null)
        {
            try { _writer.WriteLine(Protocol.Request(++_nextId, Ops.Quit, null)); _writer.Flush(); _process!.WaitForExit(1500); }
            catch (IOException) { /* it went already */ }
        }
        Kill();
        _gate.Dispose();
    }
}
