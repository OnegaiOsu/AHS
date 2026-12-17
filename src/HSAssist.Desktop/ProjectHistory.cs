using Avalonia.Threading;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>
/// Undo and redo of everything saved in the project: hits, lanes and samples, sections, levels and
/// pans (refine.json), automation, devices and their settings (chains.json), sample trims
/// (clips.json), ghost notes, groups, MIDI tracks and notes, timing. It watches the project's files
/// rather than each edit, so an edit made anywhere is a step; an edit is one step once the files
/// have stayed still for a moment (a drag is one step, not one per move).
/// </summary>
public sealed class ProjectHistory
{
    /// <summary>The files a step holds (view, history, exports and the derived hits.json are not edits).</summary>
    public static readonly string[] Files =
        ["refine.json", "automation.json", "chains.json", "clips.json", "ghosts.json", TrackGroups.FileName, "midi.json", "timing.json"];

    private const int Max = 300;
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(350);

    private readonly Studio _studio;
    private readonly object _gate = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly List<State> _undo = [], _redo = [];
    private State? _settled;                      // the files as the last step left them
    private Dictionary<string, (DateTime, long)> _stamps = [];
    private DateTime _changedAt;
    private bool _pending;
    private string? _folder;

    /// <summary>One step: each file's text (null: no such file).</summary>
    private sealed record State(Dictionary<string, string?> Texts);

    public ProjectHistory(Studio studio)
    {
        _studio = studio;
        _timer.Tick += (_, _) => { lock (_gate) Watch(); };
        _timer.Start();
    }

    public int UndoCount => _undo.Count + (_pending ? 1 : 0);
    public int RedoCount => _redo.Count;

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
        _settled = _folder is null ? null : Read(_folder, null);
        _stamps = _folder is null ? [] : Stamps(_folder);
    }

    /// <summary>Takes in an edit just made, at once (the watch would a moment later).</summary>
    public void Commit()
    {
        lock (_gate) CommitNow();
    }

    private void CommitNow()
    {
        Watch();
        if (_pending) Settle_();
    }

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
        Write(_folder, target);
        // Every in-memory copy of the files reads them again.
        _studio.Project!.ReloadFromDisk();
        _studio.Midi.Reload();
        _settled = Read(_folder, null);
        _stamps = Stamps(_folder);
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
        _pending = false;
        if (_folder is null || _settled is null) return;
        var now = Read(_folder, _settled);
        if (now.Texts.All(kv => _settled.Texts.GetValueOrDefault(kv.Key) == kv.Value)) return;   // written, not changed
        _undo.Add(_settled);
        if (_undo.Count > Max) _undo.RemoveAt(0);
        _redo.Clear();
        _settled = now;
    }

    /// <summary>The files' texts; an unchanged one shares the earlier step's text (no copy kept).</summary>
    private static State Read(string folder, State? earlier)
    {
        var texts = new Dictionary<string, string?>();
        foreach (string name in Files)
        {
            string path = Path.Combine(folder, name);
            string? text = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try { text = File.Exists(path) ? File.ReadAllText(path) : null; break; }
                catch (IOException) { Thread.Sleep(20); }     // being written: read it again
            }
            texts[name] = earlier?.Texts.GetValueOrDefault(name) is { } old && old == text ? old : text;
        }
        return new State(texts);
    }

    private static void Write(string folder, State state)
    {
        foreach (var (name, text) in state.Texts)
        {
            string path = Path.Combine(folder, name);
            if (text is null) { if (File.Exists(path)) File.Delete(path); continue; }
            if (File.Exists(path) && File.ReadAllText(path) == text) continue;
            File.WriteAllText(path, text);
        }
    }

    private static Dictionary<string, (DateTime, long)> Stamps(string folder) =>
        Files.ToDictionary(n => n, n =>
        {
            var info = new FileInfo(Path.Combine(folder, n));
            return info.Exists ? (info.LastWriteTimeUtc, info.Length) : (DateTime.MinValue, -1L);
        });

    private static bool Same(Dictionary<string, (DateTime, long)> a, Dictionary<string, (DateTime, long)> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);
}
