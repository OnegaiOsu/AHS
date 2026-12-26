using Avalonia.Threading;
using HSAssist.Plugins;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>
/// Undo and redo of everything saved in the project: hits, lanes and samples, sections, levels and
/// pans (refine.json), automation, devices and their settings (chains.json), sample trims
/// (clips.json), groups, MIDI tracks and notes, timing. It watches the project's files
/// rather than each edit, so an edit made anywhere is a step; an edit is one step once the files
/// have stayed still for a moment (a drag is one step, not one per move). What is changed in a
/// plug-in's own window comes to it by itself (<see cref="Keep"/>).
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

    /// <summary>What texts take, bytes: in memory, and on the disk (the very large pieces).</summary>
    internal readonly record struct Room(long Memory, long Disk)
    {
        public static Room operator +(Room a, Room b) => new(a.Memory + b.Memory, a.Disk + b.Disk);
    }

    /// <summary>
    /// A file's text in pieces of a few kilobytes. An edit changes one or two of them: the others are the same objects as in the step before,
    /// not copies. Where a piece ends is decided by the text there, not by its place, so what stands after an added or deleted hit is cut as
    /// before. A very large line (a synth's samples in its settings) is a piece of its own, in a file of the app's (<see cref="HistoryFiles"/>).
    /// </summary>
    internal sealed class FileText
    {
        /// <summary>Lines from this length on are files.</summary>
        internal const int Large = StateStore.Large;
        /// <summary>A piece is this long at least and at most, and about 5 KB on average, bytes.</summary>
        internal const int Least = 1024, Most = 32 * 1024;
        private const ulong Ends = 0xFFF0_0000_0000_0000;

        /// <summary>A part of a text, whole as UTF-8.</summary>
        private sealed class Piece(byte[] bytes, int hash)
        {
            public byte[] Bytes => bytes;
            public int Hash => hash;
            public bool Is(Piece other) => ReferenceEquals(this, other) || hash == other.Hash && bytes.AsSpan().SequenceEqual(other.Bytes);
        }

        /// <summary><see cref="Piece"/>, and <see cref="HistoryFiles.Kept"/> for the very large ones.</summary>
        private readonly object[] _pieces;

        private FileText(object[] pieces) => _pieces = pieces;

        /// <param name="earlier">What it shares its pieces with.</param>
        public static FileText Of(ReadOnlySpan<byte> text, FileText? earlier)
        {
            var known = new Dictionary<int, Piece>();
            foreach (var piece in (earlier?._pieces ?? []).OfType<Piece>()) known.TryAdd(piece.Hash, piece);
            var pieces = new List<object>();
            void Add(ReadOnlySpan<byte> part)
            {
                while (part.Length > 0)
                {
                    var now = part[..Length(part)];
                    part = part[now.Length..];
                    int hash = HashOf(now);
                    if (known.TryGetValue(hash, out var same) && now.SequenceEqual(same.Bytes)) { pieces.Add(same); continue; }
                    var piece = new Piece(now.ToArray(), hash);
                    known.TryAdd(hash, piece);
                    pieces.Add(piece);
                }
            }
            int start = 0, line = 0;
            while (text.Length >= Large && line < text.Length)
            {
                int end = text[line..].IndexOf((byte)'\n') is >= 0 and var at ? line + at + 1 : text.Length;
                if (end - line >= Large && HistoryFiles.Keep(text[line..end]) is { } kept)
                {
                    Add(text[start..line]);
                    pieces.Add(kept);
                    start = end;
                }
                line = end;
            }
            Add(text[start..]);
            return new FileText([.. pieces]);
        }

        /// <summary>How long the first piece of a text is: to where its last 64 bytes say so.</summary>
        private static int Length(ReadOnlySpan<byte> text)
        {
            if (text.Length <= Least) return text.Length;
            var mix = Mix;
            int most = Math.Min(text.Length, Most);
            ulong last = 0;
            for (int i = Least - 64; i < most; i++)
            {
                last = (last << 1) + mix[text[i]];
                if (i >= Least && (last & Ends) == 0) return i + 1;
            }
            return most;
        }

        /// <summary>A number for each byte, without any pattern.</summary>
        private static readonly ulong[] Mix = [.. Enumerable.Range(1, 256).Select(i =>
        {
            ulong x = unchecked((ulong)i * 0x9E37_79B9_7F4A_7C15);
            x = unchecked((x ^ (x >> 30)) * 0xBF58_476D_1CE4_E5B9);
            x = unchecked((x ^ (x >> 27)) * 0x94D0_49BB_1331_11EB);
            return x ^ (x >> 31);
        })];

        private static int HashOf(ReadOnlySpan<byte> bytes)
        {
            var hash = new HashCode();
            hash.AddBytes(bytes);
            return hash.ToHashCode();
        }

        public void WriteTo(Stream to)
        {
            foreach (object piece in _pieces) if (piece is HistoryFiles.Kept kept) HistoryFiles.CopyTo(kept, to); else to.Write(((Piece)piece).Bytes);
        }

        public bool Same(FileText? other)
        {
            if (other is null || other._pieces.Length != _pieces.Length) return false;
            for (int i = 0; i < _pieces.Length; i++)
                if (!(_pieces[i] is Piece piece ? other._pieces[i] is Piece its && piece.Is(its) : _pieces[i].Equals(other._pieces[i]))) return false;
            return true;
        }

        internal IEnumerable<HistoryFiles.Kept> Kept => _pieces.OfType<HistoryFiles.Kept>();

        /// <summary>What it takes that the texts looked at before do not have.</summary>
        /// <param name="seen">Those, and their pieces; its own are added.</param>
        internal Room Adds(HashSet<object> seen)
        {
            if (!seen.Add(this)) return default;
            long memory = _pieces.Length * 8L, disk = 0;
            foreach (object piece in _pieces)
                if (seen.Add(piece)) { if (piece is HistoryFiles.Kept kept) disk += kept.Bytes; else memory += ((Piece)piece).Bytes.Length + 64; }
            return new(memory, disk);
        }
    }

    /// <summary>Something to undo (an edit not taken in yet counts), or to redo.</summary>
    public bool CanUndo { get { lock (_gate) return _undo.Count > 0 || _pending; } }
    public bool CanRedo { get { lock (_gate) return _redo.Count > 0 && !_pending; } }

    public ProjectHistory(Studio studio)
    {
        _studio = studio;
        _timer.Tick += (_, _) =>
        {
            // Held while the settings of a plug-in are saved, on another thread: the next look comes soon enough.
            if (!Monitor.TryEnter(_gate)) return;
            try { Watch(); }
            finally { Monitor.Exit(_gate); }
        };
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
        _settled = null;
        _pending = false;
        _folder = _studio.Project?.OutDir;
        _stamps = _folder is null ? [] : Stamps(_folder);
        _settled = _folder is null ? null : Read(_folder, null, Files) ?? new State([]);
        _settledStamps = _stamps;
        Limit();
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
                    Limit();
                }
            }
        }
    }

    private void CommitNow()
    {
        Watch();
        if (_pending) Settle_();
    }

    // ---- Settings changed in a plug-in's window ---------------------------------------------------

    /// <summary>A step that is one half of what a hand on a plug-in's knob did: the device's settings, or an edit made along with it. What the files were after it.</summary>
    private sealed record Half(string Lane, string Device, State After, DateTime At);
    private Half? _kept, _along;
    /// <summary>The settings come at most so long after the edit (a slow plug-in is asked late), or so shortly before it.</summary>
    private static readonly TimeSpan After = TimeSpan.FromSeconds(35), Before = TimeSpan.FromSeconds(1);

    /// <summary>It is the last step, of this device, and not long ago.</summary>
    private bool Fits(Half? half, string lane, string device, TimeSpan within) =>
        half is not null && half.Lane == lane && half.Device == device && ReferenceEquals(half.After, _settled) && DateTime.UtcNow - half.At < within;

    /// <summary>
    /// Saves settings that plug-ins handed over (on the thread that does that). Each change made in a plug-in's window is a step of its
    /// own, also in the middle of another edit. A value set in the app is an edit like any other: the watch takes it in.
    /// </summary>
    internal void Keep(string folder, IReadOnlyList<KeptSettings> all)
    {
        lock (_gate)
        {
            if (folder != _folder || folder != _studio.Project?.OutDir) { ChainEndpoints.SetStates(folder, all); return; }
            foreach (var kept in all)
                if (kept.ByApp) ChainEndpoints.SetStates(folder, [kept]); else KeepStep(folder, kept);
            // Not each of them made a step.
            Limit();
        }
    }

    private void KeepStep(string folder, KeptSettings kept)
    {
        const string file = ChainFile.DefaultName;
        Watch();
        // The devices were edited a moment ago: that is a step before this one.
        if (_pending && _stamps[file] != _settledStamps[file]) Settle_();
        ChainEndpoints.SetStates(folder, [kept]);
        var stamp = StampOf(folder, file);
        // Those it has already. Or a file that cannot be read now: the watch takes it in later.
        if (_settled is null || stamp == _stamps[file] || Read(folder, _settled, [file]) is not { } now) return;
        _stamps = new(_stamps) { [file] = stamp };
        _settledStamps = new(_settledStamps) { [file] = stamp };
        // Its track was deleted, and its window closed after that: undo brings the track back, and not these settings alone.
        if (_studio.Project is { } p && ChainEndpoints.There(p, kept.Lane, kept.Device) is null) { _settled = now; return; }
        if (!Fits(_along, kept.Lane, kept.Device, After)) { AddStep(now); _kept = new(kept.Lane, kept.Device, now, DateTime.UtcNow); }
        else { _redo.Clear(); _settled = now; }
        _along = null;
    }

    /// <summary>
    /// An edit made because a knob is turned in a device's window (its curve recorded, or overridden): one step together with the
    /// device's settings, which are saved a moment after it, or were just before.
    /// </summary>
    public void WithSettings(string lane, string device, Action edit)
    {
        Commit();
        edit();
        lock (_gate)
        {
            var before = _settled;
            bool joins = Fits(_kept, lane, device, Before);
            CommitNow();
            if (_settled is null || ReferenceEquals(_settled, before)) return;           // nothing was edited
            if (joins) _undo.RemoveAt(_undo.Count - 1);
            _along = joins ? null : new(lane, device, _settled, DateTime.UtcNow);
        }
    }

    /// <summary>The knob that edit was for is let go of only now: its settings come after this.</summary>
    public void LetGo(string lane, string device)
    {
        lock (_gate) if (Fits(_along, lane, device, TimeSpan.MaxValue)) _along = _along! with { At = DateTime.UtcNow };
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
        // Its files went (cleared away by hand): the project stays as it is.
        if (target.Texts.Values.OfType<FileText>().SelectMany(t => t.Kept).Any(k => !HistoryFiles.Has(k))) return false;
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
        _studio.Plugins.GiveSettings(_studio.Project);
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
        AddStep(now);
    }

    private void AddStep(State now)
    {
        _undo.Add(_settled!);
        if (_undo.Count > Max) _undo.RemoveAt(0);
        _redo.Clear();
        _settled = now;
        Limit();
    }

    /// <summary>All the steps together take no more than this, bytes, in memory and on the disk: the oldest go, but the last one always stays.</summary>
    internal static Room Most { get; set; } = new(256L << 20, 2L << 30);

    /// <summary>What they take now (the checks).</summary>
    internal Room Taken { get; private set; }

    private void Limit()
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        Room Adds(State? state)
        {
            Room all = default;
            if (state is not null) foreach (var text in state.Texts.Values) if (text is not null) all += text.Adds(seen);
            return all;
        }
        var all = Adds(_settled);
        foreach (var state in _redo) all += Adds(state);
        int keep = 0;
        for (int i = _undo.Count - 1; i >= 0; i--, keep++)
        {
            var with = all + Adds(_undo[i]);
            if ((with.Memory > Most.Memory || with.Disk > Most.Disk) && keep > 0) break;
            all = with;
        }
        Taken = all;
        if (keep < _undo.Count) _undo.RemoveRange(0, _undo.Count - keep);
        // Files that belong to no step any more.
        if (HistoryFiles.Any)
            HistoryFiles.KeepOnly(_undo.Concat(_redo).Append(_settled).OfType<State>().SelectMany(s => s.Texts.Values).OfType<FileText>().SelectMany(t => t.Kept));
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
                var text = File.Exists(path) ? FileText.Of(File.ReadAllBytes(path), old) : null;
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
            HSAssist.Core.IO.AtomicFile.Write(path, temp => { using var to = File.Create(temp); text.WriteTo(to); });
        }
    }

    private static Dictionary<string, (DateTime, long, long)> Stamps(string folder) => Files.ToDictionary(n => n, n => StampOf(folder, n));

    /// <summary>The project's files in one text: another one once any of them was written.</summary>
    internal static string StampsOf(string folder) => string.Join('|', Files.Select(n => { var (time, size, saves) = StampOf(folder, n); return FormattableString.Invariant($"{time.Ticks} {size} {saves}"); }));

    /// <summary>A file's time, its size and how many times this program wrote it (chains.json is counted for itself).</summary>
    private static (DateTime, long, long) StampOf(string folder, string name)
    {
        string path = Path.Combine(folder, name);
        var info = new FileInfo(path);
        return info.Exists ? (info.LastWriteTimeUtc, info.Length, HSAssist.Core.IO.AtomicFile.Version(path) + ChainFile.Saves(path)) : (DateTime.MinValue, -1L, 0L);
    }

    private static bool Same(Dictionary<string, (DateTime, long, long)> a, Dictionary<string, (DateTime, long, long)> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);
}
