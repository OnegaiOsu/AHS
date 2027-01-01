using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using AHS.Core.Beats;
using AHS.Desktop.Timeline;
using AHS.Server;
using SkiaSharp;

namespace AHS.Desktop.Midi;

/// <summary>
/// The piano roll: a row per pitch (or, folded, per pitch the clip uses) over the clip's time. As in
/// Live: click empty space to deselect (and set the insert marker), drag over notes to select them,
/// double-click to add a note (or click, in Draw mode, B), drag a note to move the selection, Ctrl+drag
/// to copy it, drag a note's ends to change its length, Shift+click adds to the selection, right-click
/// (or a right drag) deletes. Alt while dragging leaves the grid. A click on a key plays it. Keys (when
/// the roll was clicked last): Ctrl+A/C/X/V/D/U, Delete, Esc, Up/Down (Shift: an octave), Left/Right a
/// grid cell (Shift: longer or shorter).
/// </summary>
public sealed class PianoRoll : SkiaControl
{
    /// <summary>The keyboard's width on the left of the roll (the ruler, the overview and the velocity lane line up with it).</summary>
    public const float KeysWidth = 44;
    private const float Keys = KeysWidth;
    /// <summary>A note row's height (Alt+wheel), kept for the session.</summary>
    private static float _rowHeight = 14;
    /// <summary>Whether that height was picked by hand; until then a low view gets lower rows, so more of the notes show.</summary>
    private static bool _rowsPicked;
    private float _row = _rowHeight;
    private float Row => _row;
    private static readonly string[] Names = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];
    /// <summary>Whether an edit is heard (the speaker switch), kept for the session.</summary>
    public static bool Hearing = true;
    private static bool _fold;
    private static (List<MidiNote> Notes, double Span)? _clipboard;
    /// <summary>What each clip showed last: its beats in view and the pitch in the middle, so coming back to a clip finds it as it was left.</summary>
    private static readonly Dictionary<(string Project, string Track, string Clip), (double From, double Span, double Pitch)> Seen = [];

    private readonly Studio _studio;
    private readonly MidiStore _store;
    private readonly Editing _editing;
    private readonly string _track, _clip;
    private readonly TimelinePanel? _timeline;
    /// <summary>The beats in view: the first, and how many (from the song's first bar line).</summary>
    private double _from, _span = 16;
    private readonly HashSet<int> _selected = [];
    private double? _marker;
    private (double Time, double Y, Point To, HashSet<int> Kept)? _band;
    private Drag? _drag;
    private bool _erasing, _erased, _free;
    private (double X, double From)? _panning;
    private int? _pressedKey, _hoverPitch;
    private int _hoverNote = -1;
    private double _lastLength;
    private static double _lastVelocity = 0.8;
    /// <summary>The rows have been scrolled to the notes: before that the scroll place says nothing.</summary>
    private bool _centred;
    private int[] _pitches = [];
    private readonly int[] _rowOf = new int[128];
    private Point _pointer;
    private KeyModifiers _modifiers;
    private readonly DispatcherTimer _edge;

    private sealed record Drag(string Mode, int Anchor, double Grab, int Row, Dictionary<int, MidiNote> Originals, Point Down)
    {
        public bool Moved, Sideways;
        public int Pitch = -1;
    }

    /// <summary>The chord drawn (Chords.Names; "Note" for one note) and its inversion, kept for the session.</summary>
    public static string Chord = Chords.Single;
    public static int Inversion;

    /// <summary>The selection, or the notes in it, changed.</summary>
    public event Action? SelectionChanged;
    /// <summary>The beats shown, the width, the notes or the selection changed: what lines up with the roll draws again.</summary>
    public event Action? ViewMoved;
    /// <summary>Only the playhead is elsewhere.</summary>
    public event Action? PlayheadMoved;
    /// <summary>What is under the pointer, or being dragged, in words (empty: nothing).</summary>
    public event Action<string>? Pointed;

    public PianoRoll(Studio studio, MidiStore store, Editing editing, string track, string clip, TimelinePanel? timeline = null)
    {
        _studio = studio;
        _store = store;
        _editing = editing;
        _track = track;
        _clip = clip;
        _timeline = timeline;
        Focusable = true;
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top;
        _edge = new DispatcherTimer(TimeSpan.FromMilliseconds(30), DispatcherPriority.Input, (_, _) => AtEdge());
        _edge.Stop();
        VisualChildren.Add(_sounding = new SoundingNotes(this));
        VisualChildren.Add(_line = new PlayheadLine(Keys, LineAt));
        Rows();
        if (Edited is not null)
        {
            if (Seen.TryGetValue(SeenKey, out var seen)) { (_from, _span) = (seen.From, seen.Span); Limit(); }
            else OpenOnNotes();
        }
    }

    // Listens only while it shows: a clip opened again makes a new roll, and the store outlives them all.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _store.Changed += OnStore;
        _editing.Changed += OnGrid;
        _studio.StatusChanged += OnStatus;
        if (_timeline is not null) _timeline.PlayFrame += ShowPlayhead;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _store.Changed -= OnStore;
        _editing.Changed -= OnGrid;
        _studio.StatusChanged -= OnStatus;
        if (_timeline is not null) _timeline.PlayFrame -= ShowPlayhead;
        _edge.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnStore()
    {
        if (_drag is null) Rows();      // the rows keep still under a drag
        if (Edited is { } c) _selected.RemoveWhere(k => k >= c.Notes.Count);
        Moved();
    }

    private void OnGrid() => Moved();

    private void OnStatus(AHS.Server.Playback.EngineStatus s)
    {
        if (!s.Playing) _playing = null;
        if (Playing != _shownPlaying || Math.Abs(PlayheadTime - _shownTime) > 0.0005) MovePlayhead();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (e.WidthChanged) Moved(); else InvalidateVisual();
    }

    /// <summary>The view or the notes changed: the roll and everything lined up with it draw again.</summary>
    private void Moved() { InvalidateVisual(); ViewMoved?.Invoke(); }

    /// <summary>The roll drawn again, with what lies over it.</summary>
    public new void InvalidateVisual()
    {
        _drawing = null;
        base.InvalidateVisual();
        _sounding.InvalidateVisual();
        _line.InvalidateVisual();
    }

    private (string, string, string) SeenKey => (_studio.Project?.OutDir ?? "", _track, _clip);
    private BeatGrid Grid => _studio.Project!.Grid;
    public MidiClip? Edited => _studio.Project is null ? null : _store.Clip(_track, _clip);
    /// <summary>The colour of the track's notes.</summary>
    public SKColor Colour => _store.Track(_track)?.Colour is { } own && SKColor.TryParse(Look.Shown(own), out var c) ? c : Paints.Midi;

    // ---- Time ----------------------------------------------------------------------------------

    public double Start => Grid.TimeAt(_from);
    public double End => Grid.TimeAt(_from + _span);
    public double BeatPixels => (Bounds.Width - Keys) / _span;
    public double X(double t) => Keys + (t - Start) / (End - Start) * (Bounds.Width - Keys);
    public double T(double x) => Start + (x - Keys) / Math.Max(1, Bounds.Width - Keys) * (End - Start);

    /// <summary>
    /// The grid: the picked one (the grid bar), or with Auto the roll's own zoom (cells at least
    /// 9 px apart), so the arrangement's zoom does not decide the piano roll's lines.
    /// </summary>
    public int Division
    {
        get
        {
            if (_editing.FixedDivision > 0) return Math.Max(1, _editing.Division(Grid));
            int d = 1;
            while (d < 16 && BeatPixels / (d * 2) >= 9) d *= 2;
            return GridNames.Steps(d, _editing.Triplets);
        }
    }

    /// <summary>The nearest grid line; the time itself with snap off, or while Alt is held.</summary>
    public double Snap(double t, bool free = false) => free || _free || !_editing.Snap ? t : OnGridLine(t);
    private double OnGridLine(double t) => Grid.TimeAt(Math.Round(Grid.BeatPosition(t) * Division) / Division);
    /// <summary>The start of the grid cell a time is in.</summary>
    private double CellStart(double t) => _free || !_editing.Snap ? t : Grid.TimeAt(Math.Floor(Grid.BeatPosition(t) * Division + 1e-6) / Division);
    private double Cell => Grid.TimeAt(Grid.BeatPosition(Start) + 1.0 / Division) - Start;

    /// <summary>Keeps the view on the clip: at least half of it always shows some of the clip.</summary>
    private void Limit()
    {
        if (Edited is not { } c) return;
        double a = Grid.BeatPosition(c.Start), b = Grid.BeatPosition(c.Start + c.Length);
        _span = Math.Clamp(_span, 1, Math.Max(64 * Grid.BeatsPerBar, (b - a) * 1.25));
        double low = Math.Max(0, a - _span / 2);
        _from = Math.Clamp(_from, low, Math.Max(low, b - _span / 2));
    }

    /// <summary>Shows <paramref name="span"/> beats from beat <paramref name="from"/>, as near as the clip allows.</summary>
    public void Show(double from, double span)
    {
        (_from, _span) = (from, span);
        Limit();
        Remember();
        Moved();
    }

    /// <summary>Keeps what shows for the next time this clip opens (an undo opens it anew too).</summary>
    public void Remember()
    {
        double pitch = 60;
        if (_centred && Parent is ScrollViewer { Viewport.Height: > 0 } s) pitch = PitchAt(s.Offset.Y + s.Viewport.Height / 2);
        else if (Seen.TryGetValue(SeenKey, out var was)) pitch = was.Pitch;
        if (Seen.Count > 500) Seen.Clear();
        Seen[SeenKey] = (_from, _span, pitch);
    }

    public (double From, double Span) Shown => (_from, _span);

    public void ZoomBy(double factor, double x)
    {
        double at = _from + (x - Keys) / Math.Max(1, Bounds.Width - Keys) * _span;
        double span = Math.Max(1, _span * factor);
        Show(at - (x - Keys) / Math.Max(1, Bounds.Width - Keys) * span, span);
    }

    public void ScrollBy(double px) => Show(_from + px / Math.Max(0.01, BeatPixels), _span);

    /// <summary>The whole clip, with a little air on both sides.</summary>
    public void Fit()
    {
        if (Edited is not { } c) return;
        double a = Grid.BeatPosition(c.Start), length = Grid.BeatPosition(c.Start + c.Length) - a;
        Show(a - length * 0.01, length * 1.02);
        CentreOnNotes();
    }

    /// <summary>
    /// A clip opened for the first time: all of it when it is short, else 8 bars from its first note
    /// (a long clip whole showed notes a few pixels wide; the overview above has all of it).
    /// </summary>
    private void OpenOnNotes()
    {
        if (Edited is not { } c) return;
        int bar = Grid.BeatsPerBar;
        double a = Grid.BeatPosition(c.Start), length = Grid.BeatPosition(c.Start + c.Length) - a;
        if (length <= 8 * bar + 0.01) { (_from, _span) = (a - length * 0.01, length * 1.02); Limit(); return; }
        double first = c.Notes.Count > 0 ? Grid.BeatPosition(c.Start + Math.Max(0, c.Notes.Min(n => n.Time))) : a;
        (_from, _span) = (Math.Floor(first / bar + 1e-6) * bar - 0.25, 8 * bar);
        Limit();
    }

    // ---- Rows ----------------------------------------------------------------------------------

    /// <summary>Only the pitches the clip uses (Live's Fold), kept for the session.</summary>
    public bool Fold
    {
        get => _fold;
        set { _fold = value; Rows(); CentreOnNotes(); Moved(); }
    }

    private void Rows()
    {
        var used = _fold && Edited is { } c ? c.Notes.Select(n => n.Pitch).Distinct().OrderDescending().ToArray() : [];
        _pitches = used.Length > 0 ? used : [.. Enumerable.Range(0, 128).Select(i => 127 - i)];
        Array.Fill(_rowOf, -1);
        for (int i = 0; i < _pitches.Length; i++) _rowOf[_pitches[i]] = i;
        // Few rows left by Fold share the height there is.
        double room = Parent is ScrollViewer s ? s.Viewport.Height : 0;
        _row = used.Length > 0 && room > 0 ? (float)Math.Clamp(Math.Floor(room / used.Length), _rowHeight, 28)
            : _rowsPicked || room <= 0 ? _rowHeight : room < 160 ? 10 : room < 240 ? 12 : _rowHeight;
        Height = _pitches.Length * _row;
    }

    /// <summary>The room for the rows changed (the view was resized).</summary>
    public void Resized()
    {
        if (Parent is not ScrollViewer scroll) return;
        // The pitch in the middle stays there, whatever height the view or its rows get.
        double middle = (scroll.Offset.Y + _viewport / 2) / Row;
        _viewport = scroll.Viewport.Height;
        if (_drag is null) Rows();
        Dispatcher.UIThread.Post(() => scroll.Offset = new Vector(0, Math.Max(0, middle * Row - scroll.Viewport.Height / 2)), DispatcherPriority.Loaded);
        Moved();
    }
    private double _viewport;

    private int RowAt(double y) => Math.Clamp((int)Math.Floor(y / Row), 0, _pitches.Length - 1);
    private int PitchAt(double y) => _pitches[RowAt(y)];
    public static string NameOf(int pitch) => $"{Names[pitch % 12]}{pitch / 12 - 1}";
    private static bool IsBlack(int pitch) => (pitch % 12) is 1 or 3 or 6 or 8 or 10;

    /// <summary>The notes in the middle of the height: where the clip was left, else those in view, else all of them.</summary>
    public void CentreOnNotes(bool asLeft = false)
    {
        if (Parent is not ScrollViewer scroll || Edited is not { } c) return;
        Rows();
        _centred = true;
        _viewport = scroll.Viewport.Height;
        double centre = 60;
        if (asLeft && Seen.TryGetValue(SeenKey, out var seen)) centre = seen.Pitch;
        else if (c.Notes.Count > 0)
        {
            var near = c.Notes.Where(n => c.Start + n.Time + n.Length > Start && c.Start + n.Time < End).ToList();
            if (near.Count == 0) near = c.Notes;
            centre = (near.Min(n => n.Pitch) + near.Max(n => n.Pitch)) / 2.0;
        }
        int row = Enumerable.Range(0, _pitches.Length).MinBy(i => Math.Abs(_pitches[i] - centre));
        double y = (row + 0.5) * Row - scroll.Viewport.Height / 2;
        scroll.Offset = new Vector(0, Math.Clamp(y, 0, Math.Max(0, Height - scroll.Viewport.Height)));
    }

    // ---- The wheel -----------------------------------------------------------------------------

    /// <summary>
    /// The wheel as in the arrangement: Ctrl zooms around the pointer, Alt changes the note rows'
    /// height, Shift scrolls sideways; a plain wheel scrolls the notes up and down.
    /// </summary>
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (Wheel(e, e.GetPosition(this).X)) { e.Handled = true; return; }
        double dy = e.Delta.Y;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            double y = e.GetPosition(this).Y;
            int row = RowAt(y);
            double within = y / Row - row;
            (_rowHeight, _rowsPicked) = (Math.Clamp(_row + (dy > 0 ? 2 : -2), 6, 32), true);
            Rows();
            if (Parent is ScrollViewer scroll)          // the pitch under the pointer stays there
            {
                scroll.UpdateLayout();
                scroll.Offset = new Vector(scroll.Offset.X, Math.Max(0, (row + within) * Row - (y - scroll.Offset.Y)));
            }
            Remember();
            Moved();
            e.Handled = true;
        }
        else base.OnPointerWheelChanged(e);
    }

    /// <summary>The sideways part of the wheel, for the ruler, the overview and the velocity lane too. Returns whether it was one.</summary>
    public bool Wheel(PointerWheelEventArgs e, double x, bool plainScrolls = false)
    {
        double dy = e.Delta.Y;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control)) { ZoomBy(Math.Pow(1.0015, -dy * 120), x); return true; }
        if (e.KeyModifiers.HasFlag(KeyModifiers.Alt)) return false;
        bool sideways = Math.Abs(e.Delta.X) > Math.Abs(dy);
        if (!sideways && !plainScrolls && !e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return false;
        ScrollBy(-(sideways ? e.Delta.X : dy) * 60);
        return true;
    }

    // ---- Notes and selection -------------------------------------------------------------------

    private void SetNotes(List<MidiNote> notes, bool checkpoint, bool save = true)
    {
        if (Edited is not { } c) return;
        if (checkpoint) _store.Checkpoint();
        _store.SetClip(_track, c with { Notes = notes }, save);
    }

    /// <summary>The notes in view as velocity stems: index, x in the roll, velocity, selected, inside what plays.</summary>
    public List<(int Index, float X, double Velocity, bool Selected, bool Plays)> Stems()
    {
        var stems = new List<(int, float, double, bool, bool)>();
        if (Edited is not { } c || Bounds.Width <= Keys) return stems;
        double playsTo = c.Loop > 0 ? Math.Min(c.Loop, c.Length) : c.Length, start = Start, end = End;
        for (int i = 0; i < c.Notes.Count; i++)
        {
            var n = c.Notes[i];
            double t = c.Start + n.Time;
            if (t < start || t > end) continue;
            stems.Add((i, (float)X(t), n.Velocity, _selected.Contains(i), n.Time >= 0 && n.Time < playsTo));
        }
        return stems;
    }

    public int SelectedCount => _selected.Count;

    /// <summary>The selected notes' velocities, lowest and highest; with none selected, the one new notes get.</summary>
    public (double Low, double High) Velocities()
    {
        if (Edited is not { } c || _selected.Count == 0) return (_lastVelocity, _lastVelocity);
        var picked = _selected.Where(k => k < c.Notes.Count).Select(k => c.Notes[k].Velocity).DefaultIfEmpty(_lastVelocity).ToList();
        return (picked.Min(), picked.Max());
    }

    private Dictionary<int, double>? _velocitiesBefore;

    /// <summary>
    /// Velocities being changed (the field, the velocity lane): the first call of a drag keeps what they were.
    /// <paramref name="change"/> makes each note's new velocity from its old; none of the notes given: the selected ones.
    /// </summary>
    public void ChangeVelocities(Func<double, double> change, bool done, IEnumerable<int>? notes = null)
    {
        if (Edited is not { } c) return;
        if (_velocitiesBefore is null)
        {
            _store.Checkpoint();
            _velocitiesBefore = (notes ?? _selected).Where(k => k < c.Notes.Count).ToDictionary(k => k, k => c.Notes[k].Velocity);
        }
        if (_velocitiesBefore.Count == 0 && notes is null) _lastVelocity = Math.Clamp(change(_lastVelocity), 1 / 127.0, 1);
        else
        {
            var now = c.Notes.ToList();
            foreach (var (k, v) in _velocitiesBefore) if (k < now.Count) now[k] = now[k] with { Velocity = Math.Clamp(change(v), 1 / 127.0, 1) };
            if (_velocitiesBefore.Count > 0) _lastVelocity = now[_velocitiesBefore.Keys.First()].Velocity;
            SetNotes(now, false, save: done);
        }
        if (done) _velocitiesBefore = null;
        Selected();
    }

    /// <summary>One note's velocity in the lane: a selected note takes the whole selection along by as much, as in Live.</summary>
    public void DragVelocity(int index, double to, bool done)
    {
        if (Edited is not { } c || index < 0 || index >= c.Notes.Count) return;
        double from = _velocitiesBefore?.GetValueOrDefault(index, c.Notes[index].Velocity) ?? c.Notes[index].Velocity;
        ChangeVelocities(v => v + to - from, done, _selected.Contains(index) ? _selected.ToList() : [index]);
    }

    /// <summary>Velocities drawn across the lane: every note between two places gets the height at its own (the selected ones only, when some are).</summary>
    public void DrawVelocities((double X, double V) a, (double X, double V) b, bool first, bool done)
    {
        if (Edited is not { } c) return;
        if (first) _store.Checkpoint();
        if (a.X > b.X) (a, b) = (b, a);
        var now = c.Notes.ToList();
        foreach (var s in Stems())
            if (s.X >= a.X - 2 && s.X <= b.X + 2 && (_selected.Count == 0 || s.Selected))
                now[s.Index] = now[s.Index] with { Velocity = Math.Clamp(b.X - a.X < 1 ? b.V : a.V + (b.V - a.V) * Math.Clamp((s.X - a.X) / (b.X - a.X), 0, 1), 1 / 127.0, 1) };
        SetNotes(now, false, save: done);
        Selected();
    }

    private void Selected() { SelectionChanged?.Invoke(); Moved(); }

    /// <summary>Selects notes by index (the checks).</summary>
    public void SelectNotes(IEnumerable<int> indices)
    {
        _selected.Clear();
        foreach (int k in indices) _selected.Add(k);
        Selected();
    }

    /// <summary>The selected notes, or with none every note, changed at once (one undo step). Returns how many changed.</summary>
    private int Change(Func<MidiNote, MidiNote> change)
    {
        if (Edited is not { } c) return 0;
        int changed = 0;
        var now = c.Notes.Select((n, k) =>
        {
            if (_selected.Count > 0 && !_selected.Contains(k)) return n;
            var to = change(n);
            if (to != n) changed++;
            return to;
        }).ToList();
        if (changed == 0) return 0;
        SetNotes(now, true);
        Selected();
        return changed;
    }

    /// <summary>Moves the notes' pitch, all together: none when one would leave the keyboard.</summary>
    public void Transpose(int semitones)
    {
        if (Edited is not { } c || c.Notes.Count == 0) return;
        var pitches = c.Notes.Where((_, k) => _selected.Count == 0 || _selected.Contains(k)).Select(n => n.Pitch).ToList();
        if (pitches.Count == 0 || pitches.Min() + semitones < 0 || pitches.Max() + semitones > 127) return;
        Change(n => n with { Pitch = n.Pitch + semitones });
        HearSelected();
    }

    /// <summary>Quantise (Live's Ctrl+U): the selected notes' starts, or every note's, onto the grid.</summary>
    public void Quantise()
    {
        if (Edited is not { } c) return;
        int moved = Change(n => Math.Abs(OnGridLine(c.Start + n.Time) - c.Start - n.Time) > 0.0005 ? n with { Time = Math.Max(0, OnGridLine(c.Start + n.Time) - c.Start) } : n);
        _studio.Say($"Quantised {moved} note{(moved == 1 ? "" : "s")}.", info: true);
    }

    /// <summary>Legato: each note held until the next one starts (the last until the clip, or its loop, ends).</summary>
    public void Legato()
    {
        if (Edited is not { } c) return;
        var starts = c.Notes.Where((_, k) => _selected.Count == 0 || _selected.Contains(k)).Select(n => n.Time).Distinct().Order().ToList();
        double end = c.Loop > 0 ? Math.Min(c.Loop, c.Length) : c.Length;
        int held = Change(n =>
        {
            double next = starts.FirstOrDefault(t => t > n.Time + 0.005, _selected.Count > 0 ? n.Time + n.Length : Math.Max(end, n.Time + n.Length));
            return Math.Abs(next - n.Time - n.Length) > 0.0005 ? n with { Length = next - n.Time } : n;
        });
        _studio.Say($"Legato: {held} note{(held == 1 ? "" : "s")} changed length.", info: true);
    }

    // ---- The clip's own length and loop (its fields, and the handles on the ruler) ---------------

    private MidiTrack? _trackBefore;

    /// <summary>
    /// The clip being changed (its length, its loop): from how it was when this drag began, shown at once
    /// and written when <paramref name="done"/>, as one undo step. A clip that grows over the next cuts it back.
    /// </summary>
    public void ChangeClip(Func<MidiClip, MidiClip> change, bool done)
    {
        if (_store.Track(_track) is not { } now) return;
        if (_trackBefore is null) { _store.Checkpoint(); _trackBefore = now; }
        if (_trackBefore.Clips?.FirstOrDefault(c => c.Id == _clip) is { } was) _store.SetClips(_track, MidiStore.Place(_trackBefore, change(was)), done);
        if (done) _trackBefore = null;
    }

    // ---- Drawing -------------------------------------------------------------------------------

    private static SKColor Mix(SKColor a, SKColor b, double t) =>
        new((byte)(a.Red + (b.Red - a.Red) * t), (byte)(a.Green + (b.Green - a.Green) * t), (byte)(a.Blue + (b.Blue - a.Blue) * t));

    /// <summary>A note's fill: its track's colour (selected: the highlight), nearer the ground the softer it plays.</summary>
    public static SKColor Fill(SKColor colour, double velocity, bool selected, bool plays)
    {
        var full = Mix(Paints.Sunken, selected ? Paints.Accent : Paints.Mark(colour), 0.42 + 0.58 * velocity);
        return plays ? full : Mix(full, Paints.Bg, 0.6);
    }

    /// <summary>
    /// The roll is drawn in three layers: this one, still while the song plays; over it the places of the notes and keys that sound,
    /// lit, drawn again when others do; and the playhead's line, the only one that is drawn again at every frame.
    /// </summary>
    protected override Action<SKCanvas, float, float>? Paint() =>
        Drawing() is { } draw ? (c, w, h) => draw(c, w, h, new SKRect(0, 0, w, h), [], UInt128.Zero) : null;

    protected override bool Replays => true;

    /// <summary>Draws the part of the roll that is in <paramref name="area"/> (at least), with these notes, by their index, and these keys lit.</summary>
    private delegate void RollDrawing(SKCanvas canvas, float width, float height, SKRect area, IReadOnlyList<int> lit, UInt128 sounding);

    /// <summary>The roll as it is now, for both layers of it; made again after <see cref="InvalidateVisual"/>.</summary>
    private RollDrawing? _drawing;
    private MidiClip? _drawn;
    private RollDrawing? Drawing() => _drawing is null || Afresh ? _drawing = MakeDrawing() : _drawing;

    private RollDrawing? MakeDrawing()
    {
        _drawn = Edited;
        if (Edited is not { } clip) return null;
        var grid = Grid;
        double start = Start, end = End;
        int division = Division;
        var notes = clip.Notes;
        var passes = clip.Loop > 0 ? MidiStore.Played(clip, start, end).Where(x => x.Pass > 0).Select(x => x.Note).ToList() : [];
        var selected = _selected.ToHashSet();
        var marker = _marker;
        var band = _band is { } bd ? (A: new Point(X(bd.Time), bd.Y), B: bd.To) : ((Point A, Point B)?)null;
        var pitches = _pitches;
        var rowOf = _rowOf.ToArray();
        float row = Row;
        var colour = Colour;
        string? key = _editing.Key;
        bool folded = pitches.Length < 128, keyed = Scales.Of(key) is not null;
        int? hover = _hoverPitch, pressed = _pressedKey;
        int hoverNote = _drag is null ? _hoverNote : -1;
        return (c, w, h, area, lit, sounding) =>
        {
            float X(double t) => (float)(Keys + (t - start) / (end - start) * (w - Keys));
            int first = Math.Clamp((int)(area.Top / row) - 1, 0, pitches.Length - 1), last = Math.Clamp((int)(area.Bottom / row) + 1, 0, pitches.Length - 1);
            // What is wholly beside the area is left out; a name can stand out of its note.
            bool Beside(float x0, float x1) => x1 < Keys || x0 > w || x1 + NameRoom < area.Left || x0 - 2 > area.Right;
            double playsTo = clip.Loop > 0 ? Math.Min(clip.Loop, clip.Length) : clip.Length;

            using var white = new SKPaint { Color = Paints.Sk(Look.KeyIn) };
            using var black = new SKPaint { Color = Paints.Sk(Look.KeyInBlack) };
            using var rootRow = new SKPaint { Color = Mix(Paints.Sk(Look.KeyIn), Paints.Sk(Look.KeyRoot), 0.55) };
            using var outRow = new SKPaint { Color = Paints.Sk(Look.KeyOut) };
            using var hovered = new SKPaint { Color = Paints.Shine.WithAlpha(9) };
            using var octave = new SKPaint { Color = Paints.Shine.WithAlpha(26) };
            using var seam = new SKPaint { Color = Paints.Line.WithAlpha(110) };
            for (int i = first; i <= last; i++)
            {
                int pitch = pitches[i];
                float y = i * row;
                // Rows: white and black keys' rows; with a key picked, the root's tinted, those out of the key darkest.
                c.DrawRect(Keys, y, w - Keys, row, keyed && Scales.IsRoot(key, pitch) ? rootRow : keyed && !Scales.InKey(key, pitch) ? outRow : IsBlack(pitch) ? black : white);
                if (hover == pitch) c.DrawRect(Keys, y, w - Keys, row, hovered);
                if (folded || !IsBlack(pitch) && pitch < 127 && !IsBlack(pitch + 1)) c.DrawRect(Keys, y, w - Keys, 1, seam);      // between B and C, E and F
                if (pitch % 12 == 0 && i < pitches.Length - 1) c.DrawRect(Keys, y + row - 1, w - Keys, 1, octave);
            }

            c.Save();
            c.ClipRect(new SKRect(Keys, 0, w, h));
            c.Translate(Keys, 0);
            Paints.Grid(c, grid, start, (w - Keys) / (end - start), w - Keys, h, division);
            c.Translate(-Keys, 0);

            // Outside the clip, or past its loop, is shaded: notes there do not play.
            using var shade = new SKPaint { Color = Paints.Bg.WithAlpha(165) };
            using var bound = new SKPaint { Color = Paints.Mark(colour).WithAlpha(150) };
            float left = X(clip.Start), right = X(clip.Start + clip.Length), played = X(clip.Start + playsTo);
            if (left > Keys) c.DrawRect(Keys, 0, left - Keys, h, shade);
            if (right < w) c.DrawRect(right, 0, w - right, h, shade);
            if (played < right) { using var again = new SKPaint { Color = Paints.Bg.WithAlpha(90) }; c.DrawRect(played, 0, right - played, h, again); }
            c.DrawRect((float)Math.Round(left) - 1, 0, 1, h, bound);
            c.DrawRect((float)Math.Round(right), 0, 1, h, bound);

            using var fill = new SKPaint { IsAntialias = true };
            using var rim = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1 };
            using var name = new SKPaint { IsAntialias = true };
            float round = row >= 10 ? 2 : 1;
            foreach (var n in passes)
            {
                int r = rowOf[n.Pitch];
                float x0 = X(n.Time), x1 = X(n.Time + n.Length);
                if (r < first || r > last || Beside(x0, x1)) continue;
                fill.Color = Paints.Mark(colour).WithAlpha(56);
                c.DrawRoundRect(x0, r * row + 1, Math.Max(3, x1 - x0 - 1), row - 2, round, round, fill);
            }
            void Note(int i)
            {
                var n = notes[i];
                int r = rowOf[n.Pitch];
                float x0 = X(clip.Start + n.Time), x1 = X(clip.Start + n.Time + n.Length);
                if (r < first || r > last || Beside(x0, x1)) return;
                bool plays = n.Time >= 0 && n.Time < playsTo, picked = selected.Contains(i), sounds = lit.Contains(i);
                var box = new SKRect(x0, r * row + 0.5f, Math.Max(x0 + 3, x1 - 1), (r + 1) * row - 0.5f);
                var body = Fill(colour, n.Velocity, picked, plays);
                fill.Color = sounds || i == hoverNote ? Mix(body, Paints.Shine, sounds ? 0.35 : 0.14) : body;
                c.DrawRoundRect(box, round, round, fill);
                if (box.Width > 5)
                {
                    box.Inflate(-0.5f, -0.5f);
                    rim.Color = picked ? Mix(Paints.Accent, Paints.Shine, 0.45) : Mix(body, Paints.Black, 0.45);
                    c.DrawRoundRect(box, round, round, rim);
                }
                // The name, on notes with the room for it.
                if (row < 12 || box.Width < 24) return;
                name.Color = Paints.TextOn(fill.Color).WithAlpha(plays ? (byte)255 : (byte)160);
                c.DrawText(NameOf(n.Pitch), Math.Max(box.Left, Keys) + 4, r * row + row / 2 + 4, Paints.Small, name);
            }
            for (int i = 0; i < notes.Count; i++) if (!selected.Contains(i)) Note(i);
            foreach (int i in selected) if (i < notes.Count) Note(i);

            if (marker is { } m)
            {
                using var mk = new SKPaint { Color = Paints.Accent.WithAlpha(200) };
                c.DrawRect((float)Math.Round(X(clip.Start + m)), 0, 1, h, mk);
            }
            if (band is { } b)
            {
                var r = new SKRect((float)Math.Min(b.A.X, b.B.X), (float)Math.Min(b.A.Y, b.B.Y), (float)Math.Max(b.A.X, b.B.X), (float)Math.Max(b.A.Y, b.B.Y));
                using var wash = new SKPaint { Color = Paints.Accent.WithAlpha(28) };
                using var edge = new SKPaint { Color = Paints.Accent.WithAlpha(190), Style = SKPaintStyle.Stroke, StrokeWidth = 1 };
                c.DrawRect(r, wash);
                c.DrawRect(r, edge);
            }
            c.Restore();
            if (area.Left < Keys) Keyboard(c, pitches, row, first, last, folded, key, keyed, colour, hover, pressed, sounding);
        };
    }

    /// <summary>The keys: white ones across, black ones short of the edge; every C named (folded: every key), the root of the key marked.</summary>
    private static void Keyboard(SKCanvas c, int[] pitches, float row, int first, int last, bool folded, string? key, bool keyed, SKColor colour, int? hover, int? pressed, UInt128 sounding)
    {
        const float edge = Keys - 1, blackTo = 26;
        SKColor white = Paints.Sk(Look.KeyboardWhite), black = Paints.Sk(Look.KeyboardBlack);
        using var fill = new SKPaint();
        using var line = new SKPaint { Color = Mix(white, Paints.Black, 0.35) };
        using var text = new SKPaint { IsAntialias = true };
        bool Sounds(int pitch) => (sounding & UInt128.One << pitch) != UInt128.Zero;
        SKColor Of(int pitch, SKColor plain) =>
            pressed == pitch ? Paints.Accent : Sounds(pitch) ? colour : hover == pitch ? Mix(plain, Paints.Accent, 0.4)
            : keyed && !Scales.InKey(key, pitch) ? Mix(plain, Paints.Bg, 0.5) : plain;
        for (int i = first; i <= last; i++)
        {
            int pitch = pitches[i];
            float y = i * row;
            bool dark = IsBlack(pitch);
            if (folded)
            {
                // Keys next to each other are not neighbours here: each its own cell, with its name.
                fill.Color = Of(pitch, dark ? black : white);
                c.DrawRect(0, y, edge, row - 1, fill);
                text.Color = dark && pressed != pitch && !Sounds(pitch) ? white : Paints.TextOn(fill.Color);
            }
            else if (dark)
            {
                // The white keys on both sides meet behind the black one.
                fill.Color = Of(pitch + 1, white);
                c.DrawRect(blackTo, y, edge - blackTo, row / 2, fill);
                fill.Color = Of(pitch - 1, white);
                c.DrawRect(blackTo, y + row / 2, edge - blackTo, row / 2, fill);
                c.DrawRect(blackTo, (float)Math.Round(y + row / 2), edge - blackTo, 1, line);
                fill.Color = Of(pitch, black);
                c.DrawRect(0, y, blackTo, row, fill);
            }
            else
            {
                fill.Color = Of(pitch, white);
                c.DrawRect(0, y, edge, row, fill);
                if (pitch < 127 && !IsBlack(pitch + 1)) c.DrawRect(0, y, edge, 1, line);
                text.Color = Paints.TextOn(fill.Color);
            }
            bool named = folded ? row >= 9 : !dark && (pitch % 12 == 0 || (hover == pitch || pressed == pitch) && row >= 10);
            if (named)
            {
                string name = NameOf(pitch);
                c.DrawText(name, edge - 4 - Paints.Small.MeasureText(name), y + row / 2 + 4, Paints.Small, text);
            }
            if (keyed && Scales.IsRoot(key, pitch)) { fill.Color = Paints.Accent; c.DrawRect(0, y, 3, row, fill); }
        }
        fill.Color = Paints.Line;
        c.DrawRect(edge, first * row, 1, (last - first + 1) * row, fill);
    }

    // ---- What sounds ---------------------------------------------------------------------------

    /// <summary>A note's name can stand this far out of it.</summary>
    private const float NameRoom = 44;
    private readonly SoundingNotes _sounding;

    /// <summary>The notes and keys under the playhead while it plays. What is drawn is the roll itself, where they are, with them lit.</summary>
    private sealed class SoundingNotes : SkiaControl
    {
        private readonly PianoRoll _roll;
        private List<int> _lit = [], _next = [];
        private UInt128 _keys;
        private Rect? _place;

        public SoundingNotes(PianoRoll roll)
        {
            _roll = roll;
            IsHitTestVisible = false;
        }

        /// <summary>The playhead moved: drawn again if other notes sound now.</summary>
        public void Follow() { if (Changed()) InvalidateVisual(); }

        /// <summary>Takes what sounds now; whether that is something else.</summary>
        private bool Changed()
        {
            _next.Clear();
            var keys = UInt128.Zero;
            if (_roll._playing is { } time && _roll.Edited is { } clip)
            {
                keys = MidiStore.SoundingAt(clip, time);
                // A note of a loop stands there once and sounds again and again: only its key lights up.
                for (int i = 0; clip.Loop <= 0 && i < clip.Notes.Count; i++)
                {
                    var n = clip.Notes[i];
                    if (n.Time >= 0 && n.Time < clip.Length && time >= clip.Start + n.Time && time < clip.Start + n.Time + n.Length) _next.Add(i);
                }
            }
            if (keys == _keys && _next.SequenceEqual(_lit)) return false;
            _keys = keys;
            (_lit, _next) = (_next, _lit);
            return true;
        }

        protected override Rect? DrawnIn => _place;
        /// <summary>The playhead is over what sounds.</summary>
        protected override bool Replays => true;

        protected override Action<SKCanvas, float, float>? Paint()
        {
            Changed();
            if (_lit.Count == 0 && _keys == UInt128.Zero || _roll.Edited is not { } clip || _roll.Drawing() is not { } draw) return null;
            var areas = new List<SKRect>();
            float row = _roll.Row, w = (float)Bounds.Width;
            foreach (int i in _lit)
            {
                var n = clip.Notes[i];
                int r = _roll._rowOf[n.Pitch];
                float x0 = (float)_roll.X(clip.Start + n.Time), x1 = (float)_roll.X(clip.Start + n.Time + n.Length);
                if (r < 0 || x1 < Keys || x0 > w) continue;
                // Just the note, so that none beside it is cut through; with a name on it, as far as that reaches.
                bool named = row >= 12 && x1 - 1 - x0 >= 24;
                areas.Add(Out(Math.Max(Keys, x0), r * row, Math.Min(w, Math.Max(Math.Max(x0 + 3, x1 - 1), named ? Math.Max(x0, Keys) + NameRoom : 0)), (r + 1) * row));
            }
            // A white key shows beside the black ones next to it too.
            for (int pitch = 0; pitch < 128; pitch++)
                if ((_keys & UInt128.One << pitch) != UInt128.Zero && _roll._rowOf[pitch] is >= 0 and var at) areas.Add(Out(0, (at - 1) * row - 1, Keys, (at + 2) * row + 1));
            if (areas.Count == 0) return null;
            var all = areas.Aggregate(SKRect.Union);
            _place = new Rect(all.Left, all.Top, all.Width, all.Height);
            int[] lit = [.. _lit];
            var keys = _keys;
            return (c, width, height) =>
            {
                foreach (var area in areas)
                {
                    c.Save();
                    c.ClipRect(area);
                    draw(c, width, height, area, lit, keys);
                    c.Restore();
                }
            };
        }

        private static SKRect Out(float left, float top, float right, float bottom) => new((float)Math.Floor(left), (float)Math.Floor(Math.Max(0, top)), (float)Math.Ceiling(right), (float)Math.Ceiling(bottom));
    }

    // ---- The playhead --------------------------------------------------------------------------

    private readonly PlayheadLine _line;
    private double? _playing;
    /// <summary>What the line shows.</summary>
    private double _shownTime;
    private bool _shownPlaying;

    private (float X, float Width, float Height, SKColor Colour)? LineAt(float w, float h)
    {
        if (Edited is null) return null;
        double start = Start, end = End, playhead = _shownTime = PlayheadTime;
        bool playing = _shownPlaying = Playing;
        if (playhead < start || playhead > end) return null;
        return ((float)Math.Round((float)(Keys + (playhead - start) / (end - start) * (w - Keys))), playing ? 1.5f : 1, h, playing ? Paints.Playhead : Paints.Muted);
    }

    private void MovePlayhead()
    {
        if (!ReferenceEquals(_drawn, Edited)) { Moved(); return; }
        _sounding.Follow();
        _line.InvalidateVisual();
        PlayheadMoved?.Invoke();
    }

    /// <summary>The start point was put elsewhere.</summary>
    internal void ShowStart() => MovePlayhead();

    /// <summary>Where the playhead is: the song's place while playing, else where Play starts.</summary>
    public double PlayheadTime => _playing ?? _timeline?.StartPoint() ?? _studio.Status?.Position ?? 0;
    public bool Playing => _playing is not null;

    /// <summary>Every display frame while playing: where the playhead is now (and, with Follow on, the page turns with it).</summary>
    public void ShowPlayhead(double time)
    {
        double? was = _playing;
        _playing = time;
        if (_drag is null && _band is null && _panning is null && _timeline?.View.Follow == true && Edited is { } c && time < c.Start + c.Length)
        {
            double edge = Start + (End - Start) * 0.97;
            // The page turns as the playhead reaches its end, and when playback starts, or jumps to, a place that is not shown; a view scrolled away meanwhile is left alone.
            bool jumped = was is not { } w || Math.Abs(time - w) > 0.5, crossed = was < edge && was >= Start && time >= edge;
            if (time >= c.Start && (crossed || jumped && (time < Start || time >= edge))) { Show(Grid.BeatPosition(time) - _span * 0.03, _span); return; }
        }
        MovePlayhead();
    }

    // ---- Pointer -------------------------------------------------------------------------------

    private int NoteAt(Point at)
    {
        if (Edited is not { } c) return -1;
        int pitch = PitchAt(at.Y);
        // The topmost: selected notes are drawn over the others, later ones over earlier.
        int found = -1;
        for (int k = 0; k < c.Notes.Count; k++)
        {
            var n = c.Notes[k];
            if (n.Pitch != pitch || at.X < X(c.Start + n.Time) - 1 || at.X > Math.Max(X(c.Start + n.Time) + 4, X(c.Start + n.Time + n.Length)) + 1) continue;
            if (found < 0 || _selected.Contains(k) || !_selected.Contains(found)) found = k;
        }
        return found;
    }

    /// <summary>What a drag from here on a note does: its start, its end, or all of it.</summary>
    private string Grip(MidiNote n, double x)
    {
        if (Edited is not { } c) return "move";
        double x0 = X(c.Start + n.Time), x1 = X(c.Start + n.Time + n.Length), reach = Math.Clamp((x1 - x0) / 4, 2, 7);
        return x >= x1 - reach ? "end" : x <= x0 + reach && x1 - x0 >= 16 ? "start" : "move";
    }

    private static readonly Cursor Arrow = new(StandardCursorType.Arrow), Hand = new(StandardCursorType.Hand), Sides = new(StandardCursorType.SizeWestEast), Pencil = new(StandardCursorType.Cross), Grabbing = new(StandardCursorType.SizeAll);

    private string Place(double time)
    {
        double beat = Grid.BeatPosition(time) + 1e-4;
        int b = (int)Math.Floor(beat), bar = Grid.BeatsPerBar, whole = (int)Math.Floor(b / (double)bar);
        return $"{whole + 1}.{b - whole * bar + 1}.{(int)((beat - b) * 4) + 1}";
    }

    private string Describe(MidiNote n, double start) => $"{NameOf(n.Pitch)}   {Place(start + n.Time)}   {n.Length * 1000:0} ms   vel {Math.Round(n.Velocity * 127)}";

    private void Hover(Point at)
    {
        int? pitch = at.Y >= 0 && at.Y < Height ? PitchAt(at.Y) : null;
        int note = at.X >= Keys ? NoteAt(at) : -1;
        if (pitch != _hoverPitch || note != _hoverNote) { _hoverPitch = pitch; _hoverNote = note; InvalidateVisual(); }
        Cursor = at.X < Keys ? Hand : note >= 0 && Edited is { } c ? Grip(c.Notes[note], at.X) == "move" ? Hand : Sides : _editing.DrawMode ? Pencil : Arrow;
        if (Edited is not { } clip || pitch is not { } p) return;
        Pointed?.Invoke(at.X < Keys ? NameOf(p) : note >= 0 ? Describe(clip.Notes[note], clip.Start) : $"{NameOf(p)}   {Place(T(at.X))}");
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_drag is not null || _band is not null) return;
        _hoverPitch = null;
        _hoverNote = -1;
        Pointed?.Invoke("");
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (Edited is not { } c) return;
        Focus();
        var at = e.GetPosition(this);
        var props = e.GetCurrentPoint(this).Properties;
        _free = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        (_pointer, _modifiers) = (at, e.KeyModifiers);
        e.Handled = true;
        if (props.IsMiddleButtonPressed) { _panning = (at.X, _from); Cursor = Grabbing; e.Pointer.Capture(this); return; }
        if (at.X < Keys)
        {
            // The keyboard: a click plays the key (a drag, each key it crosses), a double-click selects its notes.
            if (!props.IsLeftButtonPressed) return;
            int key = PitchAt(at.Y);
            if (e.ClickCount == 2) { SelectNotes(Enumerable.Range(0, c.Notes.Count).Where(k => c.Notes[k].Pitch == key)); return; }
            e.Pointer.Capture(this);
            PressKey(key);
            return;
        }
        int i = NoteAt(at);
        if (props.IsRightButtonPressed) { _erasing = true; _erased = false; e.Pointer.Capture(this); Erase(at); return; }
        if (!props.IsLeftButtonPressed) return;
        e.Pointer.Capture(this);
        if (i >= 0)
        {
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) { if (!_selected.Remove(i)) _selected.Add(i); Selected(); return; }
            if (!_selected.Contains(i)) { _selected.Clear(); _selected.Add(i); }
            var n = c.Notes[i];
            _lastLength = n.Length;
            _lastVelocity = n.Velocity;
            Selected();
            _drag = new Drag(Grip(n, at.X), i, T(at.X) - (c.Start + n.Time), RowAt(at.Y), _selected.ToDictionary(k => k, k => c.Notes[k]), at) { Pitch = n.Pitch };
            if (Hearing) Hear([n]);
            return;
        }
        if (_editing.DrawMode || e.ClickCount == 2) { AddNote(at); return; }
        _marker = Snap(T(at.X)) - c.Start;
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Shift)) _selected.Clear();
        _band = (T(at.X), at.Y, at, [.. _selected]);
        _edge.Start();
        Selected();
    }

    private void PressKey(int pitch)
    {
        if (_pressedKey == pitch) return;
        _pressedKey = pitch;
        Hear([new MidiNote(0, 0.4, pitch, _lastVelocity)]);
        InvalidateVisual();
    }

    /// <summary>The note under the pointer goes (a right drag takes every note it crosses, as one undo step).</summary>
    private void Erase(Point at)
    {
        if (Edited is not { } c || at.X < Keys || NoteAt(at) is not (>= 0 and var i)) return;
        SetNotes(c.Notes.Where((_, k) => k != i).ToList(), checkpoint: !_erased, save: false);
        _erased = true;
        _selected.Clear();
        _hoverNote = -1;
        Selected();
    }

    private void AddNote(Point at)
    {
        if (Edited is not { } c) return;
        double time = Math.Max(0, CellStart(T(at.X)) - c.Start);
        int pitch = PitchAt(at.Y);
        var originals = PlaceChord(time, pitch);
        if (originals.Count == 0) return;
        // Dragging on lengthens every note of the chord together.
        _drag = new Drag("end", originals.Keys.Min(), 0, RowAt(at.Y), originals, at) { Moved = false };
        _placed = true;
    }

    /// <summary>The drag began by adding a note: lengthening it belongs to the same undo step.</summary>
    private bool _placed;

    /// <summary>
    /// Places the picked chord (or one note) with its root at a time in the clip and a pitch, selects
    /// it and plays it (one undo step). Returns the placed notes by index.
    /// </summary>
    public Dictionary<int, MidiNote> PlaceChord(double time, int pitch)
    {
        var originals = new Dictionary<int, MidiNote>();
        if (Edited is not { } c) return originals;
        var root = new MidiNote(time, _lastLength > 0 ? _lastLength : Cell, pitch, _lastVelocity);
        var added = Chords.Pitches(root.Pitch, Chord, Inversion).Select(x => root with { Pitch = x }).ToList();
        SetNotes([.. c.Notes, .. added], true);
        int index = c.Notes.Count;
        _selected.Clear();
        for (int k = 0; k < added.Count; k++) { _selected.Add(index + k); originals[index + k] = added[k]; }
        Selected();
        if (Hearing) Hear(added);
        return originals;
    }

    /// <summary>Notes heard on the track's instrument at once (a key pressed, a chord as it is drawn or made).</summary>
    private void Hear(List<MidiNote> notes)
    {
        if (_studio.Project is not { } p || notes.Count == 0) return;
        int[] pitches = [.. notes.Select(n => n.Pitch).Distinct()];
        double velocity = notes.Max(n => n.Velocity), seconds = Math.Clamp(notes.Max(n => n.Length), 0.15, 1.5);
        _studio.HearNotes(() => _studio.Engine.PreviewNotes(p, MidiStore.LaneOf(_track), pitches, velocity, seconds));
    }

    /// <summary>The selected notes that start with the first of them (what moved by a key is heard once, not as a cluster).</summary>
    private void HearSelected()
    {
        if (!Hearing || Edited is not { } c || _selected.Count == 0) return;
        var picked = _selected.Where(k => k < c.Notes.Count).Select(k => c.Notes[k]).ToList();
        double first = picked.Min(n => n.Time);
        Hear(picked.Where(n => n.Time - first < 0.005).ToList());
    }

    /// <summary>Each selected note becomes the picked chord with itself as the root (one undo step).</summary>
    public void MakeChords()
    {
        if (Edited is not { } c || _selected.Count == 0 || Chord == Chords.Single) return;
        var picked = _selected.Order().Select(k => c.Notes[k]).ToList();
        var kept = c.Notes.Where((_, k) => !_selected.Contains(k)).ToList();
        var made = picked.SelectMany(n => Chords.Pitches(n.Pitch, Chord, Inversion).Select(pitch => n with { Pitch = pitch })).ToList();
        // A note already there (the same pitch at the same time) is not doubled.
        made = made.Where(m => !kept.Any(k => k.Pitch == m.Pitch && Math.Abs(k.Time - m.Time) < 1e-6))
                   .DistinctBy(m => (m.Pitch, Math.Round(m.Time, 6))).ToList();
        SetNotes([.. kept, .. made], true);
        _selected.Clear();
        for (int k = 0; k < made.Count; k++) _selected.Add(kept.Count + k);
        Selected();
        if (Hearing && picked.Count > 0) Hear(made.Where(m => Math.Abs(m.Time - picked[0].Time) < 1e-6).ToList());
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        var at = e.GetPosition(this);
        (_pointer, _modifiers) = (at, e.KeyModifiers);
        if (_panning is { } pan) { Show(pan.From - (at.X - pan.X) / Math.Max(0.01, BeatPixels), _span); return; }
        if (_pressedKey is not null) { PressKey(PitchAt(at.Y)); return; }
        if (_erasing) { Erase(at); return; }
        if (_band is null && _drag is null) { Hover(at); return; }
        DragTo(at, e.KeyModifiers);
        _edge.Start();
    }

    /// <summary>A drag held at the edge of the view scrolls it, and goes on.</summary>
    private void AtEdge()
    {
        if (_drag is not { Moved: true } && _band is null) { _edge.Stop(); return; }
        double over = _pointer.X > Bounds.Width - 8 ? _pointer.X - Bounds.Width + 8 : _pointer.X < Keys + 8 && _from > 0 ? _pointer.X - Keys - 8 : 0;
        bool moved = false;
        if (over != 0)
        {
            double before = _from;
            Show(_from + Math.Clamp(over, -60, 60) / 4 / Math.Max(0.01, BeatPixels), _span);
            moved = _from != before;
        }
        if (Parent is ScrollViewer s && (_band is not null || _drag?.Mode == "move"))
        {
            double y = _pointer.Y - s.Offset.Y, down = y < 6 ? y - 6 : y > s.Viewport.Height - 6 ? y - s.Viewport.Height + 6 : 0;
            double to = Math.Clamp(s.Offset.Y + Math.Clamp(down, -40, 40) / 3, 0, Math.Max(0, Height - s.Viewport.Height));
            if (down != 0 && to != s.Offset.Y) { _pointer = _pointer.WithY(_pointer.Y + to - s.Offset.Y); s.Offset = new Vector(0, to); moved = true; }
        }
        if (moved) DragTo(_pointer, _modifiers);
    }

    private void DragTo(Point at, KeyModifiers modifiers)
    {
        if (Edited is not { } c) return;
        _free = modifiers.HasFlag(KeyModifiers.Alt);
        if (_band is { } b)
        {
            _band = b with { To = at };
            double t = T(at.X), t0 = Math.Min(b.Time, t), t1 = Math.Max(b.Time, t);
            int r0 = RowAt(Math.Min(b.Y, at.Y)), r1 = RowAt(Math.Max(b.Y, at.Y));
            _selected.Clear();
            _selected.UnionWith(b.Kept);
            for (int k = 0; k < c.Notes.Count; k++)
            {
                var n = c.Notes[k];
                if (_rowOf[n.Pitch] >= r0 && _rowOf[n.Pitch] <= r1 && c.Start + n.Time < t1 && c.Start + n.Time + n.Length > t0) _selected.Add(k);
            }
            Pointed?.Invoke($"{_selected.Count} note{(_selected.Count == 1 ? "" : "s")} selected");
            Selected();
            return;
        }
        if (_drag is not { } d) return;
        int rows = RowAt(at.Y) - d.Row;
        if (Math.Abs(at.X - d.Down.X) >= 4) d.Sideways = true;
        if (!d.Moved && !d.Sideways && (d.Mode != "move" || rows == 0)) return;
        var notes = c.Notes.ToList();
        if (!d.Moved)
        {
            if (!_placed) _store.Checkpoint();
            if (d.Mode == "move" && modifiers.HasFlag(KeyModifiers.Control))
            {
                // Ctrl+drag copies: the copies move, the originals stay.
                var copies = new Dictionary<int, MidiNote>();
                int anchorAt = d.Anchor;
                foreach (var (k, n) in d.Originals) { copies[notes.Count] = n; if (k == d.Anchor) anchorAt = notes.Count; notes.Add(n); }
                d = d with { Anchor = anchorAt, Originals = copies };
                _selected.Clear();
                foreach (int k in copies.Keys) _selected.Add(k);
            }
            d.Moved = true;
        }
        var anchor = d.Originals[d.Anchor];
        double shortest = Math.Min(Cell / 4, 0.02);
        if (d.Mode == "end")
        {
            double end = Math.Max(c.Start + anchor.Time + shortest, Snap(T(at.X)));
            // The next grid line when the nearest is the note's own start.
            if (!_free && _editing.Snap && end <= c.Start + anchor.Time + shortest) end = c.Start + anchor.Time + Cell;
            double longer = end - (c.Start + anchor.Time + anchor.Length);
            _lastLength = Math.Max(0.01, anchor.Length + longer);
            foreach (var (k, o) in d.Originals) notes[k] = o with { Length = Math.Max(0.01, o.Length + longer) };
        }
        else if (d.Mode == "start")
        {
            double later = Math.Min(Snap(T(at.X)) - c.Start - anchor.Time, anchor.Length - shortest);
            foreach (var (k, o) in d.Originals)
            {
                double by = Math.Min(later, o.Length - 0.01);
                notes[k] = o with { Time = o.Time + by, Length = o.Length - by };
            }
        }
        else
        {
            // Straight up or down leaves the time alone (a note off the grid stays where it is).
            double dt = d.Sideways ? Snap(T(at.X) - d.Grab) - (c.Start + anchor.Time) : 0;
            // By rows, so a folded roll moves to the next pitch in use; the selection keeps its shape at the keyboard's ends.
            int to = _pitches[Math.Clamp(_rowOf[anchor.Pitch] + rows, 0, _pitches.Length - 1)] - anchor.Pitch;
            to = Math.Clamp(to, -d.Originals.Values.Min(n => n.Pitch), 127 - d.Originals.Values.Max(n => n.Pitch));
            foreach (var (k, o) in d.Originals) notes[k] = o with { Time = o.Time + dt, Pitch = o.Pitch + to };
        }
        _drag = d;
        SetNotes(notes, false, save: false);
        var now = notes[d.Anchor];
        Pointed?.Invoke(Describe(now, c.Start));
        _hoverPitch = now.Pitch;
        if (now.Pitch != d.Pitch) { d.Pitch = now.Pitch; if (Hearing && d.Mode == "move") Hear([now]); }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        e.Pointer.Capture(null);
        Finish();
        Hover(e.GetPosition(this));
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        Finish();
    }

    private void Finish()
    {
        _edge.Stop();
        bool write = (_drag is { Moved: true } || _erased) && Edited is not null;
        _drag = null;
        _band = null;
        _panning = null;
        _pressedKey = null;
        _placed = _erasing = _erased = _free = false;
        if (write && Edited is { } c) SetNotes([.. c.Notes], false);      // written once, at the end of a drag
        InvalidateVisual();
    }

    // ---- Keys ----------------------------------------------------------------------------------

    /// <summary>The roll's keys (when it has the focus). Returns whether the key was used.</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (Edited is not { } c) return;
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control), shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var picked = _selected.Order().Select(k => c.Notes[k]).ToList();
        double Floor(double t) => Grid.TimeAt(Math.Floor(Grid.BeatPosition(t) * Division + 1e-6) / Division);
        double Ceiling(double t) => Grid.TimeAt(Math.Ceiling(Grid.BeatPosition(t) * Division - 1e-6) / Division);
        bool Copy()
        {
            if (picked.Count == 0) return false;
            double from = Floor(c.Start + picked.Min(n => n.Time)), to = Ceiling(c.Start + picked.Max(n => n.Time + n.Length));
            _clipboard = (picked.Select(n => n with { Time = c.Start + n.Time - from }).ToList(), Math.Max(Cell, to - from));
            return true;
        }
        void Add(List<MidiNote> added)
        {
            SetNotes([.. c.Notes, .. added], true);
            _selected.Clear();
            for (int k = 0; k < added.Count; k++) _selected.Add(c.Notes.Count + k);
            Selected();
            Reveal(added);
        }
        void Remove() { SetNotes(c.Notes.Where((_, k) => !_selected.Contains(k)).ToList(), true); _selected.Clear(); Selected(); }
        switch (e.Key)
        {
            case Key.A when ctrl: _selected.Clear(); for (int k = 0; k < c.Notes.Count; k++) _selected.Add(k); Selected(); break;
            case Key.Escape when _selected.Count > 0: _selected.Clear(); Selected(); break;
            case Key.U when ctrl: Quantise(); break;
            case Key.C when ctrl: Copy(); break;
            case Key.X when ctrl: if (Copy()) Remove(); break;
            case Key.Delete or Key.Back: if (_selected.Count > 0) Remove(); break;
            case Key.V when ctrl && _clipboard is { } clip:
            {
                double at = _marker ?? Math.Max(0, OnGridLine(PlayheadTime) - c.Start);
                _marker = at + clip.Span;
                Add(clip.Notes.Select(n => n with { Time = at + n.Time }).ToList());
                break;
            }
            case Key.D when ctrl:
            {
                if (!Copy() || _clipboard is not { } clip) break;
                double from = Floor(c.Start + picked.Min(n => n.Time)) - c.Start;
                Add(clip.Notes.Select(n => n with { Time = from + clip.Span + n.Time }).ToList());
                break;
            }
            case Key.Up or Key.Down or Key.Left or Key.Right when _selected.Count > 0:
            {
                int dir = e.Key is Key.Up or Key.Right ? 1 : -1;
                if (e.Key is Key.Up or Key.Down) Transpose(dir * (shift ? 12 : 1));
                else if (shift) Change(n => n with { Length = Math.Max(Math.Min(Cell / 4, n.Length), n.Length + dir * Cell) });
                else Change(n => n with { Time = n.Time + dir * Cell });
                if (Edited is { } now) Reveal(_selected.Select(k => now.Notes[k]).ToList());
                break;
            }
            default: return;
        }
        e.Handled = true;
        InvalidateVisual();
    }

    /// <summary>Notes changed by a key come into view when they left it.</summary>
    private void Reveal(List<MidiNote> notes)
    {
        if (Edited is not { } c || notes.Count == 0) return;
        double from = c.Start + notes.Min(n => n.Time), to = c.Start + notes.Max(n => n.Time + n.Length);
        if (from > End || to < Start || to > End && from > Start + (End - Start) * 0.5) Show(Grid.BeatPosition(from) - _span * 0.25, _span);
        if (Parent is not ScrollViewer s) return;
        double top = notes.Min(n => _rowOf[n.Pitch]) * Row, bottom = (notes.Max(n => _rowOf[n.Pitch]) + 1) * Row;
        if (top < s.Offset.Y && bottom - top < s.Viewport.Height) s.Offset = new Vector(0, Math.Max(0, top - Row));
        else if (bottom > s.Offset.Y + s.Viewport.Height && bottom - top < s.Viewport.Height) s.Offset = new Vector(0, bottom + Row - s.Viewport.Height);
    }
}
