using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using AHS.Server;

namespace AHS.Desktop.Midi;

/// <summary>How a .mid comes in: which of its tracks, which of them hold drums, and how it lines up with the song.</summary>
public static class MidiImportDialog
{
    /// <summary>Asks for a .mid and how it comes in, and puts it on <paramref name="track"/> (null: new MIDI tracks) at <paramref name="at"/>.</summary>
    public static async Task Run(Window owner, Studio studio, string? track, double at, Timeline.TimelinePanel? timeline)
    {
        if (studio.Project is not { } p) return;
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Import MIDI", FileTypeFilter = [new FilePickerFileType("MIDI") { Patterns = ["*.mid", "*.midi"] }] });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
        if (await Read(studio, path) is not { } parts) return;
        if (parts.Parts.Count == 0) { studio.Say("The MIDI file has no notes.", info: true); return; }
        MidiImportOptions? options = null;
        if (studio.Project != p) return;
        await Ask(Path.GetFileName(path), parts, p.Lanes.Select(l => l.Type).ToHashSet(StringComparer.OrdinalIgnoreCase), o => options = o).Scaled(owner).ShowDialog(owner);
        if (options is not null) Put(studio, track, path, at, options, timeline);
    }

    /// <summary>
    /// A .mid that was dropped, at the bar it was dropped on. With one track in it nothing is asked: its notes go together on
    /// <paramref name="track"/>, or on a new MIDI track, whatever channels they are on (a guitar has one for each string).
    /// </summary>
    internal static async Task Dropped(Window owner, Studio studio, string? track, string path, double at, Timeline.TimelinePanel? timeline)
    {
        if (studio.Project is not { } p || await Read(studio, path) is not { } parts) return;
        if (parts.Parts.Count == 0) { studio.Say("The MIDI file has no notes.", info: true); return; }
        if (studio.Project != p) return;
        MidiImportOptions? options = null;
        if (parts.Parts.DistinctBy(x => x.Track).Count() == 1 && (track is not null || !parts.Parts.Any(x => x.Drums))) options = new(Split: false, Drums: new HashSet<int>());
        else
        {
            owner.Activate();
            await Ask(Path.GetFileName(path), parts, p.Lanes.Select(l => l.Type).ToHashSet(StringComparer.OrdinalIgnoreCase), o => options = o, "the drop point").Scaled(owner).ShowDialog(owner);
        }
        if (options is not null && studio.Project == p) Put(studio, track, path, at, options, timeline);
    }

    /// <summary>Reads a .mid beside the window. Null: it can't be read, and that was said.</summary>
    internal static async Task<MidiFileParts?> Read(Studio studio, string path)
    {
        try { return await Task.Run(() => MidiImport.Read(path)); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { studio.Say(NotRead(path, e)); return null; }
    }
    private static string NotRead(string path, Exception e) => $"{Path.GetFileName(path)} can't be read. {e.Message}";

    /// <summary>The import itself: one undo step, with the new tracks when it needed some.</summary>
    internal static void Put(Studio studio, string? track, string path, double at, MidiImportOptions options, Timeline.TimelinePanel? timeline)
    {
        try
        {
            studio.History.Join(() =>
            {
                var (r, onto) = studio.Midi.Import(track, path, Math.Max(0, at), options);
                if (track is null && onto is not null && timeline is not null) timeline.Editing.SelectedLane = MidiStore.LaneOf(onto);
                string done = string.Join(" and ", new[]
                {
                    r.Tracks > 0 ? $"{r.Notes} notes on {r.Tracks} track{(r.Tracks == 1 ? "" : "s")}" : null,
                    r.Hits > 0 || r.Tracks == 0 ? $"{r.Hits} drum hits on your Sample lanes" : null,
                }.OfType<string>());
                studio.Say($"Imported {Path.GetFileName(path)}: {done}{(r.UnmatchedDrums.Count > 0 ? $" (no lane for drum notes {string.Join(", ", r.UnmatchedDrums)})" : "")}.", info: true);
            });
            timeline?.Rebuild();
        }
        catch (InvalidOperationException e) { studio.Say(e.Message); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { studio.Say(NotRead(path, e)); }
    }

    /// <summary>The window that asks; <paramref name="import"/> gets the answer when it is not cancelled.</summary>
    internal static Window Ask(string file, MidiFileParts parts, IReadOnlySet<string> laneTypes, Action<MidiImportOptions> import, string place = "the start point")
    {
        var dialog = new Window
        {
            Title = $"Import {file}", SizeToContent = SizeToContent.WidthAndHeight, CanResize = false, Background = Look.SurfaceBrush,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var ok = new Button { Content = "Import", Classes = { "primary" } };
        var cancel = new Button { Content = "Cancel" };
        var split = new RadioButton { GroupName = "tracks" };
        var together = new RadioButton { GroupName = "tracks", Content = "All on one MIDI track" };
        var matched = Look.Dim("");
        var all = new CheckBox { MinHeight = 0 };

        // A line for each track of the file (for each channel of it, where it has several).
        var ticks = new List<(CheckBox In, CheckBox Drums)>();
        var rows = new StackPanel { Spacing = 0 };
        var columns = new ColumnDefinitions("*,60,80,70");
        const double line = 26;
        var tight = new Thickness(0, -3);       // a tick box takes 32
        bool scrolls = parts.Parts.Count > 11;
        static void Put(Grid row, int column, Control what) { Grid.SetColumn(what, column); what.VerticalAlignment = VerticalAlignment.Center; row.Children.Add(what); }
        foreach (var part in parts.Parts)
        {
            var name = new CheckBox { Content = new TextBlock { Text = part.Name, TextTrimming = TextTrimming.CharacterEllipsis }, IsChecked = true, Margin = tight, MinHeight = 0 };
            var drums = new CheckBox { IsChecked = part.Drums, Margin = tight, MinHeight = 0 };
            ToolTip.SetTip(name, part.Name);
            ToolTip.SetTip(drums, "Import as hits on your Sample lanes");
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions(columns.ToString()), Height = line };
            Put(row, 0, name);
            Put(row, 1, Look.Dim($"Ch {part.Channel}"));
            Put(row, 2, Look.Dim($"{part.Notes.Count} note{(part.Notes.Count == 1 ? "" : "s")}"));
            Put(row, 3, drums);
            rows.Children.Add(row);
            ticks.Add((name, drums));
        }

        IReadOnlySet<int> Chosen(Func<(CheckBox In, CheckBox Drums), bool> which) => ticks.Index().Where(t => t.Item.In.IsChecked == true && which(t.Item)).Select(t => t.Index).ToHashSet();
        bool busy = false, first = true;
        void Show()
        {
            if (busy) return;
            busy = true;
            foreach (var (one, drums) in ticks) drums.IsEnabled = one.IsChecked == true;
            var (chosen, onLanes) = (Chosen(_ => true), Chosen(t => t.Drums.IsChecked == true));
            int clips = chosen.Count - onLanes.Count;
            all.Content = $"{(ticks.Count == chosen.Count ? "All" : $"{chosen.Count} of")} {ticks.Count} track{(ticks.Count == 1 ? "" : "s")}";
            all.IsChecked = chosen.Count == ticks.Count ? true : chosen.Count == 0 ? false : null;
            split.Content = clips == 1 ? "One MIDI track" : $"A MIDI track each ({clips})";
            split.IsEnabled = together.IsEnabled = clips > 1;
            if (first) split.IsChecked = true;
            first = false;
            // The kinds of drums in them, and those that have a lane.
            var kinds = onLanes.SelectMany(i => parts.Parts[i].Notes).Select(n => MidiImport.DrumType(n.Pitch)).OfType<string>().ToHashSet();
            int found = kinds.Count(t => laneTypes.Contains(t) || t == "clap" && laneTypes.Contains("snare"));
            matched.IsVisible = onLanes.Count > 0;
            matched.Text = $"Drums become hits. {(kinds.Count == 0 ? "None has a lane yet" : $"{found} of {kinds.Count} kind{(kinds.Count == 1 ? "" : "s")} {(found == 1 ? "has" : "have")} a lane")}.";
            ok.IsEnabled = chosen.Count > 0;
            busy = false;
        }
        foreach (var (one, drums) in ticks) { one.IsCheckedChanged += (_, _) => Show(); drums.IsCheckedChanged += (_, _) => Show(); }
        all.Click += (_, _) =>
        {
            bool on = ticks.Any(t => t.In.IsChecked != true);
            busy = true;
            foreach (var (one, _) in ticks) one.IsChecked = on;
            busy = false;
            Show();
        };

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions(columns.ToString()), Margin = new Thickness(0, 0, scrolls ? 16 : 0, 0) };
        Put(head, 0, all);
        Put(head, 3, Look.Dim("Drums"));
        // A long list scrolls by itself: the rest of the window stays in sight.
        var list = new ScrollViewer { Content = rows, MaxHeight = 11.5 * line, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = scrolls ? ScrollBarVisibility.Visible : ScrollBarVisibility.Disabled, AllowAutoHide = false };

        var beats = new RadioButton { GroupName = "time", Content = "Beats on the song's grid", IsChecked = true };
        var seconds = new RadioButton { GroupName = "time", Content = "The file's tempo" };
        var barOne = new RadioButton { GroupName = "start", Content = $"Bar 1 at {place}'s bar", IsChecked = true };
        var firstNote = new RadioButton { GroupName = "start", Content = $"First note at {place}" };
        ok.Click += (_, _) =>
        {
            import(new MidiImportOptions(split.IsChecked == true, Chosen(_ => true), Chosen(t => t.Drums.IsChecked == true), beats.IsChecked == true, firstNote.IsChecked == true));
            dialog.Close();
        };
        cancel.Click += (_, _) => dialog.Close();
        DialogKeys.Attach(dialog, enter: ok);
        Show();
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(18), Spacing = 8, Width = 500,
            Children =
            {
                Look.Title(file),
                head, list, matched, split, together,
                Look.Label("Time", FontWeight.SemiBold), beats, seconds,
                Look.Label("Start", FontWeight.SemiBold), barOne, firstNote,
                Look.Dim("Nudge later with Alt+Left/Right"),
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, ok } },
            },
        };
        return dialog;
    }
}
