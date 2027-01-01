using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using AHS.Osu;
using AHS.Server;

namespace AHS.Desktop;

/// <summary>What the cards are made of, and the smaller ones: the mapset, the clicks without a sound, the backups.</summary>
public sealed partial class ExportDialog
{
    /// <summary>One section as a card: its title (and an optional note beside it) over its rows.</summary>
    private static Border Card(string title, string? note, params Control[] rows)
    {
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        if (note is not null) { var n = new TextBlock { Text = note, FontSize = TextSize.Text, Foreground = Look.MutedBrush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) }; DockPanel.SetDock(n, Dock.Right); head.Children.Add(n); }
        head.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        var body = new StackPanel { Spacing = 6, Children = { head } };
        foreach (var r in rows) body.Children.Add(r);
        return new Border { Background = Look.SurfaceBrush, BorderBrush = Look.LineBrush, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(14, 12), Child = body };
    }

    /// <summary>A labelled option: its name in a fixed column, the control beside it.</summary>
    private static Grid Option(string label, Control control)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("120,*"), MinHeight = 30 };
        var name = new TextBlock { Text = label, FontSize = TextSize.Text, Foreground = Look.MutedBrush, VerticalAlignment = VerticalAlignment.Center };
        grid.Children.Add(name);
        control.VerticalAlignment = VerticalAlignment.Center;
        control.HorizontalAlignment = HorizontalAlignment.Left;
        Grid.SetColumn(control, 1);
        grid.Children.Add(control);
        return grid;
    }

    private static Button SmallButton(string text) => new() { Content = text, Padding = new Thickness(7, 2), MinHeight = 0, MinWidth = 0 };

    private static StackPanel Row(params Control[] items) { var r = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 }; foreach (var i in items) r.Children.Add(i); return r; }

    // ---- The mapset and the difficulties that get the hitsounds ---------------------------------

    private Border MapsetCard(ProjectSession p, OsuEndpoints.OsuSettings s, string? mapset)
    {
        var search = new TextBox { PlaceholderText = "Search mapsets (artist, title, id)", Width = 260, InnerLeftContent = new Border { Padding = new Thickness(8, 0, 0, 0), Child = Icons.Get("search", 13, Look.MutedBrush) } };
        var used = MapsetChoices.Of(p);
        var mapsets = new ComboBox { MaxDropDownHeight = 420, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(8, 0, 0, 0) };
        var searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        int searches = 0;
        // The list: the chosen mapset when nothing is typed; while typing, the matches, opened under the box
        // (the folder is listed off the UI thread, once a minute at most).
        void Show(List<string> found, bool typed)
        {
            // The project's own first.
            if (!typed) found = [.. (mapset is null ? [] : new[] { mapset }).Concat(used.Select(u => u.Folder)).Concat(found).DistinctBy(Path.TrimEndingDirectorySeparator, StringComparer.OrdinalIgnoreCase)];
            mapsets.Tag = found;
            mapsets.ItemsSource = found.Count > 0 ? found.Select(Path.GetFileName).ToList() : ["No mapset matches"];
            mapsets.SelectedIndex = typed ? -1 : found.FindIndex(f => string.Equals(f, mapset, StringComparison.OrdinalIgnoreCase));
            if (typed && search.IsFocused) mapsets.IsDropDownOpen = found.Count > 0;
        }
        void Find() => _studio.Start(async () =>
        {
            searchTimer.Stop();
            string query = search.Text ?? "";
            int mine = ++searches;
            var found = await Task.Run(() => OsuEndpoints.Mapsets(p, query));
            if (mine == searches) Show(found, query.Trim().Length > 0);
        });
        Find();
        searchTimer.Tick += (_, _) => Find();
        search.TextChanged += (_, _) => { searchTimer.Stop(); searchTimer.Start(); };
        search.KeyDown += (_, e) =>
        {
            // Down goes into the list; Enter takes the first match.
            if (e.Key == Avalonia.Input.Key.Down && mapsets.ItemCount > 0) { mapsets.IsDropDownOpen = true; mapsets.Focus(); e.Handled = true; }
            if (e.Key == Avalonia.Input.Key.Enter && mapsets.Tag is List<string> { Count: > 0 }) { mapsets.SelectedIndex = 0; e.Handled = true; }
        };
        mapsets.SelectionChanged += (_, _) =>
        {
            if (mapsets.Tag is not List<string> found || mapsets.SelectedIndex < 0 || mapsets.SelectedIndex >= found.Count) return;
            string chosen = found[mapsets.SelectedIndex];
            if (!string.Equals(chosen, s.MapsetFolder, StringComparison.OrdinalIgnoreCase)) Dispatcher.UIThread.Post(() => Update(MapsetChoices.Pick(p, s, chosen)));
        };
        var mapsetRow = new DockPanel { MaxWidth = 788, HorizontalAlignment = HorizontalAlignment.Left, Children = { search, mapsets } };
        var mapsetRows = new List<Control> { mapsetRow };
        if (used.Any(u => !IsPicked(u.Folder))) mapsetRows.Add(Option("Used before", UsedMapsets()));

        bool IsPicked(string folder) => mapset is not null && string.Equals(folder, PerMapset.FolderOf(mapset, p.OutDir), StringComparison.OrdinalIgnoreCase);
        // The mapsets this project has ticks for or was written to: a click goes from one to the other.
        WrapPanel UsedMapsets()
        {
            var row = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 4 };
            foreach (var one in used)
            {
                var name = new TextBlock { Text = Path.GetFileName(one.Folder), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 280 };
                var go = new Button { Content = name, Padding = new Thickness(7, 2), MinHeight = 0, MinWidth = 0 };
                if (IsPicked(one.Folder)) (go.Background, go.BorderBrush) = (Look.AccentSoftBrush, Look.AccentBrush);
                ToolTip.SetTip(go, $"{name.Text}\n{(one.Ticked.Count > 0 ? string.Join(", ", one.Ticked) : "Nothing ticked")}  ·  {(one.Written is { } at ? $"written {at.ToLocalTime():g}" : "not written yet")}");
                go.Click += (_, _) => { if (!IsPicked(one.Folder)) Update(MapsetChoices.Pick(p, s, one.Folder)); };
                row.Children.Add(go);
            }
            return row;
        }

        // ---- Difficulties: the ones that get the hitsounds ----
        if (mapset is not null && Directory.Exists(mapset))
        {
            var difficulties = OsuFiles.ListDifficulties(mapset);
            var boxes = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 18, LineSpacing = 2 };
            foreach (var d in difficulties)
            {
                bool ticked = s.Difficulties.Contains(d.FileName, StringComparer.OrdinalIgnoreCase);
                // The app's own preview has its tick box below.
                if (!ticked && PreviewExport.IsOurs(Path.Combine(mapset, d.FileName))) continue;
                var box = new CheckBox
                {
                    Content = $"{d.Version}  ·  {d.Objects}{(d.Error is { } e ? $"  ·  {e}" : "")}",
                    IsChecked = ticked, IsEnabled = d.Error is null,
                };
                box.IsCheckedChanged += (_, _) => Update(s with
                {
                    MapsetFolder = mapset,
                    Difficulties = box.IsChecked == true ? [.. s.Difficulties, d.FileName] : [.. s.Difficulties.Where(x => !string.Equals(x, d.FileName, StringComparison.OrdinalIgnoreCase))],
                });
                boxes.Children.Add(box);
            }
            mapsetRows.Add(Option("Difficulties", boxes));
            // Every sound on its own object, to hear them in the osu! editor.
            var preview = new CheckBox { Content = "Preview difficulty (hs-preview)", IsChecked = s.PreviewDifficulty };
            ToolTip.SetTip(preview, "For listening in the osu! editor. Off: removed on the next write");
            preview.IsCheckedChanged += (_, _) => Update(s with { MapsetFolder = mapset, PreviewDifficulty = preview.IsChecked == true });
            mapsetRows.Add(Option("", preview));
        }
        return Card("Mapset", OsuEndpoints.SongsFolderOf(p) ?? "No osu! Songs folder: set it in Settings", [.. mapsetRows]);
    }

    // ---- Clicks without a sound ----------------------------------------------------------------

    private const int FewClicks = 12, MostClicks = 400;

    /// <summary>A card with the clicks nothing of the project plays on, each a button that goes there: shown from the first dry run on.</summary>
    private Border? SilentCard(OsuEndpoints.OsuSettings s)
    {
        if (_kept is not { } kept || _busy || !string.Equals(kept.Plan.Options.MapsetFolder, s.MapsetFolder, StringComparison.OrdinalIgnoreCase)) return null;
        var rows = new List<Control>();
        foreach (var d in kept.Plan.Difficulties.Where(d => s.Difficulties.Contains(d.FileName, StringComparer.OrdinalIgnoreCase)))
        {
            if (kept.Clicks.GetValueOrDefault(d.FileName) is not { Silent: { Count: > 0 } silent } found) continue;
            bool whole = kept.Whole.Contains(d.FileName) || silent.Count <= FewClicks + 2;
            var times = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 4, LineSpacing = 4 };
            foreach (double ms in silent.Take(whole ? MostClicks : FewClicks))
            {
                var go = SmallButton(OsuTime(ms));
                if (kept.Visited == (d.FileName, ms)) (go.Background, go.BorderBrush) = (Look.AccentSoftBrush, Look.AccentBrush);
                go.Click += (_, _) =>
                {
                    kept.Visited = (d.FileName, ms);
                    GoTo = P.Timing?.ToAudioSeconds(ms) ?? ms / 1000;
                    Close();
                };
                times.Children.Add(go);
            }
            if (silent.Count > FewClicks + 2)
            {
                var more = SmallButton(whole ? "Show fewer" : $"Show all {ExportSummary.N(silent.Count)}");
                more.Click += (_, _) => { if (!kept.Whole.Remove(d.FileName)) kept.Whole.Add(d.FileName); Build(); };
                if (whole && silent.Count > MostClicks) times.Children.Add(Look.Dim($"and {ExportSummary.N(silent.Count - MostClicks)} more"));
                times.Children.Add(more);
            }
            var name = new TextBlock { Text = d.Version, Foreground = Look.InkBrush, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 3, 8, 0) };
            ToolTip.SetTip(name, d.Version);
            var count = new TextBlock { Text = $"{ExportSummary.N(silent.Count)} of {ExportSummary.N(found.Clicks)}", FontSize = TextSize.Text, Foreground = Look.MutedBrush, Margin = new Thickness(0, 4, 0, 0) };
            Grid.SetColumn(count, 1);
            Grid.SetColumn(times, 2);
            rows.Add(new Grid { ColumnDefinitions = new("150,108,*"), Children = { name, count, times } });
        }
        return rows.Count == 0 ? null : Card("Clicks without your sounds", "Click a time to see it", [.. rows]);
    }

    /// <summary>A moment as the osu! editor writes it: "01:23:456".</summary>
    internal static string OsuTime(double ms)
    {
        int t = (int)Math.Round(Math.Abs(ms));
        return FormattableString.Invariant($"{(ms < 0 && t > 0 ? "-" : "")}{t / 60000:00}:{t / 1000 % 60:00}:{t % 1000:000}");
    }

    // ---- Backups -------------------------------------------------------------------------------

    private Border? BackupsCard(ProjectSession p)
    {
        var backups = MapsetApply.Backups(OsuEndpoints.WorkFolder(p), out var unreadable);
        if (backups.Count + unreadable.Count == 0) return null;
        var backupRows = new List<Control>();
        foreach (string folder in unreadable)
        {
            var show = new Button { Content = "Show folder" };
            show.Click += (_, _) => Shell.Reveal(folder);
            backupRows.Add(Row(show, new TextBlock
            {
                Text = $"{Path.GetFileName(folder)} can't be restored: its list is damaged. Move it away, or AHS cleans up no old sounds and backups.",
                Foreground = Look.FlagBrush, FontSize = TextSize.Text, TextWrapping = TextWrapping.Wrap,
            }));
        }
        foreach (var (folder, manifest) in backups)
        {
            var restore = new Button { Tag = ChangesMapset, Content = manifest.Restored ? "Restored" : "Restore", IsEnabled = !manifest.Restored };
            restore.Click += (_, _) => Restore(folder);
            backupRows.Add(Row(restore, Look.Dim($"{manifest.Time.ToLocalTime():g} · {Path.GetFileName(manifest.MapsetFolder)} · {ExportSummary.N(manifest.Created.Count)} new, {ExportSummary.N(manifest.Replaced.Count)} replaced, {ExportSummary.N(manifest.Removed.Count)} removed")));
        }
        return Card("Backups", null, [.. backupRows]);
    }
}
