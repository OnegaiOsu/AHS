using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AHS.Desktop;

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
            E("Ctrl+Space", "Play, then return to where you started", "comeBack: e.KeyModifiers == KeyModifiers.Control"),
            E("Home", "Back to the start", "case Key.Home when _studio.Project is not null"),
            E("Esc", "Clear the selection, or stop", "case Key.Escape when _studio.Project is not null && _studio.PlayingOrStarting", "case Avalonia.Input.Key.Escape: Editing.Select(null, null)"),
            E("O", "Metronome on or off", "case Key.O when !ctrl && _studio.Project is not null"),
            E("T", "Slower playback on or off", "case Key.T when e.KeyModifiers == KeyModifiers.None && _studio.Project is not null"),
            E("F", "Follow the playhead", "case Avalonia.Input.Key.F when !ctrl"),
            E("Ctrl+L", "Loop the selection, or loop on or off", "case Avalonia.Input.Key.L when ctrl: Editing.LoopSelection"),
            E("Ctrl+Shift+L", "Select the loop", "case Avalonia.Input.Key.L when ctrl && shift"),
            E("Arrows (after clicking the brace)", "Move the loop (Ctrl+Up/Down: double or halve it)", "Editing.NudgeLoop(dir, 0, 0)"),
        ]),
        ("Recording", [
            E("Rec, then a lane's number", "Record a hit on an armed lane (right-click ●: another key)", "public bool TryRecord(KeyEventArgs e)", "Arm (records on {key}; right-click: change key)"),
        ]),
        ("Project", [
            E("Ctrl+O", "Projects", "case Key.O when ctrl: ShowOpenScreen()"),
            E("F2 / Delete (in the list of projects)", "Rename / delete the project", "e.Key == Key.F2) Act(Rename)", "e.Key == Key.Delete) Act(Delete)"),
            E("Ctrl+S / Ctrl+Shift+S", "Save / save as a copy", "case Key.S when ctrl && shift: _studio.Start(SaveAs)", "case Key.S when ctrl: _studio.Save()"),
            E("Ctrl+Shift+R", "Export to osu!", "case Key.R when ctrl && shift: _studio.Start(ExportOsu)"),
            E("Ctrl+,", "Settings", "case Key.OemComma when ctrl: OpenSettings()"),
            E("Ctrl+Z / Ctrl+Y (Ctrl+Shift+Z)", "Undo / redo", "case Key.Z when ctrl && !shift: Step(undo: true)", "case Key.Z when ctrl && shift: Step(undo: false)"),
            E("?", "This list", "case Key.OemQuestion when shift && !ctrl"),
        ]),
        ("View", [
            E("+ / -", "Zoom in / out", "case Avalonia.Input.Key.OemPlus or Avalonia.Input.Key.Add when !ctrl"),
            E("W / H", "Fit the song / fit the tracks", "case Avalonia.Input.Key.W when !ctrl: _view.Fit()", "case Avalonia.Input.Key.H when !ctrl: FitHeights()"),
            E("Z / X", "Zoom to the selection / zoom back", "case Avalonia.Input.Key.Z when !ctrl: ZoomToSelection()", "case Avalonia.Input.Key.X when !ctrl"),
            E("Ctrl+wheel", "Zoom at the pointer", "e.KeyModifiers.HasFlag(KeyModifiers.Control)"),
            E("Shift+wheel (or sideways)", "Scroll the song", "e.KeyModifiers.HasFlag(KeyModifiers.Shift) || Math.Abs(e.Delta.X)"),
            E("Alt+wheel", "Track height", "// Alt+wheel: the height of the track under the pointer."),
            E("G", "Stem waveforms on or off", "case Avalonia.Input.Key.G when !ctrl"),
            E("Click on an automation point", "Delete it (drag: move, double-click: hold, right-click: type)", "if (_pressed is null || _drag < 0) { EndDrag(); return; }", "PointEdits.Fine"),
            E("Ctrl+drag over automation", "Select points (Shift+drag: draw a curve)", "PointEdits.Between(", "DeletePicked()"),
            E("A", "Automation row on or off", "case Avalonia.Input.Key.A when !ctrl"),
            E("Ctrl+Alt+B / Ctrl+F", "Browser on or off / search", "ctrl && alt && e.Key == Avalonia.Input.Key.B", "ctrl && !alt && e.Key == Avalonia.Input.Key.F"),
            E("Ctrl+Alt+3 / Ctrl+Alt+4", "Clip view / device view (again: hide)", "e.Key is Avalonia.Input.Key.D3 or Avalonia.Input.Key.D4"),
            E("Tab", "Switch between clip and device view", "IsViewTab(e) && _content.Content is ProjectView"),
            E("Ctrl+= / Ctrl+- / Ctrl+0", "Larger, smaller, 100 % UI size", "case Key.OemPlus or Key.Add when ctrl: StepScale(1)", "case Key.D0 or Key.NumPad0 when ctrl: Scale(1)"),
        ]),
        ("Lanes and tracks", [
            E("Ctrl+T", "New Sample lane", "case Avalonia.Input.Key.T when ctrl: _studio.Start(NewLane)"),
            E("Ctrl+Shift+T", "New MIDI track", "case Avalonia.Input.Key.T when ctrl && shift"),
            E("Ctrl+R", "Rename the selected track", "case Avalonia.Input.Key.R when ctrl && !shift"),
            E("Q", "Use the browser's sample", "e.Key == Avalonia.Input.Key.Q && !ctrl"),
            E("Drag a track's head", "Move the selected tracks", "OnHeadsPressed"),
            E("Ctrl+click / Shift+click a head", "Select one more / select up to here", "Editing.PickAlso(key)", "Editing.PickTo(key,"),
            E("Ctrl+G / Ctrl+Shift+G", "Group / ungroup the selected tracks", "case Avalonia.Input.Key.G when ctrl: GroupSelected()", "case Avalonia.Input.Key.G when ctrl && shift: UngroupSelected()"),
            E("S / 0 / C / U", "Solo / mute / arm / fold the selected tracks", "case Avalonia.Input.Key.S when e.KeyModifiers == KeyModifiers.None: SoloSelected()", "case Avalonia.Input.Key.D0 or Avalonia.Input.Key.NumPad0 when e.KeyModifiers == KeyModifiers.None: MuteSelected()", "case Avalonia.Input.Key.C when e.KeyModifiers == KeyModifiers.None: ArmSelected()", "case Avalonia.Input.Key.U when e.KeyModifiers == KeyModifiers.None: FoldSelected()"),
            E("Click a lane's number / colour strip", "Mute / pick a colour", "\"Track on/off\""),
            E("Double-click a name", "Rename", "laneName.DoubleTapped"),
            E("Double-click a MIDI clip, or a head beside its name", "Open the detail view", "editing.AskDetail(false)", "Editing.AskDetail(key"),
            E("Double-click a volume or pan box", "Back to its default", "if (e.ClickCount == 2) { TakeOver(); Set(_default)"),
        ]),
        ("Hits and time", [
            E("Click / drag on a lane", "Set the start point / select time", "case AHS.Server.LaneClick.SetStart:"),
            E("Click a hit (Shift)", "Select it (extend to it)", "case AHS.Server.LaneClick.Select:"),
            E("Drag a hit (Ctrl)", "Move it (copy it)"),
            E("Ctrl+click / Shift+click a MIDI clip", "Select one more / select up to here", "store.PickAlso(trackId", "store.PickTo(trackId"),
            E("Drag a MIDI clip (Ctrl)", "Move the selected clips (copy them)", "move: !ctrl"),
            E("B", "Draw mode on or off", "case Avalonia.Input.Key.B when !ctrl"),
            E("Click / drag on a lane in Draw mode", "Add a hit / fill the grid", "case AHS.Server.LaneClick.Add:"),
            E("Click or right-click a hit in Draw mode", "Delete it", "case AHS.Server.LaneClick.Remove:"),
            E("Ctrl+1 / 2 / 3 / 4 / 5", "Grid: finer / coarser / triplets / snap / auto", "Editing.GridKey(e.Key - Avalonia.Input.Key.D0)"),
            E("Ctrl+U", "Quantise the selection, or the lane", "case Avalonia.Input.Key.U when ctrl: Quantise()", "case Key.U when ctrl:"),
            E("Ctrl+C / X / V", "Copy / cut / paste hits, clips or automation", "case Avalonia.Input.Key.C when ctrl: Say(Editing.Copy())", "case Avalonia.Input.Key.X when ctrl: Say(Editing.Cut())", "case Avalonia.Input.Key.V when ctrl: Say(Editing.Paste", "points.CopyPicked()", "points.CutPicked()", "Say(whole.CopyCurve())", "Say(PasteAutomation(Editing.SelectedLane))"),
            E("Ctrl+D", "Duplicate the selection, or the track", "case Avalonia.Input.Key.D when ctrl:", "points.DuplicatePicked()", "return Duplicate(store)"),
            E("Delete / Backspace", "Delete the selection, or the selected tracks", "case Avalonia.Input.Key.Delete or Avalonia.Input.Key.Back:"),
            E("Ctrl+A", "Select all", "case Avalonia.Input.Key.A when ctrl: Editing.SelectAll()"),
            E("Ctrl+E", "Split the clip or section at the start point", "case Avalonia.Input.Key.E when ctrl: SplitSection()", "case Avalonia.Input.Key.E when ctrl && clip is not null"),
            E("Alt+Left / Alt+Right", "Nudge the selected clips 5 ms (Shift: 1 ms, Ctrl+Alt: a grid step)", "e.KeyModifiers.HasFlag(KeyModifiers.Alt)"),
            E("Right-click a section", "Rename, split, merge, move its start"),
        ]),
        ("Piano roll", [
            E("Double-click", "Add a note (drag: move, Ctrl+drag: copy)", "e.ClickCount == 2"),
            E("Drag a note's end", "Change its length (Alt: off the grid)", "_free = e.KeyModifiers.HasFlag(KeyModifiers.Alt)"),
            E("Right-click / right-drag", "Erase notes", "if (props.IsRightButtonPressed) { _erasing = true;"),
            E("Middle-drag", "Move the view", "if (props.IsMiddleButtonPressed) { _panning"),
            E("Click a piano key", "Hear it (double-click: select its notes)", "_pressedKey"),
            E("Up / Down / Left / Right", "Move the notes (Shift+Up/Down: an octave, Shift+Left/Right: length)", "case Key.Up or Key.Down or Key.Left or Key.Right when _selected.Count > 0"),
            E("Ctrl+A / C / X / V / D", "Select all, copy, cut, paste, duplicate notes", "case Key.A when ctrl: _selected.Clear()", "case Key.C when ctrl: Copy()"),
            E("Drag the ruler", "Scroll and zoom (double-click: whole clip)", "_roll.Fit(); return;"),
            E("Drag the clip's or the loop's end on the ruler", "Change its length", "KindAt(at)"),
        ]),
        ("Browser", [
            E("Enter (in the sample list)", "Use the sample, or open the folder", "EnterUses(_samples, () =>"),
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
        var text = new TextBlock { Margin = new Thickness(0, 3), Foreground = Look.AccentTextBrush, TextWrapping = TextWrapping.Wrap };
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
