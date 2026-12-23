using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using HSAssist.Server;

namespace HSAssist.Desktop.Midi;

/// <summary>How a .mid comes in: split by channel, the drum channel as hits, and how it lines up with the song.</summary>
public static class MidiImportDialog
{
    /// <summary>Asks for a .mid and how it comes in, and puts it on <paramref name="track"/> (null: a new MIDI track) at <paramref name="at"/>.</summary>
    public static async Task Run(Window owner, Studio studio, string? track, double at, Timeline.TimelinePanel? timeline)
    {
        if (studio.Project is not { } p) return;
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Import MIDI", FileTypeFilter = [new FilePickerFileType("MIDI") { Patterns = ["*.mid", "*.midi"] }] });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
        MidiFileParts parts;
        try { parts = MidiImport.Read(path); }
        catch (Exception e) when (e is FormatException or IOException or ArgumentException or InvalidDataException) { studio.Say($"Could not read it as a MIDI file: {e.Message}"); return; }
        if (await Ask(owner, Path.GetFileName(path), parts, p.Lanes.Select(l => l.Type).ToHashSet(StringComparer.OrdinalIgnoreCase)) is not { } options) return;
        Put(studio, track, path, at, options, timeline);
    }

    /// <summary>The import itself: one undo step, with the new track when it needed one.</summary>
    internal static void Put(Studio studio, string? track, string path, double at, MidiImportOptions options, Timeline.TimelinePanel? timeline)
    {
        try
        {
            studio.History.Join(() =>
            {
                string onto = track ?? studio.Midi.Add().Id;
                var r = studio.Midi.Import(onto, path, Math.Max(0, at), options);
                if (track is null && timeline is not null) timeline.Editing.SelectedLane = MidiStore.LaneOf(onto);
                studio.Say($"Imported {Path.GetFileName(path)}: {r.Notes} notes on {r.Tracks} track{(r.Tracks == 1 ? "" : "s")}{(r.Hits > 0 ? $", {r.Hits} drum hits on your lanes" : "")}{(r.UnmatchedDrums.Count > 0 ? $" (no lane for drum notes {string.Join(", ", r.UnmatchedDrums)})" : "")}.", info: true);
            });
            timeline?.Rebuild();
        }
        catch (InvalidOperationException e) { studio.Say(e.Message); }
    }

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
        var split = new RadioButton { GroupName = "tracks", Content = $"One track per channel ({melodic.Count})", IsChecked = melodic.Count > 1, IsEnabled = melodic.Count > 1 };
        var together = new RadioButton { GroupName = "tracks", Content = "All on one track", IsChecked = melodic.Count <= 1 };
        int lanesFound = drums is null ? 0 : drums.Notes.Select(n => MidiImport.DrumType(n.Pitch)).Where(t => t is not null).Distinct().Count(t => laneTypes.Contains(t!) || t == "clap" && laneTypes.Contains("snare"));
        var drumHits = new CheckBox
        {
            Content = drums is null ? "No drum channel" : $"Drums (ch 10) onto drum lanes ({lanesFound} matched)",
            IsChecked = drums is not null, IsEnabled = drums is not null,
        };
        var beats = new RadioButton { GroupName = "time", Content = "Beats on the song's grid", IsChecked = true };
        var seconds = new RadioButton { GroupName = "time", Content = "The file's tempo" };
        var barOne = new RadioButton { GroupName = "start", Content = "Bar 1 at the start point's bar", IsChecked = true };
        var firstNote = new RadioButton { GroupName = "start", Content = "First note at the start point" };
        var ok = new Button { Content = "Import", Classes = { "primary" } };
        var cancel = new Button { Content = "Cancel" };
        ok.Click += (_, _) =>
        {
            answer = new MidiImportOptions(split.IsChecked == true, drumHits.IsChecked == true, beats.IsChecked == true, firstNote.IsChecked == true);
            dialog.Close();
        };
        cancel.Click += (_, _) => dialog.Close();
        DialogKeys.Attach(dialog, enter: ok);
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
                Look.Dim("Nudge later: Alt+Left/Right (5 ms), Ctrl+U quantises", 11),
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, ok } },
            },
        };
        await dialog.Scaled(owner).ShowDialog(owner);
        return answer;
    }
}
