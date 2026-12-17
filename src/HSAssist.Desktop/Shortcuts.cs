using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace HSAssist.Desktop;

/// <summary>Every key in the app, in one list (? or the menu shows it).</summary>
public static class Shortcuts
{
    public static readonly (string Keys, string What)[] All =
    [
        ("Space", "Play or stop"), ("Home", "To the start"),
        ("O", "Metronome"), ("F", "Follow the playhead"), ("+ - 0", "Zoom in, out, whole song"), ("Ctrl+wheel", "Zoom at the pointer"),
        ("Shift+wheel", "Scroll the song"), ("Ctrl+Z / Ctrl+Y", "Undo / redo (a MIDI track's own while one is selected)"),
        ("Ctrl+S / Ctrl+Shift+S", "Save / save as a copy"), ("Ctrl+Shift+R", "Export to osu!"), ("Ctrl+,", "Settings"), ("Ctrl+O", "Projects"),
        ("Ctrl+T / Ctrl+Shift+T", "New lane (pick its sound) / new MIDI track"),
        ("Click / drag (lane)", "Add a hit / select time (across lanes)"), ("Click a hit, right-click", "Remove it"), ("Drag a hit (Ctrl)", "Move it (copy it)"),
        ("B", "Draw mode: a drag places a hit on every grid cell (also in the piano roll)"),
        ("Ctrl+C / X / V / D", "Copy, cut, paste (at the selection, else the start point), duplicate after itself"),
        ("Delete", "Delete the hits in the selection (or the selected clip or notes)"), ("Ctrl+A / Esc", "Select all / clear the selection"),
        ("Ctrl+L", "Loop the selection (with none: loop on or off)"), ("Ctrl+Shift+L", "Select what the loop brace holds"),
        ("Arrows (after clicking the brace)", "Move the loop: a grid cell, its length; Ctrl+Up/Down double or halve it"),
        ("Ctrl+1 / 2 / 3 / 4 / 5", "Grid narrower, wider, triplets, snap on or off, follow the zoom"),
        ("Ctrl+E", "Split the selected MIDI clip at the start point (none selected: the section)"), ("Ctrl+R", "Rename the selected lane"),
        ("Z / X", "Zoom to the selection, loop brace or section / back"), ("Esc", "Clear the selection; with none, stop"),
        ("Ctrl+Alt+B / 3 / 4", "Show or hide the browser, the clip view, the device view"), ("Ctrl+= / Ctrl+- / Ctrl+0", "Larger, smaller, 100 % UI"),
        ("Right-click a section", "Rename, split, merge, move its start"),
        ("G", "Show or hide ghost hits (the transport's Ghosts switch; suggested where a bar you filled repeats in the stems)"), ("Drag a lane's head", "Move the lane up or down (one undo step)"), ("Click / right-click a ghost", "Accept it / dismiss it (right-click its badge: the whole run)"),
        ("Enter / Ctrl+Enter", "Accept the ghosts in the selection / every ghost on the focused lane"),
        ("Ctrl+U", "Quantise the hits in the time selection (none: the focused lane, whole song)"), ("Alt+wheel", "Height of the track under the pointer (or drag a head's bottom edge)"),
        ("Click a lane's number / colour strip", "Track on or off (mute) / its colour"), ("A", "The focused lane's (or Main's) automation row"), ("Tab", "Clip or device view"),
        ("Q", "Use the browser's sample on the selected lane"), ("T (timing view)", "Tap along to sync the tempo"),
        ("Piano roll", "Double-click adds a note, drag moves, Ctrl+drag copies, Up/Down a semitone (Shift: an octave), Left/Right a grid cell"),
    ];

    public static Task Show(Window owner)
    {
        var list = new Grid { ColumnDefinitions = new ColumnDefinitions("220,*") };
        int row = 0;
        foreach (var (keys, what) in All)
        {
            list.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var k = new TextBlock { Text = keys, FontFamily = Look.Mono, FontSize = 12, Margin = new Thickness(0, 3), Foreground = Look.AccentBrush };
            var w = new TextBlock { Text = what, FontSize = 12, Margin = new Thickness(8, 3), TextWrapping = TextWrapping.Wrap };
            Grid.SetRow(k, row);
            Grid.SetRow(w, row);
            Grid.SetColumn(w, 1);
            list.Children.Add(k);
            list.Children.Add(w);
            row++;
        }
        var dialog = new Window
        {
            Title = "Keyboard shortcuts", Width = 720, Height = 680, MinWidth = 480, MinHeight = 360, Background = Look.SurfaceBrush, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ScrollViewer { Content = new Border { Padding = new Thickness(16), Child = list } },
        };
        return dialog.ShowDialog(owner);
    }
}
