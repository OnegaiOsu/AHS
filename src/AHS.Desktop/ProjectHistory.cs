using Avalonia.Threading;
using AHS.Core.IO;
using AHS.Plugins;
using AHS.Server;

namespace AHS.Desktop;

/// <summary>
/// Undo and redo of everything saved in the project: hits, lanes and samples, sections, levels and
/// pans (refine.json), automation, devices and their settings (chains.json), sample trims
/// (clips.json), groups, MIDI tracks and notes, timing. It watches the project's files
/// rather than each edit, so an edit made anywhere is a step; an edit is one step once the files
/// have stayed still for a moment (a drag is one step, not one per move). What is changed in a
/// plug-in's own window comes to it by itself (<see cref="Keep"/>).
///
/// The looks at the files, and the reading of those that changed, are on a thread of their own (<see cref="Look"/>), and the window waits
/// for none of them unless an edit or an undo needs the step that is being taken in. A step is the same as if the window's thread had
/// taken it in: that thread asks for each look, between two of the user's actions; a look counts only what was still at that time; and it
/// takes files only as all of them were at one moment (<see cref="ReadAtOnce"/>).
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
    private Dictionary<string, FileStamp> _stamps = [], _settledStamps = [];
    private DateTime _changedAt;
    private volatile bool _pending;
    private string? _folder;
    /// <summary>When the window's thread last asked for a look at the files, UTC ticks (0: no look is asked for).</summary>
    private long _asked;
    private readonly AutoResetEvent _look = new(false);
    private volatile bool _stopped;

    /// <summary>One step: each file's text (null: no such file).</summary>
    private sealed record State(Dictionary<string, FileText?> Texts);

    /// <summary>What texts take, bytes: in memory, and on the disk (very large settings).</summary>
    internal readonly record struct Room(long Memory, long Disk)
    {
        public static Room operator +(Room a, Room b) => new(a.Memory + b.Memory, a.Disk + b.Disk);
    }

    /// <summary>
    /// A file's text in pieces of a few kilobytes. An edit changes one or two of them: the others are the same objects as in the step before,
    /// not copies. Where a piece ends is decided by the text there, not by its place, so what stands after an added or deleted hit is cut as
    /// before. Very large settings (a synth's samples) are not in it but their names: they are on the disk already, each once (<see cref="StateStore"/>).
    /// </summary>
    internal sealed class FileText
    {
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

        private readonly Piece[] _pieces;

        private FileText(Piece[] pieces, IReadOnlyList<string>? states) => (_pieces, States) = (pieces, states);

        /// <summary>The names of the very large settings in it. Null: it is the file's own text.</summary>
        public IReadOnlyList<string>? States { get; }

        /// <param name="earlier">What it shares its pieces with.</param>
        /// <param name="states">The names in it, for a <see cref="ChainEndpoints.NamedText"/>.</param>
        public static FileText Of(ReadOnlySpan<byte> text, FileText? earlier, IReadOnlyList<string>? states = null)
        {
            var known = new Dictionary<int, Piece>();
            foreach (var piece in earlier?._pieces ?? []) known.TryAdd(piece.Hash, piece);
            var pieces = new List<Piece>();
            while (text.Length > 0)
            {
                var now = text[..Length(text)];
                text = text[now.Length..];
                int hash = HashOf(now);
                if (known.TryGetValue(hash, out var same) && now.SequenceEqual(same.Bytes)) { pieces.Add(same); continue; }
                var piece = new Piece(now.ToArray(), hash);
                known.TryAdd(hash, piece);
                pieces.Add(piece);
            }
            return new FileText([.. pieces], states);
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
            foreach (var piece in _pieces) to.Write(piece.Bytes);
        }

        public byte[] Whole() { using var to = new MemoryStream(); WriteTo(to); return to.ToArray(); }

        public bool Same(FileText? other)
        {
            if (other is null || other._pieces.Length != _pieces.Length || (States is null) != (other.States is null)) return false;
            for (int i = 0; i < _pieces.Length; i++) if (!_pieces[i].Is(other._pieces[i])) return false;
            return true;
        }

        /// <summary>To collect those in: pieces are the same when they are one object, names when they say the same.</summary>
        internal static HashSet<object> Seen() => new(new OneOrSameName());

        private sealed class OneOrSameName : IEqualityComparer<object>
        {
            public new bool Equals(object? a, object? b) => ReferenceEquals(a, b) || a is string x && b is string y && x == y;
            public int GetHashCode(object o) => o is string name ? name.GetHashCode() : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
        }

        /// <summary>What it takes that the texts looked at before do not have.</summary>
        /// <param name="seen">Those, their pieces and the names in them (<see cref="Seen"/>); its own are added.</param>
        internal Room Adds(HashSet<object> seen)
        {
            if (!seen.Add(this)) return default;
            long memory = _pieces.Length * 8L, disk = 0;
            foreach (var piece in _pieces) if (seen.Add(piece)) memory += piece.Bytes.Length + 64;
            foreach (string state in States ?? []) if (seen.Add(state)) disk += StateStore.LengthOf(state);
            return new(memory, disk);
        }
    }

    /// <summary>Something to undo (an edit not taken in yet counts), or to redo.</summary>
    /// <remarks>Asked without waiting for a look: a step is in the list before the edit stops being a pending one.</remarks>
    public bool CanUndo => _pending || _undo.Count > 0;
    public bool CanRedo => !_pending && _redo.Count > 0;

    public ProjectHistory(Studio studio)
    {
        _studio = studio;
        _timer.Tick += (_, _) =>
        {
            Interlocked.Exchange(ref _asked, DateTime.UtcNow.Ticks);
            _look.Set();
        };
        _timer.Start();
        new Thread(() => { while (true) { _look.WaitOne(); if (_stopped) return; Look(); } }) { IsBackground = true, Name = "undo watch" }.Start();
    }

    /// <summary>AHS closes: the files are not looked at any more. What the plug-ins hand over last is still saved (<see cref="Keep"/>).</summary>
    public void Stop()
    {
        _timer.Stop();
        // Once this is over no look is under way.
        lock (_gate) _stopped = true;
        _look.Set();
    }

    /// <summary>A look at the files, on the thread for that.</summary>
    private void Look()
    {
        try
        {
            lock (_gate)
            {
                // Not asked for any more: an edit came first, which looks for itself.
                if (Interlocked.Exchange(ref _asked, 0) is not (> 0 and var at) || _stopped || _joining) return;
                Watch(new DateTime(at, DateTimeKind.Utc));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* the next look comes soon */ }
        // As any other fault of the window's own work.
        catch (Exception e) { Dispatcher.UIThread.Post(() => System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e)); }
    }

    /// <summary>
    /// The history is used for an edit: a look that was asked for before does not come any more. So none runs beside the rest of what the
    /// window's thread does now, and the next one is asked for when it is done.
    /// </summary>
    private void NoLook() => Interlocked.Exchange(ref _asked, 0);

    /// <summary>A project opened (or closed): its history starts empty.</summary>
    public void Reset()
    {
        lock (_gate) { NoLook(); ResetNow(); }
    }

    /// <param name="beside">In a look: see <see cref="Settle_"/>.</param>
    private void ResetNow(bool beside = false)
    {
        if (_studio.Project is { } open) { open.BeforeEdit -= Commit; open.BeforeEdit += Commit; }
        _undo.Clear(); _redo.Clear();
        _settled = null;
        _pending = false;
        _folder = _studio.Project?.OutDir;
        _stamps = _folder is null ? [] : Stamps(_folder);
        // Null when a file cannot be read now: the watch starts it then. No file counts as missing for that, or undo would take it away.
        _settled = _folder is null ? null : beside ? ReadAtOnce(_folder, null, Files, _stamps) : Read(_folder, null, Files);
        _settledStamps = _stamps;
        Limit();
    }

    /// <summary>Takes in an edit just made, at once (the watch would a moment later).</summary>
    public void Commit()
    {
        lock (_gate)
        {
            NoLook();
            if (!_joining) CommitNow();
        }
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
            NoLook();
            CommitNow();
            try { return change(); }
            finally
            {
                if (!_pending && _folder is not null && _studio.Project?.OutDir == _folder)
                {
                    _stamps = Stamps(_folder);
                    // One that cannot be read now counts as changed since: the next step has it.
                    if (Read(_folder, _settled, Files) is { } now) (_settled, _settledStamps) = (now, _stamps);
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
        if (_pending && _stamps[file] != _settledStamps[file])
        {
            Settle_();
            // Another program holds one of its files: then this goes into the same step, or that would be half of the edit.
            if (_pending) { ChainEndpoints.SetStates(folder, [kept]); return; }
        }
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
            NoLook();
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
        NoLook();
        if (_folder is null || _studio.Project?.OutDir != _folder) return false;
        CommitNow();
        string what = ReferenceEquals(from, _undo) ? "Undo" : "Redo";
        // The last edit is no step yet, as another program holds one of its files: an older step put back now would leave a part of it.
        if (_pending) { _studio.Say($"{what} failed: a project file is in use. Try again."); return false; }
        if (from.Count == 0 || _settled is null) return false;
        var target = from[^1];
        // Its settings' files went (cleared away by hand): the project stays as it is.
        if (!StatesOf(target).All(StateStore.Has)) { from.RemoveAt(from.Count - 1); return false; }
        var left = new List<string>();
        try { Write(_folder, target, _settled, left); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            var was = _settledStamps;
            _stamps = Stamps(_folder);
            // A file that could not be put back counts as changed: undo brings it back.
            _settledStamps = Files.ToDictionary(n => n, n => left.Contains(n) ? was[n] : _stamps[n]);
            (_pending, _changedAt) = (left.Count > 0, DateTime.UtcNow);
            _studio.Say($"{what} failed: {e.Message}");
            return false;
        }
        from.RemoveAt(from.Count - 1);
        to.Add(_settled);
        Steps++;
        // Every in-memory copy of the files reads them again.
        foreach (Action reload in new Action[] { _studio.Project!.ReloadFromDisk, _studio.Midi.Reload })
            try { Patiently(reload); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _studio.Say($"The project could not be saved: {e.Message}"); }
        _stamps = Stamps(_folder);
        _settled = Read(_folder, target, Files) ?? target;
        _settledStamps = _stamps;
        Show(_studio.Changed);
        _studio.Plugins.GiveSettings(_studio.Project);
        return true;
    }

    /// <summary>
    /// Shows what a step left. The step is done by then, so a file that another program takes now is no error: what reads it is waited
    /// for a moment, and then tried again until the file is free or the project is closed.
    /// </summary>
    internal void Show(Action show)
    {
        try { Patiently(show, 1); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _studio.Say("A project file is in use. The window follows once it is free.", info: true);
            Later(show, _studio.Project);
        }
    }

    private void Later(Action show, ProjectSession? project) => DispatcherTimer.RunOnce(() =>
    {
        if (_stopped || !ReferenceEquals(_studio.Project, project)) return;
        try { show(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Later(show, project); }
    }, TimeSpan.FromMilliseconds(500));

    /// <summary>Whoever holds a project's file for a moment (a virus scanner looks at one just written) is waited for.</summary>
    private static void Patiently(Action work, double seconds = 5)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try { work(); return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && clock.Elapsed < TimeSpan.FromSeconds(seconds)) { Thread.Sleep(20); }
        }
    }

    private static IEnumerable<string> StatesOf(State state) => state.Texts.Values.SelectMany(t => t?.States ?? []);

    private DateTime _heldAt;
    /// <summary>Settings that a step has are in use: none of them is cleared away (<see cref="StateStore.Has"/>).</summary>
    internal void Hold(bool always = false)
    {
        if (!always && DateTime.UtcNow - _heldAt < TimeSpan.FromMinutes(2)) return;
        _heldAt = DateTime.UtcNow;
        foreach (string state in _undo.Concat(_redo).SelectMany(StatesOf).Distinct()) StateStore.Has(state);
    }

    /// <param name="asked">For a look: when the window's thread asked for it. What changed later than that, or not long before, is not still yet.</param>
    private void Watch(DateTime? asked = null)
    {
        Hold();
        string? folder = _studio.Project?.OutDir;
        if (folder != _folder) { ResetNow(beside: asked is not null); return; }
        if (folder is null) return;
        // The files could not be read as it opened.
        if (_settled is null) { ResetNow(beside: asked is not null); return; }
        var now = Stamps(folder);
        if (!Same(now, _stamps))
        {
            _stamps = now;
            _changedAt = DateTime.UtcNow;
            _pending = true;
            return;
        }
        if (_pending && (asked ?? DateTime.UtcNow) - _changedAt >= Settle) Settle_(beside: asked is not null);
    }

    /// <summary>The files changed and are still: the state before them becomes an undo step.</summary>
    /// <param name="beside">The window's thread goes on meanwhile, and may save the next edit.</param>
    private void Settle_(bool beside = false)
    {
        if (_folder is null || _settled is null) { _pending = false; return; }
        // Only the files whose time, size or count of writes moved are read.
        var stamps = _stamps;
        var changed = Files.Where(n => !_settledStamps.TryGetValue(n, out var was) || was != stamps[n]).ToList();
        if ((beside ? ReadAtOnce(_folder, _settled, changed, stamps) : Read(_folder, _settled, changed)) is not { } now) return;      // being written: the next look takes it
        _settledStamps = stamps;
        bool same = Files.All(n => now.Texts.GetValueOrDefault(n) is { } text ? text.Same(_settled.Texts.GetValueOrDefault(n)) : _settled.Texts.GetValueOrDefault(n) is null);
        if (!same) AddStep(now);          // else written, not changed
        _pending = false;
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
        var seen = FileText.Seen();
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
    }

    /// <summary>The files' texts: those in <paramref name="changed"/> read now, the rest the earlier step's own. Null when one could not be read yet.</summary>
    private static State? Read(string folder, State? earlier, IReadOnlyCollection<string> changed)
    {
        // The whole project is out of reach (a drive that went): its files are not deleted ones.
        if (!Directory.Exists(folder)) return null;
        var texts = new Dictionary<string, FileText?>(earlier?.Texts ?? []);
        foreach (string name in changed)
        {
            string path = Path.Combine(folder, name);
            var old = earlier?.Texts.GetValueOrDefault(name);
            try
            {
                // chains.json may be hundreds of megabytes and not written yet: then the project itself says what is in it.
                bool chains = name == ChainFile.DefaultName;
                var text = chains && ChainEndpoints.NamedText(folder) is { } named ? FileText.Of(named.Text, old, named.States)
                    : (chains ? ChainFile.ReadIfThere(path) : AtomicFile.ReadIfThere(path)) is { } there ? FileText.Of(there, old) : null;
                texts[name] = text is not null && text.Same(old) ? old : text;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }
        return new State(texts);
    }

    /// <summary>
    /// The same while another thread may save them: as all the files were at one moment. Those to read are opened first. If no file was
    /// written until then, they are what they were as the look was asked for, and a save that comes now does not change what is read:
    /// Windows replaces no file while it is open, and the save tries again (<see cref="AtomicFile"/>). Null when one was written, or
    /// cannot be opened: the edit is still a pending one then.
    /// </summary>
    private static State? ReadAtOnce(string folder, State? earlier, IReadOnlyCollection<string> changed, Dictionary<string, FileStamp> stamps)
    {
        if (!Directory.Exists(folder)) return null;
        var texts = new Dictionary<string, FileText?>(earlier?.Texts ?? []);
        var open = new Dictionary<string, FileStream>();
        var read = new Dictionary<string, (byte[] Text, IReadOnlyList<string>? States)?>();
        try
        {
            foreach (string name in changed)
            {
                if (name == ChainFile.DefaultName && ChainEndpoints.NamedText(folder) is { } named) read[name] = named;
                else if (stamps[name].Length == -1) read[name] = null;
                else open[name] = new FileStream(Path.Combine(folder, name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
            if (!Same(Stamps(folder), stamps)) return null;
            foreach (var (name, file) in open)
            {
                byte[] all = new byte[file.Length];
                file.ReadExactly(all);
                read[name] = (all, null);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        finally { foreach (var file in open.Values) file.Dispose(); }
        foreach (var (name, there) in read)
        {
            var old = earlier?.Texts.GetValueOrDefault(name);
            var text = there is { } now ? FileText.Of(now.Text, old, now.States) : null;
            texts[name] = text is not null && text.Same(old) ? old : text;
        }
        return new State(texts);
    }

    /// <summary>Makes the project's files those of a step: all of them, or, when one cannot be written (then it throws), none.</summary>
    /// <param name="left">Gets those that could not be put back as they were either.</param>
    private static void Write(string folder, State state, State now, List<string> left)
    {
        var changed = Files.Where(n => state.Texts.GetValueOrDefault(n) is { } text ? !text.Same(now.Texts.GetValueOrDefault(n)) : now.Texts.GetValueOrDefault(n) is not null).ToList();
        // On the disk first, all of them: when it is full, nothing was touched yet.
        var ready = new Dictionary<string, string>();
        var done = new List<string>();
        try
        {
            foreach (string name in changed)
                if (state.Texts.GetValueOrDefault(name) is { States: null } text)
                {
                    ready[name] = Path.Combine(folder, $"{name}.{Guid.NewGuid():N}.tmp");
                    WriteTo(ready[name], text);
                }
            // And all of them free, before the first one changes.
            if (changed.Count > 1) Patiently(() => RequireFree(changed.Select(n => Path.Combine(folder, n))));
            foreach (string name in changed)
            {
                PutBack(folder, name, state.Texts.GetValueOrDefault(name), temp => File.Move(ready[name], temp));
                done.Add(name);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            foreach (string name in done)
            {
                var before = now.Texts.GetValueOrDefault(name);
                try { PutBack(folder, name, before, temp => WriteTo(temp, before!)); }
                catch (Exception again) when (again is IOException or UnauthorizedAccessException) { left.Add(name); /* the reason is told already */ }
            }
            throw;
        }
        finally
        {
            foreach (string temp in ready.Values.Where(File.Exists))
                try { File.Delete(temp); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* left behind, never read */ }
        }
    }

    /// <summary>Throws when any of these files is open somewhere: Windows would not replace it.</summary>
    private static void RequireFree(IEnumerable<string> files)
    {
        var open = new List<FileStream>();
        try { foreach (string file in files.Where(File.Exists)) open.Add(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None)); }
        finally { foreach (var file in open) file.Dispose(); }
    }

    private static void WriteTo(string path, FileText text) { using var to = File.Create(path); text.WriteTo(to); }

    /// <param name="write">Writes the text to the path it is given.</param>
    private static void PutBack(string folder, string name, FileText? text, Action<string> write)
    {
        string path = Path.Combine(folder, name);
        if (text?.States is not null) ChainEndpoints.PutBack(folder, text.Whole());
        else if (name == ChainFile.DefaultName) ChainEndpoints.PutBack(folder, text is null ? null : write);
        else if (text is null) File.Delete(path);
        else AtomicFile.Write(path, write);
    }

    private static Dictionary<string, FileStamp> Stamps(string folder) => Files.ToDictionary(n => n, n => StampOf(folder, n));

    /// <summary>The project's files in one text: another one once any of them was written.</summary>
    internal static string StampsOf(string folder) => string.Join('|', Files.Select(n => { var (time, size, saves) = StampOf(folder, n); return FormattableString.Invariant($"{time} {size} {saves}"); }));

    /// <summary>A file's time, its size and how many times this program wrote it (chains.json is counted for itself).</summary>
    private static FileStamp StampOf(string folder, string name)
    {
        string path = Path.Combine(folder, name);
        return name == ChainFile.DefaultName ? ChainEndpoints.Stamp(path) : FileStamp.Of(path, AtomicFile.Version(path));
    }

    private static bool Same(Dictionary<string, FileStamp> a, Dictionary<string, FileStamp> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);
}
