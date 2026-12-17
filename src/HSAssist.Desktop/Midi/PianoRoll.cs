using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using HSAssist.Core.Beats;
using HSAssist.Desktop.Timeline;
using HSAssist.Server;
using SkiaSharp;

namespace HSAssist.Desktop.Midi;

/// <summary>
/// The detail view of a MIDI track, laid out as Live's clip view: the clip's settings in a column on
/// the left (Clip: name, Play, length, loop; Notes: key, velocity, chord; Import and Export .mid; the
/// grid), the piano roll filling the rest, and the velocity lane under it. With no clip selected: how
/// to make one, and Import .mid.
/// </summary>
public sealed class PianoRollView : DockPanel
{
    public PianoRoll? Roll { get; private set; }
    /// <summary>The clip shown (the unattended check).</summary>
    public string? ClipId { get; }

    public PianoRollView(Studio studio, MidiStore store, Editing editing, string trackId, Func<double> startPoint, TimelinePanel? timeline = null)
    {
        var p = studio.Project!;
        var track = store.Track(trackId)!;
        var clip = store.SelectedClip is { } c && store.Selected?.Track == trackId ? c : null;
        ClipId = clip?.Id;
        // The settings column (scrolls when the detail view is short).
        var bar = new StackPanel { Spacing = 4, Margin = new Thickness(8, 2, 8, 8) };
        var column = new ScrollViewer { Content = bar, Width = 220, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var columnBox = new Border { BorderBrush = Look.LineBrush, BorderThickness = new Thickness(0, 0, 1, 0), Child = column };
        SetDock(columnBox, Dock.Left);
        Children.Add(columnBox);
        var import = new Button { Content = "Import .mid", Height = 24, MinHeight = 0, Padding = new Thickness(8, 0), FontSize = 12 };
        ToolTip.SetTip(import, "Import a .mid as a new clip");
        import.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not { } top) return;
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Import a .mid", FileTypeFilter = [new FilePickerFileType("MIDI") { Patterns = ["*.mid", "*.midi"] }] });
            if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
            MidiFileParts parts;
            try { parts = MidiImport.Read(path); }
            catch (Exception e) when (e is FormatException or IOException or ArgumentException or InvalidDataException) { studio.Say($"Could not read it as a MIDI file: {e.Message}"); return; }
            if (top is not Window owner || await MidiImportDialog.Ask(owner, Path.GetFileName(path), parts, p.Lanes.Select(l => l.Type).ToHashSet(StringComparer.OrdinalIgnoreCase)) is not { } options) return;
            try
            {
                var r = store.Import(trackId, path, Math.Max(0, startPoint()), options);
                studio.Say($"Imported {Path.GetFileName(path)}: {r.Notes} notes on {r.Tracks} track{(r.Tracks == 1 ? "" : "s")}{(r.Hits > 0 ? $", {r.Hits} drum hits on your lanes" : "")}{(r.UnmatchedDrums.Count > 0 ? $" (no lane for drum notes {string.Join(", ", r.UnmatchedDrums)})" : "")}.", info: true);
                timeline?.Rebuild();
            }
            catch (InvalidOperationException e) { studio.Say(e.Message); }
        };
        var export = new Button { Content = "Export .mid", Height = 24, MinHeight = 0, Padding = new Thickness(8, 0), FontSize = 12 };
        export.Click += (_, _) =>
        {
            try { string file = MidiTracks.Export(p, trackId); studio.Say($"Saved {Path.GetFileName(file)}", info: true, reveal: file); }
            catch (InvalidOperationException e) { studio.Say(e.Message); }
        };
        var instrument = Chains.Load(p).Of(MidiStore.LaneOf(trackId)).Instrument;
        var instrumentName = new TextBlock { Text = instrument?.Name ?? "No instrument: double-click one in Plug-ins", Foreground = Look.MutedBrush, FontSize = 11, TextWrapping = TextWrapping.Wrap };
        bar.Children.Add(instrumentName);
        var files = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { import, export } };
        if (clip is null)
        {
            bar.Children.Add(Look.Dim((track.Clips?.Count ?? 0) == 0 ? "No clips (double-click the track)" : "No clip selected", 11));
            bar.Children.Add(files);
            return;
        }
        var roll = new PianoRoll(studio, store, editing, trackId, clip.Id);
        Roll = roll;
        if (timeline is not null)
        {
            // The playhead moves with every display frame while playing (it only moved on edits before).
            roll.AttachedToVisualTree += (_, _) => timeline.PlayFrame += roll.ShowPlayhead;
            roll.DetachedFromVisualTree += (_, _) => timeline.PlayFrame -= roll.ShowPlayhead;
        }
        var clipName = new Button { Content = clip.Name ?? "Clip", FontWeight = FontWeight.SemiBold, Height = 24, MinHeight = 0, Padding = new Thickness(8, 0), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        ToolTip.SetTip(clipName, "Rename the clip");
        clipName.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not Window owner) return;
            var cl = store.SelectedClip ?? clip;
            if (await Prompt.Ask(owner, "Name of the clip", cl.Name ?? "Clip") is not { } name) return;
            store.Checkpoint();
            store.SetClip(trackId, cl with { Name = name.Trim().Length == 0 ? null : name.Trim() });
            clipName.Content = name.Trim().Length == 0 ? "Clip" : name.Trim();
        };
        int Bars(double seconds) => Math.Max(1, (int)Math.Round((p.Grid.BeatPosition(clip.Start + seconds) - p.Grid.BeatPosition(clip.Start)) / p.Grid.BeatsPerBar));
        double Seconds(int bars) => p.Grid.TimeAt(p.Grid.BeatPosition(clip.Start) + bars * p.Grid.BeatsPerBar) - clip.Start;
        var length = new NumericUpDown { Minimum = 1, Maximum = 256, Value = Bars(clip.Length), Width = 64, Height = 24, MinHeight = 0, ShowButtonSpinner = false, FormatString = "0", Classes = { "compact" } };
        length.ValueChanged += (_, _) => { store.Checkpoint(); store.SetClips(trackId, MidiStore.Place(track, (store.SelectedClip ?? clip) with { Length = Seconds((int)(length.Value ?? 1)) })); };
        var loop = new ToggleButton { Content = "Loop", IsChecked = clip.Loop > 0, Height = 24, MinHeight = 0, Padding = new Thickness(8, 0), FontSize = 12, Width = 52 };
        var loopBars = new NumericUpDown { Minimum = 1, Maximum = 64, Value = clip.Loop > 0 ? Bars(clip.Loop) : 1, Width = 64, Height = 24, MinHeight = 0, ShowButtonSpinner = false, IsEnabled = clip.Loop > 0, FormatString = "0", Classes = { "compact" } };
        ToolTip.SetTip(length, "Length in bars (wheel or arrow keys)");
        ToolTip.SetTip(loopBars, "Loop length in bars");
        loop.Click += (_, _) => { var cl = store.SelectedClip ?? clip; store.Checkpoint(); store.SetClip(trackId, cl with { Loop = cl.Loop > 0 ? 0 : cl.Length }); };
        loopBars.ValueChanged += (_, _) => { var cl = store.SelectedClip ?? clip; store.Checkpoint(); store.SetClip(trackId, cl with { Loop = Seconds((int)(loopBars.Value ?? 1)) }); };
        // The key: its notes' rows lit (the root's most), the rest dimmed; saved with the project's view.
        var (keyRoot, keyScale) = Scales.Of(editing.Key) is { } k0 ? (Scales.Roots[k0.Root], editing.Key![(editing.Key!.IndexOf(' ') + 1)..]) : ("C", Scales.None);
        var root = new ComboBox { ItemsSource = Scales.Roots, SelectedItem = keyRoot, Width = 56, Height = 24, Classes = { "compact" } };
        var scale = new ComboBox { ItemsSource = Scales.Names, SelectedItem = keyScale, Width = 92, Height = 24, Classes = { "compact" } };
        ToolTip.SetTip(root, "Key: its root");
        ToolTip.SetTip(scale, "Scale");
        void KeyPicked()
        {
            root.IsEnabled = scale.SelectedItem is string sc && sc != Scales.None;
            editing.Key = root.IsEnabled ? $"{root.SelectedItem} {scale.SelectedItem}" : null;
            timeline?.SaveView();
            roll.InvalidateVisual();
        }
        root.SelectionChanged += (_, _) => KeyPicked();
        scale.SelectionChanged += (_, _) => KeyPicked();
        root.IsEnabled = keyScale != Scales.None;
        var play = new Button { Content = Icons.Get("play", 12), Height = 24, MinHeight = 0, Padding = new Thickness(8, 0) };
        ToolTip.SetTip(play, "Play from the clip's start");
        play.Click += (_, _) => studio.Background(() => studio.Engine.Play(p, clip.Start, studio.Mix()), "Play");
        var velocity = new NumericUpDown { Minimum = 1, Maximum = 127, Width = 64, Height = 24, MinHeight = 0, ShowButtonSpinner = false, FormatString = "0", IsEnabled = false, Classes = { "compact" } };
        ToolTip.SetTip(velocity, "Velocity");
        roll.SelectionChanged += v => { velocity.IsEnabled = v is not null; if (v is { } x) velocity.Value = (decimal)Math.Round(x * 127); };
        velocity.ValueChanged += (_, _) => { if (velocity.IsEnabled && velocity.IsFocused) roll.SetVelocity((double)(velocity.Value ?? 100) / 127); };
        // The chord maker: drawing a note places the whole chord on it; "Make chord" turns the selected notes into chords.
        var chord = new ComboBox { ItemsSource = Chords.Names, SelectedIndex = Math.Max(0, Array.IndexOf(Chords.Names, PianoRoll.Chord)), Width = 96, Height = 24, Classes = { "compact" } };
        ToolTip.SetTip(chord, "Chord to draw");
        var inversion = new ComboBox { ItemsSource = Chords.Inversions, SelectedIndex = PianoRoll.Inversion, Width = 96, Height = 24, Classes = { "compact" } };
        ToolTip.SetTip(inversion, "Inversion");
        var make = new Button { Content = "Make chord", Height = 24, MinHeight = 0, Padding = new Thickness(8, 0), FontSize = 12 };
        ToolTip.SetTip(make, "Make chords from the selected notes");
        void Picked() { make.IsEnabled = PianoRoll.Chord != Chords.Single; inversion.IsEnabled = Chords.Size(PianoRoll.Chord) > 1; }
        chord.SelectionChanged += (_, _) => { if (chord.SelectedItem is string name) PianoRoll.Chord = name; Picked(); };
        inversion.SelectionChanged += (_, _) => PianoRoll.Inversion = Math.Max(0, inversion.SelectedIndex);
        make.Click += (_, _) => roll.MakeChords();
        Picked();
        // The column, as Live's clip view boxes: Clip, then Notes, then files and the grid.
        foreach (var x in new Control[]
                 {
                     Heading("Clip"), new DockPanel { Children = { Docked(play, Dock.Right), clipName } }, Field("Length", length), Field("", loop, loopBars),
                     Heading("Notes"), Field("Key", root, scale), Field("Velocity", velocity), Field("Chord", chord), Field("", inversion), Field("", make),
                     Heading("Files"), files, new GridBar(editing),
                 })
            bar.Children.Add(x);
        // The velocity lane under the roll (drag a stem; a selected note's stem moves the whole selection).
        var lane = new VelocityLane(roll);
        var laneBox = new Border { BorderBrush = Look.LineStrongBrush, BorderThickness = new Thickness(0, 1, 0, 0), Child = lane };
        SetDock(laneBox, Dock.Bottom);
        Children.Add(laneBox);
        Children.Add(new ScrollViewer { Content = roll, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Name = "PianoScroll" });
        AttachedToVisualTree += (_, _) => roll.CentreOnNotes();
    }

    private static TextBlock Heading(string text) => new() { Text = text.ToUpperInvariant(), FontSize = 10, Foreground = Look.FaintBrush, Margin = new Thickness(0, 6, 0, 0) };

    private static Control Docked(Control c, Dock dock) { DockPanel.SetDock(c, dock); c.Margin = new Thickness(4, 0, 0, 0); return c; }

    /// <summary>A labelled line of the column: the label (56 px), then its controls.</summary>
    private static StackPanel Field(string label, params Control[] controls)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        line.Children.Add(new TextBlock { Text = label, Width = 52, FontSize = 11, Foreground = Look.MutedBrush, VerticalAlignment = VerticalAlignment.Center });
        foreach (var c in controls) line.Children.Add(c);
        return line;
    }
}

/// <summary>
/// The piano roll's velocity lane (as Live's, under the notes): a stem per note in view, as tall as
/// its velocity. Drag a stem up or down to change it; a selected note's stem changes the whole selection.
/// </summary>
public sealed class VelocityLane : SkiaControl
{
    private readonly PianoRoll _roll;
    private int _dragging = -1;

    public VelocityLane(PianoRoll roll)
    {
        _roll = roll;
        Height = 52;
        Cursor = new Cursor(StandardCursorType.SizeNorthSouth);
        roll.ViewMoved += InvalidateVisual;
        ToolTip.SetTip(this, "Velocity: drag a stem");
    }

    protected override Action<SKCanvas, float, float>? Paint()
    {
        var stems = _roll.Stems();
        return (c, w, h) =>
        {
            c.Clear(Paints.Sunken);
            using var label = new SKPaint { Color = Paints.Muted, IsAntialias = true };
            using var keys = new SKPaint { Color = Paints.Surface };
            c.DrawRect(0, 0, PianoRoll.KeysWidth, h, keys);
            c.DrawText("Vel", 4, 14, Paints.Small, label);
            using var stem = new SKPaint();
            foreach (var s in stems)
            {
                float top = 4 + (float)((h - 6) * (1 - s.Velocity));
                stem.Color = s.Selected ? Paints.Accent : Paints.Midi.WithAlpha(s.Plays ? (byte)255 : (byte)90);
                c.DrawRect(s.X, top, 2, h - 2 - top, stem);
                c.DrawRect(s.X - 2, top, 6, 2, stem);
            }
        };
    }

    private double VelocityAt(double y) => Math.Clamp(1 - (y - 4) / Math.Max(1, Bounds.Height - 6), 1 / 127.0, 1);

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed) return;
        var near = _roll.Stems().Where(s => Math.Abs(s.X - point.Position.X) <= 6).OrderBy(s => Math.Abs(s.X - point.Position.X)).ToList();
        if (near.Count == 0) return;
        _dragging = near[0].Index;
        e.Pointer.Capture(this);
        _roll.SetNoteVelocity(_dragging, VelocityAt(point.Position.Y), checkpoint: true, save: false);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragging >= 0) _roll.SetNoteVelocity(_dragging, VelocityAt(e.GetPosition(this).Y), checkpoint: false, save: false);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragging < 0) return;
        _roll.SetNoteVelocity(_dragging, VelocityAt(e.GetPosition(this).Y), checkpoint: false, save: true);
        _dragging = -1;
        e.Pointer.Capture(null);
    }
}

/// <summary>
/// The piano roll: a row per pitch over the clip's bars. As in Live: click empty space to deselect
/// (and set the insert marker), drag over notes to select them, double-click to add a note (or click,
/// in Draw mode, B), drag a note to move the selection, Ctrl+drag to copy it, drag a note's right edge
/// to lengthen it, Shift+click adds to the selection, right-click deletes a note. Keys (when the roll
/// was clicked last): Ctrl+A/C/X/V/D, Delete, Up/Down (Shift: an octave), Left/Right a grid cell.
/// </summary>
public sealed class PianoRoll : SkiaControl
{
    private const float Keys = 34;
    /// <summary>A note row's height (Alt+wheel), kept for the session.</summary>
    private static float _row = 12;
    private static float Row => _row;
    private static readonly string[] Names = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];
    private static (List<MidiNote> Notes, double Span)? _clipboard;
    private readonly Studio _studio;
    private readonly MidiStore _store;
    private readonly Editing _editing;
    private readonly string _track, _clip;
    private int _bar, _bars;
    private readonly HashSet<int> _selected = [];
    private double? _marker;
    private (Point A, Point B)? _band;
    private (string Mode, int Anchor, double Grab, int Pitch, Dictionary<int, MidiNote> Originals, bool Moved, double DownX)? _drag;
    private double _lastLength, _lastVelocity = 0.8;
    /// <summary>The chord drawn (Chords.Names; "Note" for one note) and its inversion, kept for the session.</summary>
    public static string Chord = Chords.Single;
    public static int Inversion;

    public event Action<double?>? SelectionChanged;

    public PianoRoll(Studio studio, MidiStore store, Editing editing, string track, string clip)
    {
        _studio = studio;
        _store = store;
        _editing = editing;
        _track = track;
        _clip = clip;
        Height = 128 * Row;
        Focusable = true;
        Fit();
        store.Changed += InvalidateVisual;
    }

    private BeatGrid Grid => _studio.Project!.Grid;
    private MidiClip? Edited => _store.Clip(_track, _clip);
    private double Start => Grid.TimeAt(_bar * Grid.BeatsPerBar);
    private double End => Grid.TimeAt((_bar + _bars) * Grid.BeatsPerBar);
    /// <summary>
    /// The grid: the picked one (the grid bar), or with Auto the roll's own zoom (cells at least
    /// 14 px apart), so the arrangement's zoom does not decide the piano roll's lines.
    /// </summary>
    private int Division
    {
        get
        {
            if (_editing.FixedDivision > 0) return Math.Max(1, _editing.Division(Grid));
            double beatPx = (Bounds.Width - Keys) / Math.Max(1, _bars * Grid.BeatsPerBar);
            int d = 1;
            while (d < 16 && beatPx / (d * 2) >= 14) d *= 2;
            return _editing.Triplets ? Math.Max(1, d * 3 / 2) : d;
        }
    }
    private double Snap(double t) => Grid.TimeAt(Math.Round(Grid.BeatPosition(t) * Division) / Division);
    private double Cell => Grid.TimeAt(Grid.BeatPosition(Start) + 1.0 / Division) - Start;
    private double X(double t) => Keys + (t - Start) / (End - Start) * (Bounds.Width - Keys);
    private double T(double x) => Start + (x - Keys) / Math.Max(1, Bounds.Width - Keys) * (End - Start);
    private static int PitchAt(double y) => 127 - (int)Math.Floor(y / Row);

    public void Fit()
    {
        if (Edited is not { } c) return;
        _bar = (int)Math.Floor(Grid.BeatPosition(c.Start) / Grid.BeatsPerBar);
        _bars = Math.Clamp((int)Math.Ceiling(Grid.BeatPosition(c.Start + c.Length - 0.001) / Grid.BeatsPerBar) - _bar, 1, 64);
        InvalidateVisual();
    }
    public void Scroll(int direction) { _bar = Math.Max(0, _bar + direction * Math.Max(1, _bars / 2)); InvalidateVisual(); }

    /// <summary>
    /// The wheel as in the arrangement: Ctrl zooms (bars shown) around the pointer, Alt changes the
    /// note rows' height, Shift scrolls sideways; a plain wheel scrolls the notes up and down.
    /// </summary>
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        double dy = e.Delta.Y;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            double x = e.GetPosition(this).X, beatAt = Grid.BeatPosition(T(x)) / Grid.BeatsPerBar;
            int bars = Math.Clamp((int)Math.Round(_bars * (dy > 0 ? 0.8 : 1.25)) + (dy > 0 ? 0 : 1), 1, 64);
            if (bars == _bars && dy > 0) bars = Math.Max(1, _bars - 1);
            double fraction = (x - Keys) / Math.Max(1, Bounds.Width - Keys);
            _bars = bars;
            _bar = Math.Max(0, (int)Math.Round(beatAt - fraction * _bars));
            InvalidateVisual();
            e.Handled = true;
        }
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            double y = e.GetPosition(this).Y;
            int pitch = PitchAt(y);
            _row = Math.Clamp(_row + (dy > 0 ? 2 : -2), 6, 32);
            Height = 128 * Row;
            if (Parent is ScrollViewer scroll)          // the pitch under the pointer stays there
                scroll.Offset = new Vector(scroll.Offset.X, Math.Max(0, (127 - pitch) * Row - (y - scroll.Offset.Y)));
            InvalidateVisual();
            e.Handled = true;
        }
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) || Math.Abs(e.Delta.X) > Math.Abs(dy))
        {
            double d = Math.Abs(e.Delta.X) > Math.Abs(dy) ? e.Delta.X : dy;
            _bar = Math.Max(0, _bar + (d > 0 ? -1 : 1));
            InvalidateVisual();
            e.Handled = true;
        }
        else base.OnPointerWheelChanged(e);
    }
    public void ZoomBars(double factor) { _bars = Math.Clamp((int)Math.Round(_bars * factor), 1, 64); InvalidateVisual(); }

    public void CentreOnNotes()
    {
        if (Parent is not ScrollViewer scroll || Edited is not { } c) return;
        double centre = c.Notes.Count > 0 ? (c.Notes.Min(n => n.Pitch) + c.Notes.Max(n => n.Pitch)) / 2.0 : 60;
        scroll.Offset = new Vector(0, Math.Max(0, (127 - centre) * Row - scroll.Viewport.Height / 2));
    }

    private void SetNotes(List<MidiNote> notes, bool checkpoint, bool save = true)
    {
        if (Edited is not { } c) return;
        if (checkpoint) _store.Checkpoint();
        _store.SetClip(_track, c with { Notes = notes }, save);
    }

    /// <summary>The keyboard's width on the left of the roll (the velocity lane lines up with it).</summary>
    public const float KeysWidth = Keys;

    /// <summary>The bars shown, the width or the notes changed: the velocity lane draws again.</summary>
    public event Action? ViewMoved;
    private (int Bar, int Bars, double Width, int Version) _shown;

    /// <summary>The notes in view as velocity stems: index, x in the roll, velocity, selected, inside what plays.</summary>
    public List<(int Index, float X, double Velocity, bool Selected, bool Plays)> Stems()
    {
        var stems = new List<(int, float, double, bool, bool)>();
        if (Edited is not { } c || _studio.Project is null || Bounds.Width <= Keys) return stems;
        double playsTo = c.Loop > 0 ? Math.Min(c.Loop, c.Length) : c.Length;
        for (int i = 0; i < c.Notes.Count; i++)
        {
            var n = c.Notes[i];
            double t = c.Start + n.Time;
            if (t < Start || t > End) continue;
            stems.Add((i, (float)X(t), n.Velocity, _selected.Contains(i), n.Time >= 0 && n.Time < playsTo));
        }
        return stems;
    }

    /// <summary>A note's velocity (the velocity lane): with the note selected, every selected note's.</summary>
    public void SetNoteVelocity(int index, double v, bool checkpoint, bool save)
    {
        if (Edited is not { } c || index < 0 || index >= c.Notes.Count) return;
        _lastVelocity = v;
        bool all = _selected.Contains(index);
        SetNotes(c.Notes.Select((n, i) => i == index || (all && _selected.Contains(i)) ? n with { Velocity = v } : n).ToList(), checkpoint, save);
        if (all || _selected.Count == 0) Selected();
    }

    public void SetVelocity(double v)
    {
        if (Edited is not { } c || _selected.Count == 0) return;
        _lastVelocity = v;
        SetNotes(c.Notes.Select((n, i) => _selected.Contains(i) ? n with { Velocity = v } : n).ToList(), true);
    }

    private void Selected()
    {
        SelectionChanged?.Invoke(_selected.Count > 0 && Edited is { } c ? c.Notes[_selected.First()].Velocity : null);
        ViewMoved?.Invoke();
    }

    protected override Action<SKCanvas, float, float>? Paint()
    {
        if (Edited is not { } clip || _studio.Project is null) return null;
        var shown = (_bar, _bars, Bounds.Width, _store.Version);
        if (shown != _shown) { _shown = shown; Avalonia.Threading.Dispatcher.UIThread.Post(() => ViewMoved?.Invoke()); }
        var grid = Grid;
        double start = Start, end = End;
        int division = Division;
        var notes = clip.Notes.ToList();
        var passes = MidiStore.Played(clip).Where(x => x.Pass > 0).Select(x => x.Note).ToList();
        var selected = _selected.ToHashSet();
        var marker = _marker;
        var band = _band;
        double playhead = _playheadTime ?? _studio.Status?.Position ?? 0;
        return (c, w, h) =>
        {
            float X(double t) => (float)(Keys + (t - start) / (end - start) * (w - Keys));
            // Rows: white and black keys' rows; with a key shown, the root's rows tinted, rows out of the key darkest.
            using var white = new SKPaint { Color = Paints.Sk(Look.KeyIn) };
            using var black = new SKPaint { Color = Paints.Sk(Look.KeyInBlack) };
            using var keyWhite = new SKPaint { Color = Paints.Sk(Look.KeyboardWhite) };
            using var keyBlack = new SKPaint { Color = Paints.Sk(Look.KeyboardBlack) };
            using var line = new SKPaint { Color = Paints.Line };
            using var label = new SKPaint { Color = Paints.OnLane, IsAntialias = true };
            using var rootRow = new SKPaint { Color = Paints.Sk(Look.KeyRoot) };
            using var outKey = new SKPaint { Color = Paints.Sk(Look.KeyOut) };
            using var keyMark = new SKPaint { Color = Paints.LineStrong };
            using var rootMark = new SKPaint { Color = Paints.Accent };
            string? key = _editing.Key;
            bool keyed = Scales.Of(key) is not null;
            for (int pitch = 0; pitch < 128; pitch++)
            {
                float y = (127 - pitch) * Row;
                bool isBlack = (pitch % 12) is 1 or 3 or 6 or 8 or 10;
                c.DrawRect(Keys, y, w - Keys, Row, isBlack ? black : white);
                c.DrawRect(0, y, Keys - 2, Row - 1, isBlack ? keyBlack : keyWhite);
                if (keyed)
                {
                    // The root: its row tinted and an accent mark on the key; in the key: a grey mark; out of it: the darkest row.
                    if (Scales.IsRoot(key, pitch)) { c.DrawRect(Keys, y, w - Keys, Row, rootRow); c.DrawRect(Keys - 6, y + 1, 4, Row - 2, rootMark); }
                    else if (Scales.InKey(key, pitch)) c.DrawRect(Keys - 6, y + 1, 4, Row - 2, keyMark);
                    else c.DrawRect(Keys, y, w - Keys, Row, outKey);
                }
                if (pitch % 12 == 0) { c.DrawText($"{Names[0]}{pitch / 12 - 1}", 3, y + Row - 3, Paints.Small, label); c.DrawRect(Keys, y + Row - 1, w - Keys, 1, line); }
            }
            c.Save();
            c.ClipRect(new SKRect(Keys, 0, w, h));
            c.Translate(Keys, 0);
            Paints.Grid(c, grid, start, (w - Keys) / (end - start), w - Keys, h, division);
            c.Restore();
            // Outside the clip, or past its loop, is shaded: notes there do not play.
            double playsTo = clip.Loop > 0 ? Math.Min(clip.Loop, clip.Length) : clip.Length;
            using var shade = new SKPaint { Color = Paints.Bg.WithAlpha(150) };
            c.DrawRect(Keys, 0, Math.Max(0, X(clip.Start) - Keys), h, shade);
            c.DrawRect(X(clip.Start + playsTo), 0, w, h, shade);
            using var accent = new SKPaint { Color = Paints.Accent };
            if (clip.Loop > 0) c.DrawRect(X(clip.Start), 0, X(clip.Start + playsTo) - X(clip.Start), 3, accent);
            using var passing = new SKPaint { Color = Paints.Midi.WithAlpha(60) };
            foreach (var n in passes) c.DrawRect(X(n.Time), (127 - n.Pitch) * Row + 1, Math.Max(3, X(n.Time + n.Length) - X(n.Time) - 1), Row - 2, passing);
            using var fill = new SKPaint();
            using var outline = new SKPaint { Color = Paints.Accent, Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f };
            for (int i = 0; i < notes.Count; i++)
            {
                var n = notes[i];
                double t = clip.Start + n.Time;
                if (t + n.Length < start || t > end) continue;
                float x0 = X(t), x1 = X(t + n.Length), y = (127 - n.Pitch) * Row;
                bool plays = n.Time >= 0 && n.Time < playsTo;
                fill.Color = Paints.Midi.WithAlpha((byte)(255 * (plays ? 1 : 0.35) * (0.35 + 0.65 * n.Velocity)));
                c.DrawRect(x0, y + 1, Math.Max(3, x1 - x0 - 1), Row - 2, fill);
                if (selected.Contains(i)) c.DrawRect(x0 + 0.5f, y + 0.5f, Math.Max(3, x1 - x0 - 1), Row - 1, outline);
            }
            if (marker is { } m) { using var mk = new SKPaint { Color = Paints.Ink }; c.DrawRect(X(clip.Start + m), 0, 1, h, mk); }
            if (band is { } b)
            {
                using var dash = new SKPaint { Color = Paints.Ink, Style = SKPaintStyle.Stroke, StrokeWidth = 1, PathEffect = SKPathEffect.CreateDash([3, 3], 0) };
                c.DrawRect((float)Math.Min(b.A.X, b.B.X), (float)Math.Min(b.A.Y, b.B.Y), (float)Math.Abs(b.B.X - b.A.X), (float)Math.Abs(b.B.Y - b.A.Y), dash);
            }
            float px = X(playhead);
            if (px >= Keys && px <= w) { using var ph = new SKPaint { Color = Paints.Ink }; c.DrawRect(px, 0, 1, h, ph); }
        };
    }

    private double? _playheadTime;

    /// <summary>Every display frame while playing: where the playhead is now.</summary>
    public void ShowPlayhead(double time)
    {
        _playheadTime = time;
        if (time >= Start - 0.5 && time <= End + 0.5) InvalidateVisual();
    }

    private int NoteAt(Point at)
    {
        if (Edited is not { } c) return -1;
        int pitch = PitchAt(at.Y);
        return c.Notes.FindIndex(n => n.Pitch == pitch && at.X >= X(c.Start + n.Time) - 1 && at.X <= X(c.Start + n.Time + n.Length) + 1);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (Edited is not { } c) return;
        Focus();
        var at = e.GetPosition(this);
        var props = e.GetCurrentPoint(this).Properties;
        e.Handled = true;
        if (at.X < Keys) return;
        int i = NoteAt(at);
        if (props.IsRightButtonPressed)
        {
            if (i >= 0) { SetNotes(c.Notes.Where((_, k) => k != i).ToList(), true); _selected.Clear(); Selected(); }
            return;
        }
        if (!props.IsLeftButtonPressed) return;
        e.Pointer.Capture(this);
        if (i >= 0)
        {
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) { if (!_selected.Remove(i)) _selected.Add(i); Selected(); InvalidateVisual(); return; }
            if (!_selected.Contains(i)) { _selected.Clear(); _selected.Add(i); Selected(); }
            var n = c.Notes[i];
            _lastLength = n.Length;
            _lastVelocity = n.Velocity;
            bool nearEnd = X(c.Start + n.Time + n.Length) - at.X <= 6;
            _drag = (nearEnd ? "resize" : "move", i, T(at.X) - (c.Start + n.Time), PitchAt(at.Y), _selected.ToDictionary(k => k, k => c.Notes[k]), false, at.X);
            InvalidateVisual();
            return;
        }
        if (_editing.DrawMode || e.ClickCount == 2) { AddNote(at); return; }
        _marker = Snap(T(at.X)) - c.Start;
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Shift)) { _selected.Clear(); Selected(); }
        _band = (at, at);
        InvalidateVisual();
    }

    private void AddNote(Point at)
    {
        if (Edited is not { } c) return;
        double t = T(at.X), s = Snap(t);
        double time = Math.Max(0, s <= t ? s : Snap(t - Cell)) - c.Start;
        int pitch = Math.Clamp(PitchAt(at.Y), 0, 127);
        var originals = PlaceChord(time, pitch);
        // Dragging on lengthens every note of the chord together.
        _drag = ("resize", originals.Keys.Min(), 0, pitch, originals, true, at.X);
    }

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
        Hear(added);
        return originals;
    }

    /// <summary>Selects notes by index (the checks).</summary>
    public void SelectNotes(IEnumerable<int> indices)
    {
        _selected.Clear();
        foreach (int k in indices) _selected.Add(k);
        Selected();
        InvalidateVisual();
    }

    /// <summary>Notes heard on the track's instrument at once (a chord as it is drawn or made).</summary>
    private void Hear(List<MidiNote> notes)
    {
        if (_studio.Project is not { } p || notes.Count == 0) return;
        int[] pitches = [.. notes.Select(n => n.Pitch)];
        double velocity = notes.Max(n => n.Velocity), seconds = Math.Clamp(notes.Max(n => n.Length), 0.15, 1.5);
        _studio.HearNotes(() => _studio.Engine.PreviewNotes(p, MidiStore.LaneOf(_track), pitches, velocity, seconds));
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
        InvalidateVisual();
        if (picked.Count > 0) Hear(made.Where(m => Math.Abs(m.Time - picked[0].Time) < 1e-6).ToList());
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (Edited is not { } c) return;
        var at = e.GetPosition(this);
        if (_band is { } b)
        {
            _band = (b.A, at);
            double t0 = T(Math.Min(b.A.X, at.X)), t1 = T(Math.Max(b.A.X, at.X));
            int p1 = PitchAt(Math.Min(b.A.Y, at.Y)), p0 = PitchAt(Math.Max(b.A.Y, at.Y));
            _selected.Clear();
            for (int k = 0; k < c.Notes.Count; k++)
            {
                var n = c.Notes[k];
                if (n.Pitch >= p0 && n.Pitch <= p1 && c.Start + n.Time < t1 && c.Start + n.Time + n.Length > t0) _selected.Add(k);
            }
            Selected();
            InvalidateVisual();
            return;
        }
        if (_drag is not { } d) return;
        if (!d.Moved && Math.Abs(at.X - d.DownX) < 3) return;
        var notes = c.Notes.ToList();
        var originals = d.Originals;
        int anchorIndex = d.Anchor;
        if (!d.Moved)
        {
            _store.Checkpoint();
            if (d.Mode == "move" && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                // Ctrl+drag copies: the copies move, the originals stay.
                var copies = new Dictionary<int, MidiNote>();
                foreach (var (k, n) in originals) { copies[notes.Count] = n; if (k == anchorIndex) anchorIndex = notes.Count; notes.Add(n); }
                originals = copies;
                _selected.Clear();
                foreach (int k in copies.Keys) _selected.Add(k);
            }
        }
        var anchor = originals[anchorIndex];
        if (d.Mode == "resize")
        {
            double newEnd = Math.Max(c.Start + anchor.Time + Cell / 4, Snap(T(at.X)));
            double dl = newEnd - (c.Start + anchor.Time + anchor.Length);
            _lastLength = Math.Max(0.01, anchor.Length + dl);
            foreach (var (k, o) in originals) notes[k] = notes[k] with { Length = Math.Max(0.01, o.Length + dl) };
        }
        else
        {
            double dt = Snap(T(at.X) - d.Grab) - (c.Start + anchor.Time);
            int dp = PitchAt(at.Y) - d.Pitch;
            foreach (var (k, o) in originals) notes[k] = notes[k] with { Time = o.Time + dt, Pitch = Math.Clamp(o.Pitch + dp, 0, 127) };
        }
        _drag = d with { Anchor = anchorIndex, Originals = originals, Moved = true };
        SetNotes(notes, false, save: false);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        e.Pointer.Capture(null);
        if (_drag is { Moved: true } && Edited is { } c) SetNotes([.. c.Notes], false);      // written once, at the end of a drag
        _drag = null;
        _band = null;
        InvalidateVisual();
    }

    /// <summary>The roll's keys (when it has the focus). Returns whether the key was used.</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (Edited is not { } c) return;
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control), shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var picked = _selected.Order().Select(k => c.Notes[k]).ToList();
        bool Copy()
        {
            if (picked.Count == 0) return false;
            double from = Grid.TimeAt(Math.Floor(Grid.BeatPosition(c.Start + picked.Min(n => n.Time)) * Division) / Division);
            double to = Grid.TimeAt(Math.Ceiling(Grid.BeatPosition(c.Start + picked.Max(n => n.Time + n.Length)) * Division) / Division);
            _clipboard = (picked.Select(n => n with { Time = c.Start + n.Time - from }).ToList(), Math.Max(Cell, to - from));
            return true;
        }
        void Add(List<MidiNote> added)
        {
            SetNotes([.. c.Notes, .. added], true);
            _selected.Clear();
            for (int k = 0; k < added.Count; k++) _selected.Add(c.Notes.Count + k);
            Selected();
        }
        switch (e.Key)
        {
            case Key.A when ctrl: _selected.Clear(); for (int k = 0; k < c.Notes.Count; k++) _selected.Add(k); Selected(); break;
            case Key.U when ctrl:
            {
                // Quantise (Live's Ctrl+U): the selected notes' starts, or every note's, onto the grid.
                int moved = 0;
                SetNotes(c.Notes.Select((n, k) =>
                {
                    if (_selected.Count > 0 && !_selected.Contains(k)) return n;
                    double t = Snap(c.Start + n.Time) - c.Start;
                    if (Math.Abs(t - n.Time) > 0.0005) moved++;
                    return n with { Time = Math.Max(0, t) };
                }).ToList(), true);
                _studio.Say($"Quantised: {moved} note{(moved == 1 ? "" : "s")} moved onto the grid.", info: true);
                break;
            }
            case Key.C when ctrl: Copy(); break;
            case Key.X when ctrl: if (Copy()) { SetNotes(c.Notes.Where((_, k) => !_selected.Contains(k)).ToList(), true); _selected.Clear(); } break;
            case Key.Delete or Key.Back: if (_selected.Count > 0) { SetNotes(c.Notes.Where((_, k) => !_selected.Contains(k)).ToList(), true); _selected.Clear(); } break;
            case Key.V when ctrl && _clipboard is { } clip:
            {
                double at = _marker ?? Math.Max(0, Snap(_studio.Status?.Position ?? 0) - c.Start);
                Add(clip.Notes.Select(n => n with { Time = at + n.Time }).ToList());
                _marker = at + clip.Span;
                break;
            }
            case Key.D when ctrl:
            {
                if (!Copy() || _clipboard is not { } clip) break;
                double from = Grid.TimeAt(Math.Floor(Grid.BeatPosition(c.Start + picked.Min(n => n.Time)) * Division) / Division) - c.Start;
                Add(clip.Notes.Select(n => n with { Time = from + clip.Span + n.Time }).ToList());
                break;
            }
            case Key.Up or Key.Down or Key.Left or Key.Right when _selected.Count > 0:
            {
                int dp = e.Key == Key.Up ? (shift ? 12 : 1) : e.Key == Key.Down ? (shift ? -12 : -1) : 0;
                double dt = e.Key == Key.Right ? Cell : e.Key == Key.Left ? -Cell : 0;
                SetNotes(c.Notes.Select((n, k) => _selected.Contains(k) ? n with { Pitch = Math.Clamp(n.Pitch + dp, 0, 127), Time = n.Time + dt } : n).ToList(), true);
                break;
            }
            default: return;
        }
        e.Handled = true;
        InvalidateVisual();
    }
}
