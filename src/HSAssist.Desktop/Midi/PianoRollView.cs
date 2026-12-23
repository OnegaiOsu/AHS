using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using HSAssist.Core.Beats;
using HSAssist.Desktop.Timeline;
using HSAssist.Server;

namespace HSAssist.Desktop.Midi;

/// <summary>
/// A MIDI track's clip view, laid out as Live's: the clip's settings in a column on the left (two, side by side,
/// when the view is low), then the whole clip in a strip, the ruler with the clip's length and loop, the
/// notes, and their velocities. Its tools (draw, fold, hear, show all, the grid) sit in the detail view's title line.
/// </summary>
public sealed class PianoRollView : DockPanel
{
    public PianoRoll? Roll { get; private set; }
    /// <summary>The clip shown (the unattended check).</summary>
    public string? ClipId { get; }
    /// <summary>The tools for the detail view's title line, and what the pointer is on in words (null: no clip shows).</summary>
    public Control? Tools { get; private set; }
    public TextBlock? Readout { get; private set; }

    private const double Column = 212, LabelWidth = 52, Line = 20;
    private readonly StackPanel _sections = new();
    private readonly Border _column;
    private ClipOverview? _overview;
    private VelocityLane? _velocities;
    private readonly Studio _studio;
    private readonly MidiStore _store;
    private readonly string _track;

    /// <summary>A length in words, from its start: "56 bars", "1 bar", "2.25 bars".</summary>
    public static string Bars(BeatGrid grid, double start, double length) => InBars(BarsOf(grid, start, length));
    private static double BarsOf(BeatGrid grid, double start, double length) => (grid.BeatPosition(start + length) - grid.BeatPosition(start)) / grid.BeatsPerBar;
    private static double SecondsOf(BeatGrid grid, double start, double bars) => grid.TimeAt(grid.BeatPosition(start) + bars * grid.BeatsPerBar) - start;
    private static string InBars(double bars)
    {
        string n = Math.Round(bars, 2).ToString("0.##", CultureInfo.InvariantCulture);
        return $"{n} bar{(n == "1" ? "" : "s")}";
    }

    public PianoRollView(Studio studio, MidiStore store, Editing editing, string trackId, Func<double> startPoint, TimelinePanel? timeline = null)
    {
        (_studio, _store, _track) = (studio, store, trackId);
        var p = studio.Project!;
        var track = store.Track(trackId)!;
        var clip = store.SelectedClip is { } c && store.Selected?.Track == trackId ? c : null;
        ClipId = clip?.Id;
        var scroll = new ScrollViewer { Content = _sections, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _column = new Border { BorderBrush = Look.LineBrush, BorderThickness = new Thickness(0, 0, 1, 0), Child = scroll };
        SetDock(_column, Dock.Left);
        Children.Add(_column);

        var import = Small("Import", "Import a .mid file as a new clip", async () => await Import(startPoint, timeline));
        var export = Small("Export", "Save this track's notes as a .mid file", () =>
        {
            try { string file = MidiTracks.Export(p, trackId); studio.Say($"Saved {Path.GetFileName(file)}", info: true, reveal: file); }
            catch (InvalidOperationException e) { studio.Say(e.Message); }
        });
        var instrument = Chains.Read(p).Of(MidiStore.LaneOf(trackId)).Instrument;
        Control plays = instrument is null
            ? new TextBlock { Text = "None (pick one in Plug-ins)", FontSize = 11, Foreground = Look.FaintBrush, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis }
            : Small(instrument.Name, $"{instrument.Name}: open its window", async () =>
            {
                try { await Chains.OpenEditor(p, studio.Plugins, studio.Engine, MidiStore.LaneOf(trackId), instrument.Id); }
                catch (Exception e) when (e is InvalidOperationException or IOException or TimeoutException) { studio.Say(e.Message); }
            });
        if (clip is null)
        {
            _column.Width = Column;
            _sections.Children.Add(Section("Clip", null, Field("Plays", plays), Field("MIDI file", import, export)));
            Children.Add(new TextBlock
            {
                Text = (track.Clips?.Count ?? 0) == 0 ? "No clips yet. Double-click the track to make one." : "Click a clip on the track to edit its notes.",
                Foreground = Look.MutedBrush, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            });
            return;
        }

        var roll = Roll = new PianoRoll(studio, store, editing, trackId, clip.Id, timeline);
        Readout = new TextBlock { FontSize = 11, Foreground = Look.MutedBrush, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(12, 0) };
        void Say(string text) => Readout.Text = text;
        roll.Pointed += Say;
        MidiClip Now() => roll.Edited ?? clip;

        // ---- Clip ----
        var name = new TextBox { Classes = { "compact" }, Height = Line, Text = clip.Name ?? "", PlaceholderText = "Clip", FontWeight = FontWeight.SemiBold };
        ToolTip.SetTip(name, "The clip's name");
        void Rename()
        {
            string? to = name.Text?.Trim() is { Length: > 0 } typed ? typed : null;
            if (roll.Edited is not { } cl || to == cl.Name) return;
            store.Checkpoint();
            store.SetClip(trackId, cl with { Name = to });
        }
        name.LostFocus += (_, _) => Rename();
        name.KeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Enter or Key.Escape)) return;
            if (e.Key == Key.Escape) name.Text = Now().Name ?? "";
            e.Handled = true;
            roll.Focus();
        };
        var play = Small(Icons.Get("play", 11), "Play from the clip's start", () => studio.Play(Now().Start));
        play.Width = 28;
        DockPanel.SetDock(play, Dock.Right);
        var top = new DockPanel { HorizontalSpacing = 4, Children = { play, name } };
        double beat = 1.0 / p.Grid.BeatsPerBar;
        NumberField Length(string label, double value, string tip) => new(label, value, beat, 1024, 1, beat, InBars, $"{tip} (drag, wheel or type; Shift: a beat)") { Plain = v => Math.Round(v, 2).ToString("0.##", CultureInfo.InvariantCulture) };
        double Whole(MidiClip x) => BarsOf(p.Grid, x.Start, x.Length);
        var length = Length("Clip length", Whole(clip), "Length in bars");
        var loopOn = new ToggleButton { Content = "Loop", IsChecked = clip.Loop > 0, Height = Line, MinHeight = 0, Padding = new Thickness(0), FontSize = 11, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(loopOn, "Repeat the clip's first bars over its length");
        var loop = Length("Loop length", clip.Loop > 0 ? BarsOf(p.Grid, clip.Start, clip.Loop) : Whole(clip), "Loop length in bars");
        void SetLength(double bars, bool done) => roll.ChangeClip(was => was with { Length = SecondsOf(p.Grid, was.Start, bars) }, done);
        void SetLoop(double bars, bool done) => roll.ChangeClip(was => was with { Loop = Math.Min(was.Length, SecondsOf(p.Grid, was.Start, bars)) }, done);
        length.Changed += v => SetLength(v, false);
        length.Committed += v => SetLength(v, true);
        loop.Changed += v => SetLoop(v, false);
        loop.Committed += v => SetLoop(v, true);
        loopOn.Click += (_, _) => roll.ChangeClip(was => was with { Loop = was.Loop > 0 ? 0 : was.Length }, done: true);

        // ---- Notes ----
        var count = new TextBlock { FontSize = 11, Foreground = Look.FaintBrush, VerticalAlignment = VerticalAlignment.Center };
        var velocity = new NumberField("Velocity", 100, 1, 127, 1, 1, v => $"{Math.Round(v)}", "Velocity of the selected notes, or with none selected of the next note (drag, wheel or type)") { Bar = true };
        double? from = null;
        void SetVelocity(double v, bool done)
        {
            // Dragged: every selected note goes up or down by as much. Typed: they all get that one.
            from ??= Math.Round(roll.Velocities().High * 127);
            double by = (v - from.Value) / 127;
            if (velocity.IsTyped) roll.ChangeVelocities(_ => v / 127, done); else roll.ChangeVelocities(was => was + by, done);
            if (done) from = null;
        }
        velocity.Changed += v => SetVelocity(v, false);
        velocity.Committed += v => SetVelocity(v, true);
        var pitch = new Control[] { Small("−12", "Down an octave (Shift+Down)", () => roll.Transpose(-12)), Small("−1", "Down a semitone (Down)", () => roll.Transpose(-1)),
                                    Small("+1", "Up a semitone (Up)", () => roll.Transpose(1)), Small("+12", "Up an octave (Shift+Up)", () => roll.Transpose(12)) };
        var quantise = Small("Quantise", "Start the notes on the grid (Ctrl+U): the selected ones, or all", roll.Quantise);
        var legato = Small("Legato", "Hold each note until the next: the selected ones, or all", roll.Legato);

        // ---- Key and chords ----
        var root = Picker("Key", Scales.Roots, () => Scales.Of(editing.Key) is { } k ? Scales.Roots[k.Root] : null);
        var scale = Picker("Scale", Scales.Names, () => Scales.Of(editing.Key) is null ? Scales.None : editing.Key![(editing.Key!.IndexOf(' ') + 1)..]);
        var chord = Picker("Chord", Chords.Names, () => PianoRoll.Chord);
        var inversion = Picker("Inversion", Chords.Inversions, () => Chords.Inversions[Math.Clamp(PianoRoll.Inversion, 0, Chords.Inversions.Length - 1)]);
        var make = Small("Make chords", "Turn each selected note into this chord", roll.MakeChords);
        void ShowKey()
        {
            bool keyed = Scales.Of(editing.Key) is not null;
            root.Show(keyed ? Scales.Roots[Scales.Of(editing.Key)!.Value.Root] : "C", faint: !keyed, tip: "The key's root: its rows are tinted, the rows outside the key darkened");
            scale.Show(keyed ? editing.Key![(editing.Key!.IndexOf(' ') + 1)..] : Scales.None, faint: !keyed, tip: "The key's scale");
            bool chords = PianoRoll.Chord != Chords.Single;
            chord.Show(chords ? PianoRoll.Chord : "Single", tip: "What drawing a note places");
            inversion.IsEnabled = Chords.Size(PianoRoll.Chord) > 1;
            inversion.Show(Chords.Inversions[Math.Clamp(PianoRoll.Inversion, 0, Chords.Inversions.Length - 1)], faint: !inversion.IsEnabled, tip: "Which of the chord's notes is lowest");
            make.IsEnabled = chords && roll.SelectedCount > 0;
        }
        void SetKey(string newRoot, string newScale)
        {
            editing.Key = newScale == Scales.None ? null : $"{newRoot} {newScale}";
            timeline?.SaveView();
            ShowKey();
            roll.InvalidateVisual();
        }
        // A root picked while there is no key: a key, in major.
        root.Picked += i => SetKey(i.Text, scale.Text == Scales.None ? "Major" : scale.Text);
        scale.Picked += i => SetKey(root.Text, i.Text);
        chord.Picked += i => { PianoRoll.Chord = i.Text; ShowKey(); };
        inversion.Picked += i => { PianoRoll.Inversion = Math.Max(0, Array.IndexOf(Chords.Inversions, i.Text)); ShowKey(); };

        var keyLine = new Grid { ColumnDefinitions = new ColumnDefinitions("46,4,*"), Children = { root, scale } };
        Grid.SetColumn(scale, 2);
        _sections.Children.Add(new StackPanel { Children = { Section("Clip", null, top, Field("Plays", plays), Field("Length", length), Field(null, loopOn, loop), Field("MIDI file", import, export)) } });
        _sections.Children.Add(new StackPanel
        {
            Children =
            {
                Section("Notes", count, Field("Velocity", velocity), Field("Pitch", pitch), Field("Timing", quantise, legato)),
                Section("Key and chords", null, Field("Key", keyLine), Field("Chord", chord, inversion), Field(null, make)),
            },
        });

        // What shows follows the clip and the selection, whoever changed them (undo, the ruler's handles).
        void ShowClip()
        {
            if (roll.Edited is not { } cl) return;
            if (!name.IsFocused) name.Text = cl.Name ?? "";
            length.Show(BarsOf(p.Grid, cl.Start, cl.Length));
            loopOn.IsChecked = cl.Loop > 0;
            loop.IsEnabled = cl.Loop > 0;
            loop.Show(cl.Loop > 0 ? BarsOf(p.Grid, cl.Start, Math.Min(cl.Loop, cl.Length)) : BarsOf(p.Grid, cl.Start, cl.Length));
            count.Text = roll.SelectedCount > 0 ? $"{roll.SelectedCount} of {cl.Notes.Count} selected" : $"{cl.Notes.Count} note{(cl.Notes.Count == 1 ? "" : "s")}";
            var (low, high) = roll.Velocities();
            double l = Math.Round(low * 127), h = Math.Round(high * 127);
            velocity.Show(h, l != h ? $"{l}–{h}" : roll.SelectedCount == 0 ? $"{h} (next note)" : null, faint: roll.SelectedCount == 0);
            ShowKey();
        }
        roll.SelectionChanged += ShowClip;
        AttachedToVisualTree += (_, _) => store.Changed += ShowClip;
        DetachedFromVisualTree += (_, _) => store.Changed -= ShowClip;
        ShowClip();

        // ---- The right side ----
        _overview = new ClipOverview(studio, roll);
        var ruler = new ClipRuler(studio, roll, t => timeline?.SeekTo(t), Say);
        var head = new Border { BorderBrush = Look.LineStrongBrush, BorderThickness = new Thickness(0, 0, 0, 1), Child = new StackPanel { Children = { _overview, ruler } } };
        SetDock(head, Dock.Top);
        Children.Add(head);
        _velocities = new VelocityLane(roll, Say);
        var under = new Border { BorderBrush = Look.LineStrongBrush, BorderThickness = new Thickness(0, 1, 0, 0), Child = _velocities };
        SetDock(under, Dock.Bottom);
        Children.Add(under);
        var notes = new ScrollViewer { Content = roll, Background = Look.SunkenBrush, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Name = "PianoScroll" };
        Children.Add(notes);
        // Until the notes have been put in the middle there is no place to keep: several sizes can come before that.
        bool placed = false;
        notes.SizeChanged += (_, _) =>
        {
            if (notes.Bounds.Height <= 0) return;
            if (placed) { roll.Resized(); return; }
            Dispatcher.UIThread.Post(() => { placed = true; roll.CentreOnNotes(asLeft: true); }, DispatcherPriority.Loaded);
        };

        notes.ScrollChanged += (_, _) => { if (placed) roll.Remember(); };

        // ---- The tools ----
        var draw = Switch("draw", "Draw notes with a click (B)", editing.DrawMode);
        draw.Click += (_, _) => editing.DrawMode = draw.IsChecked == true;
        var fold = Switch("fold", "Fold: only the pitches this clip uses", roll.Fold);
        fold.Click += (_, _) => roll.Fold = fold.IsChecked == true;
        var hear = Switch("hear", "Hear notes as you edit them", PianoRoll.Hearing);
        hear.Click += (_, _) => PianoRoll.Hearing = hear.IsChecked == true;
        var fit = Small(Icons.Get("fit", 13), "Show the whole clip (double-click the ruler)", roll.Fit);
        fit.Width = 28;
        fit.HorizontalAlignment = HorizontalAlignment.Center;
        void ShowDraw() => draw.IsChecked = editing.DrawMode;
        AttachedToVisualTree += (_, _) => { editing.Changed += ShowDraw; ShowDraw(); };
        DetachedFromVisualTree += (_, _) => editing.Changed -= ShowDraw;
        Tools = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center,
            Children = { draw, fold, hear, fit, new Border { Width = 6 }, new GridBar(editing) },
        };
    }

    /// <summary>The settings stand in one column where they fit, or in two on a low view that is wide enough; the overview goes on a very low one.</summary>
    protected override Size MeasureOverride(Size available)
    {
        if (_overview is not null && _velocities is not null && double.IsFinite(available.Height))
        {
            bool two = available.Height < 330 && available.Width >= 900;
            _sections.Orientation = two ? Orientation.Horizontal : Orientation.Vertical;
            foreach (var s in _sections.Children) s.Width = Column;
            _column.Width = (two ? 2 * Column : Column) + 1;
            _overview.IsVisible = available.Height >= 170;
            _velocities.FitTo(available.Height);
        }
        return base.MeasureOverride(available);
    }

    private async Task Import(Func<double> startPoint, TimelinePanel? timeline)
    {
        if (TopLevel.GetTopLevel(this) is not { } top || _studio.Project is not { } p) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Import a .mid", FileTypeFilter = [new FilePickerFileType("MIDI") { Patterns = ["*.mid", "*.midi"] }] });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
        MidiFileParts parts;
        try { parts = MidiImport.Read(path); }
        catch (Exception e) when (e is FormatException or IOException or ArgumentException or InvalidDataException) { _studio.Say($"Could not read it as a MIDI file: {e.Message}"); return; }
        if (top is not Window owner || await MidiImportDialog.Ask(owner, Path.GetFileName(path), parts, p.Lanes.Select(l => l.Type).ToHashSet(StringComparer.OrdinalIgnoreCase)) is not { } options) return;
        try
        {
            var r = _store.Import(_track, path, Math.Max(0, startPoint()), options);
            _studio.Say($"Imported {Path.GetFileName(path)}: {r.Notes} notes on {r.Tracks} track{(r.Tracks == 1 ? "" : "s")}{(r.Hits > 0 ? $", {r.Hits} drum hits on your lanes" : "")}{(r.UnmatchedDrums.Count > 0 ? $" (no lane for drum notes {string.Join(", ", r.UnmatchedDrums)})" : "")}.", info: true);
            timeline?.Rebuild();
        }
        catch (InvalidOperationException e) { _studio.Say(e.Message); }
    }

    // ---- The column's pieces: every line 20 high, labels in one column, controls filling the rest ----

    private static StackPanel Section(string title, Control? right, params Control[] lines)
    {
        var heading = new DockPanel { Height = 16, Margin = new Thickness(0, 0, 0, 1) };
        if (right is not null) { DockPanel.SetDock(right, Dock.Right); heading.Children.Add(right); }
        heading.Children.Add(new TextBlock { Text = title, FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = Look.MutedBrush, VerticalAlignment = VerticalAlignment.Center });
        var section = new StackPanel { Spacing = 4, Margin = new Thickness(10, 5, 10, 3), Children = { heading } };
        section.Children.AddRange(lines);
        return section;
    }

    /// <summary>A line of the column: its label (null: none, the controls keep their place), then its controls side by side, equally wide.</summary>
    private static Grid Field(string? label, params Control[] controls)
    {
        var line = new Grid { Height = Line, ColumnSpacing = 4, ColumnDefinitions = [new ColumnDefinition(LabelWidth, GridUnitType.Pixel)] };
        if (label is not null) line.Children.Add(new TextBlock { Text = label, FontSize = 11, Foreground = Look.MutedBrush, VerticalAlignment = VerticalAlignment.Center });
        foreach (var c in controls)
        {
            line.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            Grid.SetColumn(c, line.ColumnDefinitions.Count - 1);
            line.Children.Add(c);
        }
        return line;
    }

    private static Button Small(object content, string tip, Action click)
    {
        if (content is string text) content = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis };
        var b = new Button { Content = content, Height = Line, MinHeight = 0, MinWidth = 0, Padding = new Thickness(4, 0), FontSize = 11, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(b, tip);
        b.Click += (_, _) => click();
        return b;
    }

    private static ToggleButton Switch(string icon, string tip, bool on)
    {
        var b = new ToggleButton { Content = Icons.Get(icon, 13), IsChecked = on, Width = 28, Height = Line, MinHeight = 0, Padding = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(b, tip);
        return b;
    }

    private static Chooser Picker(string name, IReadOnlyList<string> items, Func<string?> current) =>
        new(name) { Height = Line, Items = () => [.. items.Select(i => new ChooserItem(i, i, Current: i == current()))] };
}
