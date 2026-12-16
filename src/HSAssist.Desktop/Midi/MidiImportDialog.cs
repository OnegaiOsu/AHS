using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using HSAssist.Server;

namespace HSAssist.Desktop.Midi;

/// <summary>How a .mid comes in: split by channel, the drum channel as hits, and how it lines up with the song.</summary>
public static class MidiImportDialog
{
    public static async Task<MidiImportOptions?> Ask(Window owner, string file, MidiFileParts parts, IReadOnlySet<string> laneTypes)
    {
        MidiImportOptions? answer = null;
        var dialog = new Window
        {
            Title = $"Import {file}", SizeToContent = SizeToContent.WidthAndHeight, CanResize = false, Background = Look.SurfaceBrush,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var melodic = parts.Parts.Where(x => !x.Drums).ToList();
        var drums = parts.Parts.FirstOrDefault(x => x.Drums);
        var listing = string.Join("\n", parts.Parts.Select(x => $"Ch {x.Channel}  {x.Name}  ({x.Notes.Count} notes)"));
        var split = new RadioButton { GroupName = "tracks", Content = $"Split into {melodic.Count} tracks, one per channel", IsChecked = melodic.Count > 1, IsEnabled = melodic.Count > 1 };
        var together = new RadioButton { GroupName = "tracks", Content = "All on this track", IsChecked = melodic.Count <= 1 };
        int lanesFound = drums is null ? 0 : drums.Notes.Select(n => MidiImport.DrumType(n.Pitch)).Where(t => t is not null).Distinct().Count(t => laneTypes.Contains(t!) || t == "clap" && laneTypes.Contains("snare"));
        var drumHits = new CheckBox
        {
            Content = drums is null ? "No drum channel (10)" : $"Drums (channel 10) as hits on your lanes ({lanesFound} drum types have a lane)",
            IsChecked = drums is not null, IsEnabled = drums is not null,
        };
        var beats = new RadioButton { GroupName = "time", Content = "By beats on the song's grid (the file's tempo follows the song's)", IsChecked = true };
        var seconds = new RadioButton { GroupName = "time", Content = "By the file's own tempo (seconds)" };
        var barOne = new RadioButton { GroupName = "start", Content = "The file's bar 1 at the start point's bar", IsChecked = true };
        var firstNote = new RadioButton { GroupName = "start", Content = "The first note at the start point" };
        var ok = new Button { Content = "Import", Classes = { "primary" } };
        var cancel = new Button { Content = "Cancel" };
        ok.Click += (_, _) =>
        {
            answer = new MidiImportOptions(split.IsChecked == true, drumHits.IsChecked == true, beats.IsChecked == true, firstNote.IsChecked == true);
            dialog.Close();
        };
        cancel.Click += (_, _) => dialog.Close();
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(18), Spacing = 8, MinWidth = 420,
            Children =
            {
                Look.Label(file, 14),
                Look.Dim(listing, 12),
                Look.Label("Tracks", 13), split, together, drumHits,
                Look.Label("Time", 13), beats, seconds,
                Look.Label("Start", 13), barOne, firstNote,
                Look.Dim("Off afterwards? Alt+Left/Right nudges the selected clip 5 ms (Shift: 1 ms), Ctrl+Alt a grid step; Ctrl+U quantises.", 11),
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, ok } },
            },
        };
        await dialog.ShowDialog(owner);
        return answer;
    }
}
