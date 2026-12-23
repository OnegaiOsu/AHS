using Avalonia.Threading;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>
/// Undo and redo of everything saved in the project: hits, lanes and samples, sections, levels and
/// pans (refine.json), automation, devices and their settings (chains.json), sample trims
/// (clips.json), groups, MIDI tracks and notes, timing. It watches the project's files
/// rather than each edit, so an edit made anywhere is a step; an edit is one step once the files
/// have stayed still for a moment (a drag is one step, not one per move).
/// </summary>
public sealed class ProjectHistory
{
    /// <summary>The files a step holds (view, history, exports and the derived hits.json are not edits).</summary>
    public static readonly string[] Files =
        ["refine.json", "automation.json", "chains.json", "clips.json", TrackGroups.FileName, TrackOrder.FileName, "midi.json", "timing.json"];

    private const int Max = 300;
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(350);

    private readonly Studio _studio;
    private readonly object _gate = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly List<State> _undo = [], _redo = [];
    private State? _settled;                      // the files as the last step left them
    private Dictionary<string, (DateTime, long, long)> _stamps = [], _settledStamps = [];
    private DateTime _changedAt;
    private bool _pending;
    private string? _folder;

    /// <summary>One step: each file's text (null: no such file).</summary>
    private sealed record State(Dictionary<string, FileText?> Texts);

    /// <summary>
    /// A file's text in pieces. A plug-in's saved state is one long line of chains.json (up to megabytes), and a step
    /// that turns one knob changes one of them: the others are the same strings as in the step before, not copies.
    /// </summary>
    internal sealed class FileText
    {
        private const int Long = 1024;
        private readonly string[] _pieces;

        private FileText(string[] pieces) => _pieces = pieces;

        public static FileText Of(string text, FileText? earlier)
        {
            var known = new HashSet<string>(earlier?._pieces ?? [], StringComparer.Ordinal);
            var pieces = new List<string>();
            void Add(int from, int to)
            {
                if (to <= from) return;
                string piece = text[from..to];
                pieces.Add(known.TryGetValue(piece, out var same) ? same : piece);
            }
            int start = 0, line = 0;
            while (line < text.Length)
            {
                int end = text.IndexOf('\n', line) is >= 0 and var at ? at + 1 : text.Length;
                if (end - line > Long) { Add(start, line); Add(line, end); start = end; }
                line = end;
            }
            Add(start, text.Length);
            return new FileText([.. pieces]);
        }

        public override string ToString() => string.Concat(_pieces);

        public bool Same(FileText? other) => other is not null && _pieces.AsSpan().SequenceEqual(other._pieces);

        /// <summary>How many pieces are the very same strings as another's (the checks).</summary>
        internal int SharedWith(FileText other) => _pieces.Count(p => other._pieces.Any(o => ReferenceEquals(o, p)));
        internal int Pieces => _pieces.Length;
    }

    /// <summary>Something to undo (an edit not taken in yet counts), or to redo.</summary>
    public bool CanUndo { get { lock (_gate) return _undo.Count > 0 || _pending; } }
    public bool CanRedo { get { lock (_gate) return _redo.Count > 0 && !_pending; } }

    public ProjectHistory(Studio studio)
    {
        _studio = studio;
        _timer.Tick += (_, _) => { lock (_gate) Watch(); };
        _timer.Start();
    }

    /// <summary>A project opened (or closed): its history starts empty.</summary>
    public void Reset()
    {
        lock (_gate) ResetNow();
    }

    private void ResetNow()
    {
        if (_studio.Project is { } open) { open.BeforeEdit -= Commit; open.BeforeEdit += Commit; }
        _undo.Clear(); _redo.Clear();
        _pending = false;
        _folder = _studio.Project?.OutDir;
        _stamps = _folder is null ? [] : Stamps(_folder);
        _settled = _folder is null ? null : Read(_folder, null, Files) ?? new State([]);
        _settledStamps = _stamps;
    }

    /// <summary>Takes in an edit just made, at once (the watch would a moment later).</summary>
    public void Commit()
    {
        lock (_gate) if (!_joining) CommitNow();
    }

    private bool _joining;

    /// <summary>An edit made of several (tracks of both kinds moved, a group made of them) as one step.</summary>
    public void Join(Action edit)
    {
        Commit();
        _joining = true;
        try { edit(); }
        finally { _joining = false; }
        Commit();
    }

    /// <summary>A change of the project's files that is not an edit (an export's write points lanes at the project's copies of their samples): no step of its own.</summary>
    public T Aside<T>(Func<T> change)
    {
        lock (_gate)
        {
            CommitNow();
            try { return change(); }
            finally
            {
                if (!_pending && _folder is not null && _studio.Project?.OutDir == _folder)
                {
                    _settledStamps = _stamps = Stamps(_folder);
                    _settled = Read(_folder, _settled, Files) ?? _settled;
                }
            }
        }
    }

    private void CommitNow()
    {
        Watch();
        if (_pending) Settle_();
    }

    /// <summary>Undos and redos made so far: a track that comes back with one is the one that was deleted, not a new one.</summary>
    public int Steps { get; private set; }

    public bool Undo() { lock (_gate) return Step(_undo, _redo); }
    public bool Redo() { lock (_gate) return Step(_redo, _undo); }

    private bool Step(List<State> from, List<State> to)
    {
        if (_folder is null || _studio.Project?.OutDir != _folder) return false;
        CommitNow();
        if (from.Count == 0 || _settled is null) return false;
        var target = from[^1];
        from.RemoveAt(from.Count - 1);
        to.Add(_settled);
        Steps++;
        Write(_folder, target, _settled);
        // Every in-memory copy of the files reads them again.
        _studio.Project!.ReloadFromDisk();
        _studio.Midi.Reload();
        _stamps = Stamps(_folder);
        _settled = Read(_folder, target, Files) ?? target;
        _settledStamps = _stamps;
        _studio.Changed();
        return true;
    }

    private void Watch()
    {
        string? folder = _studio.Project?.OutDir;
        if (folder != _folder) { ResetNow(); return; }
        if (folder is null) return;
        var now = Stamps(folder);
        if (!Same(now, _stamps))
        {
            _stamps = now;
            _changedAt = DateTime.UtcNow;
            _pending = true;
            return;
        }
        if (_pending && DateTime.UtcNow - _changedAt >= Settle) Settle_();
    }

    /// <summary>The files changed and are still: the state before them becomes an undo step.</summary>
    private void Settle_()
    {
        if (_folder is null || _settled is null) { _pending = false; return; }
        // Only the files whose time, size or count of writes moved are read.
        var stamps = _stamps;
        var changed = Files.Where(n => !_settledStamps.TryGetValue(n, out var was) || was != stamps[n]).ToList();
        if (Read(_folder, _settled, changed) is not { } now) return;      // being written: the next look takes it
        _pending = false;
        _settledStamps = stamps;
        if (Files.All(n => now.Texts.GetValueOrDefault(n) is { } text ? text.Same(_settled.Texts.GetValueOrDefault(n)) : _settled.Texts.GetValueOrDefault(n) is null)) return;   // written, not changed
        _undo.Add(_settled);
        if (_undo.Count > Max) _undo.RemoveAt(0);
        _redo.Clear();
        _settled = now;
    }

    /// <summary>The files' texts: those in <paramref name="changed"/> read now, the rest the earlier step's own. Null when one could not be read yet.</summary>
    private static State? Read(string folder, State? earlier, IReadOnlyCollection<string> changed)
    {
        var texts = new Dictionary<string, FileText?>(earlier?.Texts ?? []);
        foreach (string name in changed)
        {
            string path = Path.Combine(folder, name);
            var old = earlier?.Texts.GetValueOrDefault(name);
            try
            {
                var text = File.Exists(path) ? FileText.Of(File.ReadAllText(path), old) : null;
                texts[name] = text is not null && text.Same(old) ? old : text;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }
        return new State(texts);
    }

    private static void Write(string folder, State state, State now)
    {
        foreach (string name in Files)
        {
            string path = Path.Combine(folder, name);
            var text = state.Texts.GetValueOrDefault(name);
            if (text is null) { if (File.Exists(path)) File.Delete(path); continue; }
            if (text.Same(now.Texts.GetValueOrDefault(name))) continue;
            HSAssist.Core.IO.AtomicFile.WriteAllText(path, text.ToString());
        }
    }

    private static Dictionary<string, (DateTime, long, long)> Stamps(string folder) =>
        Files.ToDictionary(n => n, n =>
        {
            string path = Path.Combine(folder, n);
            var info = new FileInfo(path);
            return info.Exists ? (info.LastWriteTimeUtc, info.Length, HSAssist.Core.IO.AtomicFile.Version(path)) : (DateTime.MinValue, -1L, 0L);
        });

    private static bool Same(Dictionary<string, (DateTime, long, long)> a, Dictionary<string, (DateTime, long, long)> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);
}
