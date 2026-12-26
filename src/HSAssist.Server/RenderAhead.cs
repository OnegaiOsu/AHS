using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using HSAssist.Plugins;

namespace HSAssist.Server;

/// <summary>How many notes an export renders at the same time, and what it learned about the plug-ins while the app runs.</summary>
public sealed class RenderLimits
{
    /// <summary>The most at once: half the computer's threads, as a synth that is loading works on several.</summary>
    public int Most { get; set; } = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);
    /// <summary>What stays free for other programs: another note starts only with this left over.</summary>
    public long Reserve { get; set; } = 6L << 30;
    /// <summary>Below this the note begun last is given up, to be rendered once there is room again.</summary>
    public long Floor { get; set; } = 3L << 30;
    /// <summary>The most all plug-in hosts have together.</summary>
    public long Budget { get; set; } = 8L << 30;
    /// <summary>What a note of a plug-in not seen yet is taken to need.</summary>
    public long FirstGuess { get; set; } = 3L << 29;
    /// <summary>A note that takes longer than this (and its load time) hangs.</summary>
    public TimeSpan NoteLimit { get; set; } = TimeSpan.FromMinutes(2);
    /// <summary>What a plug-in may take to end a sound after a cancel, or to be loaded that far, before its process is ended.</summary>
    public TimeSpan StopLimit { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>The memory Windows can still give out.</summary>
    internal Func<long> FreeMemory { get; set; } = SystemMemory.Free;

    private readonly Dictionary<(string Path, string Class, string State), long> _needs = [];
    private readonly HashSet<(string, string)> _alone = [];

    private static (string, string) Of(RenderDevice d) => (d.Path.ToLowerInvariant(), d.ClassId);

    /// <summary>The plug-in did not work with several copies running: its notes are rendered one at a time until the app closes.</summary>
    internal bool Alone(RenderDevice d) { lock (_needs) return _alone.Contains(Of(d)); }
    internal void SetAlone(RenderDevice d) { lock (_needs) _alone.Add(Of(d)); }

    /// <summary>Whether a note of this sound was rendered before, so what it needs is known.</summary>
    internal bool Knows(RenderDevice d) { lock (_needs) return _needs.ContainsKey((d.Path, d.ClassId, d.State)); }

    /// <summary>The most a host had while it rendered this sound. One not known yet: the plug-in's largest, and no less than <see cref="FirstGuess"/>.</summary>
    internal long Need(RenderDevice d)
    {
        lock (_needs)
        {
            if (_needs.TryGetValue((d.Path, d.ClassId, d.State), out long known)) return known;
            var others = _needs.Where(x => x.Key.Path == d.Path && x.Key.Class == d.ClassId).Select(x => x.Value).ToList();
            return others.Append(FirstGuess).Max();
        }
    }

    internal void Needed(RenderDevice d, long bytes)
    {
        lock (_needs) _needs[(d.Path, d.ClassId, d.State)] = Math.Max(bytes, _needs.GetValueOrDefault((d.Path, d.ClassId, d.State)));
    }
}

/// <summary>
/// Renders the notes an export is going to need in plug-in hosts of their own, several at once, while the export goes through its
/// sounds one after the other as ever and picks each note up here. So names, order and files are the same as without it.
/// A host has one note at a time, on a plug-in loaded for it alone, so notes know nothing of each other.
/// What does not work here (a plug-in that fails, hangs, goes down or falls silent beside another copy of itself; no memory for
/// it) is left to the export, which renders it by itself in the app's own host.
/// </summary>
internal sealed class RenderAhead : IDisposable
{
    private enum Stage { Waiting, Running, Done, Left, Gone }

    private sealed class Note(RenderNoteArgs args, string file)
    {
        public readonly RenderNoteArgs Args = args;
        public readonly string File = file;
        /// <summary>Beside the file once it is whole: what the host said about it.</summary>
        public string Answer => File + ".json";
        public Stage Stage;
        public RenderResult? Result;
        public RenderDevice Plugin => Args.Instrument;
        public bool SameSound(Note other) => On(other.Plugin) && Plugin.State == other.Plugin.State;
        public bool On(RenderDevice other) => Plugin.ClassId == other.ClassId && Plugin.Path.Equals(other.Path, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class Worker(PluginHostClient host)
    {
        public readonly PluginHostClient Host = host;
        public Note? Note;
        public long Need, Memory, Started;
    }

    private readonly PluginService _plugins;
    private readonly RenderLimits _limits;
    private readonly string _folder;
    private readonly CancellationTokenSource _stop;
    private readonly int _export = Environment.CurrentManagedThreadId;
    private readonly Action<int>? _left;
    private readonly object _gate = new();
    private readonly List<Note> _notes = [];
    private readonly Dictionary<string, Note> _byOutput = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Worker> _workers = [];
    private readonly List<Thread> _threads = [];
    private int _most;
    private long _starts;
    private bool _ended, _complete;
    /// <summary>The user stopped a plug-in that took long: the export has no sound of it, so it ends.</summary>
    private PluginHostCrashedException? _refused;
    /// <summary>The plug-ins the app's own host renders with for the export now: no worker takes them meanwhile.</summary>
    private IReadOnlyList<RenderDevice>? _alone;

    // ---- Which notes ---------------------------------------------------------------------------

    [ThreadStatic] private static List<RenderNoteArgs>? _wanted;

    /// <summary>Whether the sounds are only being gone through to see which notes have to be rendered.</summary>
    internal static bool Looking => _wanted is not null;
    internal static void Want(RenderNoteArgs note) => _wanted?.Add(note);

    /// <summary>The notes <paramref name="look"/> comes across that are not rendered yet, in its order.</summary>
    internal static List<RenderNoteArgs> Wanted(Action look)
    {
        var before = _wanted;
        var mine = _wanted = [];
        try { look(); return mine; }
        finally { _wanted = before; }
    }

    /// <param name="folder">
    /// Where the notes wait for the export. Whole ones an earlier export left there (it was cancelled) are used if this one needs them;
    /// anything else goes.
    /// </param>
    /// <param name="told">How many notes are left, said before the first one and after each (by the workers).</param>
    public RenderAhead(PluginService plugins, IEnumerable<RenderNoteArgs> notes, string folder, CancellationToken cancel, Action<int>? told = null)
    {
        (_plugins, _limits, _most, _left) = (plugins, plugins.Limits, plugins.Limits.Most, told);
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        _folder = folder;
        foreach (var args in notes)
        {
            if (_byOutput.ContainsKey(args.Output)) continue;
            var note = new Note(args, Path.Combine(_folder, Path.GetFileName(args.Output)));
            _notes.Add(note);
            _byOutput[args.Output] = note;
        }
        // Named by everything that makes the sound, as the rendered ones are.
        foreach (var note in _notes)
            try { if (File.Exists(note.File) && File.Exists(note.Answer) && JsonSerializer.Deserialize<RenderResult>(File.ReadAllText(note.Answer)) is { } known) (note.Result, note.Stage) = (known, Stage.Done); }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { /* rendered again */ }
        CleanUp();
        int left = _notes.Count(n => n.Stage == Stage.Waiting);
        if (left < 2 || _most < 2 || plugins.HostExe is not { } exe || !File.Exists(exe)) return;
        Directory.CreateDirectory(_folder);
        for (int i = 0; i < Math.Min(_most, left); i++)
        {
            var worker = new Worker(new PluginHostClient(exe));
            worker.Host.HostEvent += (name, message) => { if (name == Ops.Slow) _plugins.TakesLong(worker, PluginService.SlowIn(message), (slow, before) => Refuse(worker, slow, before)); };
            worker.Host.HostStopped += () => _plugins.TakesLong(worker, null);
            _workers.Add(worker);
            _threads.Add(new Thread(() => Work(worker)) { IsBackground = true, Name = $"render {i + 1}" });
        }
        _left?.Invoke(left);
        foreach (var thread in _threads.ToList()) thread.Start();
    }

    /// <summary>The user does not wait any longer for a plug-in that a worker loads. False: the worker is through with that note.</summary>
    private bool Refuse(Worker worker, PluginSlow slow, Action? before)
    {
        lock (_gate)
        {
            if (worker.Note is null) return false;
            before?.Invoke();
            _refused ??= new PluginHostCrashedException(slow.Stopped) { ByUser = true };
        }
        _stop.Cancel();
        lock (_gate) Monitor.PulseAll(_gate);
        return true;
    }

    // ---- The export's side ---------------------------------------------------------------------

    /// <summary>Under _gate, on the export's thread: whether it ends here.</summary>
    private void ThrowIfOver()
    {
        if (Environment.CurrentManagedThreadId != _export || _ended || !_stop.IsCancellationRequested) return;
        throw _refused ?? (Exception)new OperationCanceledException(_stop.Token);
    }

    /// <summary>A note as the export asks for it: the one rendered here (waited for), or else by <paramref name="alone"/>, with no other copy of the plug-in at work.</summary>
    public RenderResult Render(RenderNoteArgs args, Func<RenderResult> alone)
    {
        // Not one of these, or rendered already.
        if (!_byOutput.TryGetValue(args.Output, out var note)) return alone();
        IReadOnlyList<RenderDevice>? own = null;
        lock (_gate)
        {
            while (true)
            {
                // Playback may ask too, on its own thread: a cancelled export is nothing to it.
                ThrowIfOver();
                if (_ended || _stop.IsCancellationRequested) note.Stage = Stage.Gone;
                if (note.Stage == Stage.Gone) break;
                if (note.Stage == Stage.Done)
                {
                    note.Stage = Stage.Gone;
                    try { File.Move(note.File, args.Output, overwrite: true); File.Delete(note.Answer); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { break; }
                    return note.Result!;
                }
                if (_alone is null && note.Stage is Stage.Waiting or Stage.Left && !AtWork([note.Plugin]) && !Coming(note))
                {
                    note.Stage = Stage.Gone;
                    _alone = own = [note.Plugin];
                    break;
                }
                Monitor.Wait(_gate, 100);
            }
        }
        return Meanwhile(own, alone);
    }

    /// <summary>Something else the app's own host does with these plug-ins for the export: with no other copy of them at work.</summary>
    public T Alone<T>(IReadOnlyList<RenderDevice> plugins, Func<T> work)
    {
        IReadOnlyList<RenderDevice>? own = null;
        lock (_gate)
        {
            while (!_ended && !_stop.IsCancellationRequested && (_alone is not null || AtWork(plugins))) Monitor.Wait(_gate, 100);
            ThrowIfOver();
            if (_alone is null) _alone = own = plugins;
        }
        return Meanwhile(own, work);
    }

    private T Meanwhile<T>(IReadOnlyList<RenderDevice>? own, Func<T> work)
    {
        try { return work(); }
        finally { if (own is not null) lock (_gate) { _alone = null; Monitor.PulseAll(_gate); } }
    }

    /// <summary>Under _gate: a worker renders with one of these plug-ins.</summary>
    private bool AtWork(IReadOnlyList<RenderDevice> plugins) => _workers.Any(w => w.Note is { } note && plugins.Any(note.On));

    /// <summary>Under _gate: a worker is going to take the note.</summary>
    private bool Coming(Note note) =>
        note.Stage == Stage.Waiting && !_limits.Alone(note.Plugin) && _workers.Count > 0 && (_workers.Any(w => w.Note is not null) || Room(_workers[0], note));

    /// <summary>Under _gate: whether the note can start beside the ones that run, with the memory they are going to need.</summary>
    private bool Room(Worker mine, Note note)
    {
        int running = _workers.Count(w => w.Note is not null) + (_alone is null ? 0 : 1);
        if (running >= _most) return false;
        long need = Math.Max(_limits.Need(note.Plugin) - mine.Memory, 0);
        long all = _plugins.HostMemory + _workers.Sum(w => Math.Max(w.Memory, w.Note is null ? 0 : w.Need)) + need;
        long coming = _workers.Sum(w => w.Note is null ? 0 : Math.Max(w.Need - w.Memory, 0)) + need;
        if (_alone is { } own) { long more = own.Max(_limits.Need); all += more; coming += more; }
        return all <= _limits.Budget && _limits.FreeMemory() - coming >= _limits.Reserve;
    }

    // ---- The workers' side ---------------------------------------------------------------------

    private void Work(Worker mine)
    {
        try
        {
            while (Next(mine) is { } note)
            {
                try { Render(mine, note); }
                finally
                {
                    lock (_gate)
                    {
                        // Given up half way: for later, or for the export.
                        if (note.Stage == Stage.Running) note.Stage = Stage.Waiting;
                        mine.Note = null;
                        Monitor.PulseAll(_gate);
                    }
                }
            }
        }
        // The export ended, or this host does not start: the others and the export go on.
        catch (Exception) { }
        finally
        {
            lock (_gate) { _workers.Remove(mine); Monitor.PulseAll(_gate); }
            if (_stop.IsCancellationRequested) mine.Host.Terminate();
            mine.Host.Dispose();
        }
    }

    /// <summary>The next note there is room for, waited for (null: none is left for the workers).</summary>
    private Note? Next(Worker mine)
    {
        lock (_gate)
            while (true)
            {
                _stop.Token.ThrowIfCancellationRequested();
                mine.Memory = mine.Host.MemoryBytes;
                var left = _notes.Where(n => n.Stage == Stage.Waiting && !_limits.Alone(n.Plugin)).ToList();
                if (left.Count == 0 || _workers.Count > _most)
                {
                    _workers.Remove(mine);
                    return null;
                }
                // One of each sound: the same one needs the same room.
                foreach (var note in left.DistinctBy(n => (n.Plugin.Path, n.Plugin.ClassId, n.Plugin.State)))
                {
                    if (_alone?.Any(note.On) == true || !Room(mine, note)) continue;
                    // A synth's sounds need from a few hundred MB to several GB: the first note of each shows it before others start.
                    if (!_limits.Knows(note.Plugin) && _workers.Any(w => w.Note?.SameSound(note) == true)) continue;
                    note.Stage = Stage.Running;
                    (mine.Note, mine.Need, mine.Started) = (note, _limits.Need(note.Plugin), ++_starts);
                    return note;
                }
                Monitor.Wait(_gate, 200);
            }
    }

    private void Render(Worker mine, Note note)
    {
        var host = mine.Host;
        host.CallAsync(Ops.Hello, null, TimeSpan.FromSeconds(15), _stop.Token).GetAwaiter().GetResult();        // started, before the clock runs
        long before = host.PeakMemoryBytes, most = 0;
        var limit = _limits.NoteLimit + TimeSpan.FromMilliseconds(note.Args.WarmupMs);
        var clock = Stopwatch.StartNew();
        var call = host.CallAsync<RenderResult>(Ops.RenderNote, note.Args with { Output = note.File }, limit + TimeSpan.FromMinutes(1), _stop.Token);
        while (Task.WaitAny([call], 100) < 0)
        {
            long now = host.MemoryBytes;
            most = Math.Max(most, now);
            bool tight;
            lock (_gate)
            {
                mine.Memory = now;
                var others = _workers.Where(w => w != mine && w.Note is not null).ToList();
                tight = _limits.FreeMemory() < _limits.Floor && (_alone is not null || others.Count > 0) && others.All(w => w.Started < mine.Started);
                // Fewer from here on; the note goes back to the ones that wait.
                if (tight) { _most = Math.Max(1, others.Count); _limits.Needed(note.Plugin, Math.Max(most, mine.Need)); }
            }
            if (!tight && clock.Elapsed < limit) continue;
            _ = call.ContinueWith(t => t.Exception, TaskScheduler.Default);
            host.Terminate();
            lock (_gate) mine.Memory = 0;
            if (!tight) Leave(note);
            return;
        }
        RenderResult result;
        try { result = call.GetAwaiter().GetResult(); }
        catch (Exception e) when (e is PluginHostException or PluginHostCrashedException)
        {
            if (!_stop.IsCancellationRequested) Leave(note);
            return;
        }
        long peak = host.PeakMemoryBytes;
        _limits.Needed(note.Plugin, peak > before ? peak : Math.Max(most, host.MemoryBytes));
        // Nothing to hear: by itself it may play (a plug-in that lets only one copy work).
        if (result.PeakDb < -100) { Leave(note); return; }
        File.WriteAllText(note.Answer, JsonSerializer.Serialize(result));
        int left;
        lock (_gate)
        {
            (note.Result, note.Stage) = (result, Stage.Done);
            left = _notes.Count(n => n.Stage is Stage.Waiting or Stage.Running);
        }
        if (!_stop.IsCancellationRequested) _left?.Invoke(left);
    }

    private void Leave(Note note)
    {
        _limits.SetAlone(note.Plugin);
        lock (_gate) note.Stage = Stage.Left;
    }

    /// <summary>Stops the hosts at work and removes what they had not finished. Finished notes nobody picked up (a cancelled export) stay for the next one.</summary>
    public void Dispose()
    {
        _stop.Cancel();
        lock (_gate) Monitor.PulseAll(_gate);
        foreach (var thread in _threads) thread.Join(TimeSpan.FromSeconds(10));
        lock (_gate) _ended = true;
        CleanUp();
    }

    /// <summary>The export has all its sounds: a note left over was not needed after all (it sounds as another one that came first).</summary>
    public void Complete() => _complete = true;

    /// <summary>Leaves only the finished notes in the folder; it goes too when there are none.</summary>
    private void CleanUp()
    {
        if (!Directory.Exists(_folder)) return;
        var keep = _notes.Where(n => n.Stage == Stage.Done && !_complete).SelectMany(n => new[] { n.File, n.Answer }).ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (string file in Directory.GetFiles(_folder)) if (!keep.Contains(file)) File.Delete(file);
            if (keep.Count == 0) Directory.Delete(_folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* the next export tries again */ }
    }
}

/// <summary>The computer's memory.</summary>
internal static class SystemMemory
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Status
    {
        public uint Length, Load;
        public ulong Physical, PhysicalFree, Commit, CommitFree, Virtual, VirtualFree, Extended;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref Status status);

    /// <summary>What Windows can still give out, the page file included (0: not known).</summary>
    public static long Free()
    {
        var status = new Status { Length = (uint)Marshal.SizeOf<Status>() };
        return GlobalMemoryStatusEx(ref status) ? (long)Math.Min(status.CommitFree, long.MaxValue) : 0;
    }
}
