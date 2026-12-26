using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace HSAssist.Desktop;

/// <summary>
/// Every key in the app, in one list (? or Help in the menu shows it). Each entry names, after its text, the pieces of
/// key-handling code that make it true (<see cref="Bound"/>): a test looks for every one of them in this folder's
/// sources, so a binding that is removed or renamed cannot stay in the list.
/// </summary>
public static class Shortcuts
{
    /// <param name="Keys">What is pressed.</param>
    /// <param name="What">What it does.</param>
    /// <param name="Bound">Code that handles it (the exact text, as it appears in the source).</param>
    public sealed record Entry(string Keys, string What, params string[] Bound);

    private static Entry E(string keys, string what, params string[] bound) => new(keys, what, bound);

    public static readonly (string Section, Entry[] Entries)[] Sections =
    [
        ("Playing", [
            E("Space", "Play or stop", "case Key.Space when _studio.Project is not null"),
            E("Ctrl+Space", "Play from the playhead and, when it stops, put the playhead back where it was", "comeBack: e.KeyModifiers == KeyModifiers.Control"),
            E("Home", "Back to the start", "case Key.Home when _studio.Project is not null"),
            E("Esc", "Clear the selection; with none, stop playing", "case Key.Escape when _studio.Project is not null && _studio.PlayingOrStarting", "case Avalonia.Input.Key.Escape: Editing.Select(null, null)"),
            E("O", "Metronome on or off", "case Key.O when !ctrl && _studio.Project is not null"),
            E("T", "Play slower at the song's own pitch, or at full speed again (the speed is picked beside the tempo, down to 50 %)", "case Key.T when e.KeyModifiers == KeyModifiers.None && _studio.Project is not null"),
            E("F", "Follow the playhead", "case Avalonia.Input.Key.F when !ctrl"),
            E("Ctrl+L", "Loop the selection (with none: loop on or off)", "case Avalonia.Input.Key.L when ctrl: Editing.LoopSelection"),
            E("Ctrl+Shift+L", "Select what the loop brace holds", "case Avalonia.Input.Key.L when ctrl && shift"),
            E("Arrows (after clicking the brace)", "Move the loop a grid cell (Left/Right) or its own length (Up/Down); Ctrl+Up/Down doubles or halves it", "Editing.NudgeLoop(dir, 0, 0)"),
        ]),
        ("Recording", [
            E("Rec, then a lane's number", "Arm a lane with its ● button, press Rec, play: the lane's number key records a hit (right-click the ● to pick another key); Ctrl+U quantises the take", "public bool TryRecord(KeyEventArgs e)", "Arm (records on {key}; right-click: change key)"),
        ]),
        ("Project", [
            E("Ctrl+O", "Projects", "case Key.O when ctrl: ShowOpenScreen()"),
            E("F2 / Delete (in the list of projects)", "Rename the selected project / move it to the Recycle Bin", "e.Key == Key.F2) _ = Rename(p)", "e.Key == Key.Delete) _ = Delete(p)"),
            E("Ctrl+S / Ctrl+Shift+S", "Save / save as a copy", "case Key.S when ctrl && shift: _ = SaveAs()", "case Key.S when ctrl: _studio.Save()"),
            E("Ctrl+Shift+R", "Export to osu!", "case Key.R when ctrl && shift: _ = ExportOsu()"),
            E("Ctrl+,", "Settings", "case Key.OemComma when ctrl: OpenSettings()"),
            E("Ctrl+Z / Ctrl+Y (Ctrl+Shift+Z)", "Undo / redo, whatever the last edit was", "case Key.Z when ctrl && !shift: Step(undo: true)", "case Key.Z when ctrl && shift: Step(undo: false)"),
            E("?", "This list", "case Key.OemQuestion when shift && !ctrl"),
        ]),
        ("View", [
            E("+ / -", "Zoom in / out", "case Avalonia.Input.Key.OemPlus or Avalonia.Input.Key.Add when !ctrl"),
            E("W / H", "The whole song in the width / every track in the height", "case Avalonia.Input.Key.W when !ctrl: _view.Fit()", "case Avalonia.Input.Key.H when !ctrl: FitHeights()"),
            E("Z / X", "Zoom to the selection, loop brace or section / back to the zoom before", "case Avalonia.Input.Key.Z when !ctrl: ZoomToSelection()", "case Avalonia.Input.Key.X when !ctrl"),
            E("Ctrl+wheel", "Zoom at the pointer", "e.KeyModifiers.HasFlag(KeyModifiers.Control)"),
            E("Shift+wheel (or sideways)", "Scroll the song; a plain wheel over the ruler scrolls it too, over the lanes it scrolls them", "e.KeyModifiers.HasFlag(KeyModifiers.Shift) || Math.Abs(e.Delta.X)"),
            E("Alt+wheel", "Height of the track under the pointer (or drag a head's bottom edge)", "// Alt+wheel: the height of the track under the pointer."),
            E("G", "Show or hide the stems' waveforms behind the lanes (the transport's waveform switch): each lane over its own stem, MIDI tracks over the song without drums", "case Avalonia.Input.Key.G when !ctrl"),
            E("Click on an automation point", "Delete it (drag: move it; Shift while dragging: in fine steps; double-click: hold its value until the next one; right-click: type its value)", "if (_pressed is null || _drag < 0) { EndDrag(); return; }", "PointEdits.Fine"),
            E("Ctrl+drag over automation", "Select the points there: they move, copy and delete together (Shift+drag draws a curve)", "PointEdits.Between(", "DeletePicked()"),
            E("A", "Show or hide the focused lane's (or Main's) automation row. While it shows, a knob turned in a plug-in's window comes up on it, and is recorded while the song plays", "case Avalonia.Input.Key.A when !ctrl"),
            E("Ctrl+Alt+B / Ctrl+F", "Show or hide the browser / search in it", "ctrl && alt && e.Key == Avalonia.Input.Key.B", "ctrl && !alt && e.Key == Avalonia.Input.Key.F"),
            E("Ctrl+Alt+3 / Ctrl+Alt+4", "Show the clip view / the device view (again: hide the detail view); View > Timing opens the project's timing", "e.Key is Avalonia.Input.Key.D3 or Avalonia.Input.Key.D4"),
            E("Tab", "Switch the detail view between clip and devices (closed: open it)", "IsViewTab(e) && _content.Content is ProjectView"),
            E("Ctrl+= / Ctrl+- / Ctrl+0", "Larger, smaller, 100 % UI size", "case Key.OemPlus or Key.Add when ctrl: StepScale(1)", "case Key.D0 or Key.NumPad0 when ctrl: Scale(1)"),
        ]),
        ("Lanes and tracks", [
            E("Ctrl+T", "New Sample lane (pick its sound)", "case Avalonia.Input.Key.T when ctrl: _ = NewLane()"),
            E("Ctrl+Shift+T", "New MIDI track", "case Avalonia.Input.Key.T when ctrl && shift"),
            E("Ctrl+R", "Rename the selected track", "case Avalonia.Input.Key.R when ctrl && !shift"),
            E("Q", "Use the browser's sample on the selected lane", "e.Key == Avalonia.Input.Key.Q && !ctrl"),
            E("Drag a track's head", "Move the track (or every selected one) up or down, audio and MIDI alike (one undo step)", "OnHeadsPressed"),
            E("Ctrl+click / Shift+click a head", "Select more tracks: one by one / everything up to it", "Editing.PickAlso(key)", "Editing.PickTo(key,"),
            E("Ctrl+G / Ctrl+Shift+G", "Group the selected tracks (audio and MIDI together) / ungroup", "case Avalonia.Input.Key.G when ctrl: GroupSelected()", "case Avalonia.Input.Key.G when ctrl && shift: UngroupSelected()"),
            E("S / 0 / C / U", "Solo / mute / arm / fold the selected tracks (again: back). While recording, a lane's own record key comes first", "case Avalonia.Input.Key.S when e.KeyModifiers == KeyModifiers.None: SoloSelected()", "case Avalonia.Input.Key.D0 or Avalonia.Input.Key.NumPad0 when e.KeyModifiers == KeyModifiers.None: MuteSelected()", "case Avalonia.Input.Key.C when e.KeyModifiers == KeyModifiers.None: ArmSelected()", "case Avalonia.Input.Key.U when e.KeyModifiers == KeyModifiers.None: FoldSelected()"),
            E("Click a lane's number / colour strip", "Track on or off (mute) / its colour", "\"Track on/off\""),
            E("Double-click a name", "Rename the track, or the group", "laneName.DoubleTapped"),
            E("Double-click a MIDI clip, or a head beside its name", "Open the detail view (Ctrl+Alt+3 or 4 closes it)", "editing.AskDetail(false)", "Editing.AskDetail(key"),
            E("Double-click a volume or pan box", "Back to its default", "if (e.ClickCount == 2) { TakeOver(); Set(_default)"),
        ]),
        ("Hits and time", [
            E("Click / drag on a lane", "Put the start point there / select time (across lanes)", "case HSAssist.Server.LaneClick.SetStart:"),
            E("Click a hit (Shift)", "Select it (extend the selection to it)", "case HSAssist.Server.LaneClick.Select:"),
            E("Drag a hit (Ctrl)", "Move it (copy it)"),
            E("B", "Draw mode on or off (the pencil in the top bar): draw hits on the lanes and notes in the piano roll", "case Avalonia.Input.Key.B when !ctrl"),
            E("Click / drag on a lane in Draw mode", "Add a hit / place one on every grid cell", "case HSAssist.Server.LaneClick.Add:"),
            E("Click or right-click a hit in Draw mode", "Delete it", "case HSAssist.Server.LaneClick.Remove:"),
            E("Ctrl+1 / 2 / 3 / 4 / 5", "Grid finer, coarser, triplets (1/3, 1/6, 1/12), snap on or off, follow the zoom", "Editing.GridKey(e.Key - Avalonia.Input.Key.D0)"),
            E("Ctrl+U", "Quantise the hits in the time selection (none: the focused lane, whole song); in the piano roll, the selected notes", "case Avalonia.Input.Key.U when ctrl: Quantise()", "case Key.U when ctrl:"),
            E("Ctrl+C / X / V", "Copy, cut, paste automation points, hits or a MIDI clip (hits at the selection, else at the start point); nothing selected: copy the curve that shows", "case Avalonia.Input.Key.C when ctrl: Say(Editing.Copy())", "case Avalonia.Input.Key.X when ctrl: Say(Editing.Cut())", "case Avalonia.Input.Key.V when ctrl: Say(Editing.Paste", "points.CopyPicked()", "points.CutPicked()", "Say(whole.CopyCurve())", "Say(PasteAutomation(Editing.SelectedLane))"),
            E("Ctrl+D", "Duplicate the points, hits or MIDI clip right after themselves (a clip with its automation); nothing selected: the track", "case Avalonia.Input.Key.D when ctrl:", "points.DuplicatePicked()", "Duplicate(store, trackId, clip.Id)"),
            E("Delete / Backspace", "Delete the hits in the selection, or the selected clip or notes; after a click on a track's head, the selected tracks (a group is ungrouped)", "case Avalonia.Input.Key.Delete or Avalonia.Input.Key.Back:"),
            E("Ctrl+A", "Select all", "case Avalonia.Input.Key.A when ctrl: Editing.SelectAll()"),
            E("Ctrl+E", "Split the selected MIDI clip at the start point (none selected: the section)", "case Avalonia.Input.Key.E when ctrl: SplitSection()", "case Avalonia.Input.Key.E when ctrl && clip is not null"),
            E("Alt+Left / Alt+Right", "Nudge the selected MIDI clip 5 ms (Shift: 1 ms; Ctrl+Alt: a grid step)", "e.KeyModifiers.HasFlag(KeyModifiers.Alt)"),
            E("Right-click a section", "Rename, split, merge, move its start"),
        ]),
        ("Piano roll", [
            E("Double-click", "Add a note; drag moves, Ctrl+drag copies", "e.ClickCount == 2"),
            E("Drag a note's end", "Change its length, from either end (Alt while dragging: off the grid)", "_free = e.KeyModifiers.HasFlag(KeyModifiers.Alt)"),
            E("Right-click / right-drag", "Erase notes", "if (props.IsRightButtonPressed) { _erasing = true;"),
            E("Middle-drag", "Move the view", "if (props.IsMiddleButtonPressed) { _panning"),
            E("Click a piano key", "Hear it (double-click: select its notes)", "_pressedKey"),
            E("Up / Down / Left / Right", "Move the selected notes a semitone (Shift: an octave) / a grid cell (Shift+Left, Shift+Right: shorter, longer)", "case Key.Up or Key.Down or Key.Left or Key.Right when _selected.Count > 0"),
            E("Ctrl+A / C / X / V / D", "Select all, copy, cut, paste, duplicate notes", "case Key.A when ctrl: _selected.Clear()", "case Key.C when ctrl: Copy()"),
            E("Drag the ruler", "Scroll sideways, zoom up and down (click: the start point; double-click: the whole clip)", "_roll.Fit(); return;"),
            E("Drag the clip's or the loop's end on the ruler", "Change its length", "KindAt(at)"),
        ]),
        ("Browser", [
            E("Enter (in the sample list)", "Use the sample on the selected lane, or open a folder; Esc ends an audition", "EnterUses(_samples, () =>"),
            E("Left / Right (in the sample list)", "Close / open a folder", "e.Key is Key.Left or Key.Right && _samples.SelectedItem is BrowserRow"),
        ]),
    ];

    /// <summary>Every entry, in order.</summary>
    public static IEnumerable<Entry> All => Sections.SelectMany(s => s.Entries);

    /// <summary>The names of keys that are words.</summary>
    private static readonly HashSet<string> KeyNames = ["Space", "Home", "Esc", "Tab", "Enter", "Delete", "Backspace", "Ctrl", "Shift", "Alt", "F2", "Up", "Down", "Left", "Right"];

    /// <summary>Whether a word of an entry is a key ("Ctrl+C", "F2", "/" between two), not text ("in the list").</summary>
    internal static bool IsKey(string word) =>
        word.Trim('(', ')', ',') is var w && (KeyNames.Contains(w) || w.Length == 1 && !char.IsLower(w[0]) || w.Contains('+') && w.Split('+').All(k => k.Length <= 1 || KeyNames.Contains(k)));

    /// <summary>An entry's keys, in the number font; what is said beside them in the app's own.</summary>
    private static TextBlock Keys(string keys)
    {
        var text = new TextBlock { Margin = new Thickness(0, 3), Foreground = Look.AccentBrush, TextWrapping = TextWrapping.Wrap };
        string[] words = keys.Split(' ');
        for (int i = 0; i < words.Length; i++)
        {
            var run = new Avalonia.Controls.Documents.Run(i + 1 < words.Length ? words[i] + " " : words[i]);
            if (IsKey(words[i])) run.FontFamily = Look.Mono;
            text.Inlines!.Add(run);
        }
        return text;
    }

    public static Task Show(Window owner) => Build().Scaled(owner).ShowDialog(owner);

    /// <summary>The dialog, not yet shown.</summary>
    internal static Window Build()
    {
        var list = new Grid { ColumnDefinitions = new ColumnDefinitions("190,*") };
        int row = 0;
        void Add(Control key, Control what)
        {
            list.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            Grid.SetRow(key, row);
            Grid.SetRow(what, row);
            Grid.SetColumn(what, 1);
            list.Children.Add(key);
            list.Children.Add(what);
            row++;
        }
        foreach (var (section, entries) in Sections)
        {
            var head = Look.Label(section, FontWeight.SemiBold);
            head.Margin = new Thickness(0, row == 0 ? 0 : 14, 0, 2);
            Grid.SetColumnSpan(head, 2);
            list.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            Grid.SetRow(head, row++);
            list.Children.Add(head);
            foreach (var entry in entries)
                Add(Keys(entry.Keys),
                    new TextBlock { Text = entry.What, Margin = new Thickness(8, 3), TextWrapping = TextWrapping.Wrap });
        }
        var dialog = new Window
        {
            Title = "Keyboard shortcuts", Width = 720, Height = 680, MinWidth = 480, MinHeight = 360, Background = Look.SurfaceBrush, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ScrollViewer
            {
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                Content = new Border { Padding = new Thickness(16), Child = list },
            },
        };
        DialogKeys.Attach(dialog);
        return dialog;
    }
}
