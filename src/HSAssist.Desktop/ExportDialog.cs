using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using HSAssist.Osu;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>
/// Export to osu! (Ctrl+Shift+R): pick the mapset and its difficulties, give each lane a sample set
/// and slot, set the options, then a dry run works everything out on copies in the project folder
/// (nothing in the mapset changes) and shows what would change; Write copies exactly that into the
/// mapset after backing up every file it replaces or removes; a backup can be restored.
/// </summary>
public sealed class ExportDialog : Window
{
    private readonly Studio _studio;
    private readonly StackPanel _root = new() { Spacing = 10, Margin = new Thickness(16) };
    private readonly StackPanel _report = new() { Spacing = 6 };
    private bool _busy;
    private bool _planned;

    public ExportDialog(Studio studio)
    {
        _studio = studio;
        Title = "Export to osu!";
        Width = 900;
        Height = 820;
        Background = Look.SurfaceBrush;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = new ScrollViewer { Content = _root };
        Build();
    }

    private ProjectSession P => _studio.Project!;
    private OsuEndpoints.OsuSettings Settings => OsuEndpoints.SettingsOf(P);

    private void Update(OsuEndpoints.OsuSettings next)
    {
        OsuEndpoints.SetSettings(P, next);
        _planned = false;
        Build();
    }

    private static TextBlock H(string text) => Look.Label(text, 15, FontWeight.SemiBold);
    private static StackPanel Row(params Control[] items) { var r = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 }; foreach (var i in items) r.Children.Add(i); return r; }

    private void Build()
    {
        var p = P;
        var s = Settings;
        _root.Children.Clear();

        // ---- Mapset ----
        _root.Children.Add(H("Mapset"));
        string? songs = OsuEndpoints.SongsFolderOf(p);
        string? mapset = s.MapsetFolder ?? OsuEndpoints.SuggestedMapsetOf(p);
        _root.Children.Add(Look.Dim(songs is null ? "No osu! Songs folder: set it in Settings." : $"Songs folder: {songs}"));
        var search = new TextBox { PlaceholderText = "Search mapsets", Width = 300 };
        var mapsets = new ComboBox { MinWidth = 520 };
        void Find()
        {
            var found = OsuEndpoints.Mapsets(p, search.Text ?? "");
            if (mapset is not null && !found.Contains(mapset, StringComparer.OrdinalIgnoreCase)) found.Insert(0, mapset);
            mapsets.ItemsSource = found.Select(Path.GetFileName).ToList();
            mapsets.Tag = found;
            mapsets.SelectedIndex = mapset is null ? -1 : found.FindIndex(f => string.Equals(f, mapset, StringComparison.OrdinalIgnoreCase));
        }
        Find();
        search.TextChanged += (_, _) => Find();
        mapsets.SelectionChanged += (_, _) =>
        {
            if (mapsets.Tag is not List<string> found || mapsets.SelectedIndex < 0) return;
            string chosen = found[mapsets.SelectedIndex];
            if (!string.Equals(chosen, s.MapsetFolder, StringComparison.OrdinalIgnoreCase)) Dispatcher.UIThread.Post(() => Update(s with { MapsetFolder = chosen, Difficulties = [], BaseDifficulty = null }));
        };
        _root.Children.Add(Row(search, mapsets));

        // ---- Difficulties ----
        if (mapset is not null && Directory.Exists(mapset))
        {
            _root.Children.Add(H("Difficulties that get the hitsounds"));
            var difficulties = OsuFiles.ListDifficulties(mapset);
            foreach (var d in difficulties)
            {
                var box = new CheckBox
                {
                    Content = $"{d.Version}  ·  {d.Objects} objects{(d.Error is { } e ? $"  ·  {e}" : "")}",
                    IsChecked = s.Difficulties.Contains(d.FileName, StringComparer.OrdinalIgnoreCase), IsEnabled = d.Error is null,
                };
                box.IsCheckedChanged += (_, _) => Update(s with
                {
                    MapsetFolder = mapset,
                    Difficulties = box.IsChecked == true ? [.. s.Difficulties, d.FileName] : [.. s.Difficulties.Where(x => !string.Equals(x, d.FileName, StringComparison.OrdinalIgnoreCase))],
                });
                _root.Children.Add(box);
            }
        }

        // ---- Lanes ----
        _root.Children.Add(H("Lanes"));
        _root.Children.Add(Look.Dim("Hits at one moment are mixed into one file. Higher lanes pick the sample set."));
        foreach (var lane in p.Lanes)
        {
            var slot = OsuEndpoints.SlotFor(p, s, lane.Id);
            var set = new ComboBox { ItemsSource = Enum.GetNames<OsuSampleSet>(), SelectedIndex = (int)slot.Set, Width = 110 };
            var sound = new ComboBox { ItemsSource = Enum.GetNames<OsuHitsound>(), SelectedIndex = (int)slot.Sound, Width = 110 };
            void Save() => Update(s with { Slots = new(s.Slots) { [lane.Id] = new((OsuSampleSet)set.SelectedIndex, (OsuHitsound)sound.SelectedIndex) } });
            set.SelectionChanged += (_, _) => { if (set.SelectedIndex != (int)slot.Set) Save(); };
            sound.SelectionChanged += (_, _) => { if (sound.SelectedIndex != (int)slot.Sound) Save(); };
            int hits = p.Hits.Count(h => !h.Silent && string.Equals(h.Instrument, lane.Id, StringComparison.OrdinalIgnoreCase));
            string sample = string.Join(", ", p.LaneSamples(lane.Id).Files.Select(Path.GetFileName));
            _root.Children.Add(Row(new TextBlock { Text = lane.Name ?? lane.Id, Width = 120, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
                                   Look.Dim($"{hits} hits", 12), set, sound, Look.Dim(sample.Length == 0 ? "no sample" : sample, 11)));
        }

        // MIDI tracks: each note bounced by the track's instrument, placed like a lane's hits.
        foreach (var track in MidiTracks.Load(p).Tracks)
        {
            var slot = OsuEndpoints.SlotFor(p, s, track.Lane);
            var set = new ComboBox { ItemsSource = Enum.GetNames<OsuSampleSet>(), SelectedIndex = (int)slot.Set, Width = 110 };
            var sound = new ComboBox { ItemsSource = Enum.GetNames<OsuHitsound>(), SelectedIndex = (int)slot.Sound, Width = 110 };
            void Save() => Update(s with { Slots = new(s.Slots) { [track.Lane] = new((OsuSampleSet)set.SelectedIndex, (OsuHitsound)sound.SelectedIndex) } });
            set.SelectionChanged += (_, _) => { if (set.SelectedIndex != (int)slot.Set) Save(); };
            sound.SelectionChanged += (_, _) => { if (sound.SelectedIndex != (int)slot.Sound) Save(); };
            var instrument = Chains.Load(p).Of(track.Lane).Instrument;
            string what = track.Muted ? "muted (skipped)" : instrument is null ? "no instrument (skipped)" : instrument.Name;
            _root.Children.Add(Row(new TextBlock { Text = track.Name, Width = 120, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
                                   Look.Dim($"{MidiTracks.Played(track).Count} notes", 12), set, sound, Look.Dim(what, 11)));
        }

        // ---- Hitnormals: per section, what objects and moments without a hitnormal play ----
        _root.Children.Add(H("Hitnormals"));
        _root.Children.Add(Look.Dim("Objects with no hitnormal hit. Skin, or a sample per section."));
        foreach (var section in p.Refine.Sections is { Count: > 0 } sections ? sections.Select(x => (x.Name, x.FirstBar, x.LastBar)).ToList() : [("Song", 1, 0)])
        {
            string? picked = s.Hitnormals.TryGetValue(section.FirstBar, out var f) ? f : null;
            var pick = new Button { Content = Icons.WithLabel(picked is null ? "folder" : "sample", picked is null ? "Skin" : Path.GetFileName(picked), 13), MinWidth = 160, HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left };
            ToolTip.SetTip(pick, picked ?? "Pick a sample");
            pick.Click += async (_, _) =>
            {
                var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = $"Hitnormal for {section.Name}",
                    FileTypeFilter = [new FilePickerFileType("Audio") { Patterns = ["*.wav", "*.ogg", "*.mp3"] }],
                });
                if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
                Update(s with { Hitnormals = new(s.Hitnormals) { [section.FirstBar] = path } });
            };
            var skin = Icons.On(new Button { IsEnabled = picked is not null, Padding = new Thickness(7, 5) }, "close", "Back to skin", 12);
            skin.Click += (_, _) => { var next = new Dictionary<int, string>(s.Hitnormals); next.Remove(section.FirstBar); Update(s with { Hitnormals = next }); };
            string bars = section.LastBar > 0 ? $"bars {section.FirstBar}–{section.LastBar}" : "whole song";
            _root.Children.Add(Row(new TextBlock { Text = section.Name, Width = 120, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
                                   new TextBlock { Text = bars, FontSize = 12, Foreground = Look.MutedBrush, Width = 84, VerticalAlignment = VerticalAlignment.Center }, pick, skin));
        }

        // ---- Options ----
        _root.Children.Add(H("Options"));
        var mode = new ComboBox
        {
            ItemsSource = new[] { "Smart: only objects that get a hitsound change", "Overwrite everything: clear every object's hitsounds first" },
            SelectedIndex = s.Mode == CopyMode.Smart ? 0 : 1, MinWidth = 420,
        };
        mode.SelectionChanged += (_, _) => { var m = mode.SelectedIndex == 0 ? CopyMode.Smart : CopyMode.OverwriteEverything; if (m != s.Mode) Update(s with { Mode = m, HitsOnNoObject = m == CopyMode.Smart && s.HitsOnNoObject }); };
        _root.Children.Add(mode);
        var noObject = new CheckBox { Content = "Hits off objects play on slider ticks and bodies", IsChecked = s.HitsOnNoObject, IsEnabled = s.Mode == CopyMode.Smart };
        noObject.IsCheckedChanged += (_, _) => Update(s with { HitsOnNoObject = noObject.IsChecked == true });
        var velocity = new ComboBox { ItemsSource = new[] { "Volume from velocity: off (fewest files)", "2 steps", "4 steps (more indices and files)" }, SelectedIndex = s.VelocitySteps switch { 2 => 1, 4 => 2, _ => 0 }, MinWidth = 300 };
        velocity.SelectionChanged += (_, _) => { int v = velocity.SelectedIndex switch { 1 => 2, 2 => 4, _ => 0 }; if (v != s.VelocitySteps) Update(s with { VelocitySteps = v }); };
        // Volume: green lines carry it; a quieter sound sharing a moment is baked only past this difference.
        double[] tolerances = [0, 0.05, 0.1, 0.2];
        var tolerance = new ComboBox
        {
            ItemsSource = new[] { "Bake every level difference at a moment", "Bake differences over 5 %", "Bake differences over 10 %", "Bake differences over 20 %" },
            SelectedIndex = Math.Max(0, Array.FindIndex(tolerances, t => Math.Abs(t - s.VolumeTolerance) < 1e-9)), MinWidth = 300,
        };
        ToolTip.SetTip(tolerance, "Green lines carry each moment's volume; a quieter sound at the same moment is baked into its file only past this difference");
        tolerance.SelectionChanged += (_, _) => { double t = tolerances[Math.Max(0, tolerance.SelectedIndex)]; if (Math.Abs(t - s.VolumeTolerance) > 1e-9) Update(s with { VolumeTolerance = t }); };
        var trimPeaks = new CheckBox { Content = "Trim hitsounds whose peak is later than 5 ms", IsChecked = s.TrimLatePeaks };
        trimPeaks.IsCheckedChanged += (_, _) => Update(s with { TrimLatePeaks = trimPeaks.IsChecked == true });
        var muteEnds = new CheckBox { Content = "Mute slider ends with no hit", IsChecked = s.MuteSliderEnds };
        muteEnds.IsCheckedChanged += (_, _) => Update(s with { MuteSliderEnds = muteEnds.IsChecked == true });
        _root.Children.Add(noObject);
        _root.Children.Add(muteEnds);
        _root.Children.Add(trimPeaks);
        _root.Children.Add(tolerance);
        _root.Children.Add(velocity);

        // ---- Dry run, write, backups ----
        var dryRun = new Button { Content = _busy ? "Working…" : "Dry run", Classes = { "primary" }, IsEnabled = !_busy && mapset is not null && s.Difficulties.Count > 0 };
        dryRun.Click += (_, _) => DryRun();
        _root.Children.Add(Row(dryRun, Look.Dim("Dry run: the mapset is not changed.")));
        _root.Children.Add(_report);
        var backups = MapsetApply.Backups(OsuEndpoints.WorkFolder(p));
        if (backups.Count > 0)
        {
            _root.Children.Add(H("Backups"));
            foreach (var (folder, manifest) in backups)
            {
                var restore = new Button { Content = manifest.Restored ? "Restored" : "Restore", IsEnabled = !manifest.Restored };
                restore.Click += (_, _) =>
                {
                    try { MapsetApply.Restore(folder); _studio.Say("Mapset restored from the backup.", info: true); Build(); }
                    catch (Exception e) when (e is InvalidOperationException or IOException) { _studio.Say(e.Message); }
                };
                _root.Children.Add(Row(Look.Dim($"{manifest.Time.ToLocalTime():g} · {Path.GetFileName(manifest.MapsetFolder)} · {manifest.Created.Count} new, {manifest.Replaced.Count} replaced, {manifest.Removed.Count} removed"), restore));
            }
        }
    }

    private void DryRun()
    {
        _busy = true;
        _report.Children.Clear();
        _report.Children.Add(Look.Dim("Rendering and exporting on copies…"));
        Build();
        var p = P;
        _ = Task.Run(() =>
        {
            try
            {
                var (plan, layers) = OsuEndpoints.DryRun(p, _studio.Plugins);
                Dispatcher.UIThread.Post(() => { _busy = false; _planned = true; Build(); Show(plan, layers); });
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or InvalidDataException or UnauthorizedAccessException)
            {
                Dispatcher.UIThread.Post(() => { _busy = false; Build(); _report.Children.Clear(); _report.Children.Add(new TextBlock { Text = e.Message, Foreground = Look.ErrorBrush, TextWrapping = TextWrapping.Wrap }); });
            }
        });
    }

    private void Show(ApplyPlan plan, List<OsuLayer> layers)
    {
        _report.Children.Clear();
        int Count(string action) => plan.Files.Count(f => f.Action == action);
        _report.Children.Add(H("Dry run"));
        _report.Children.Add(Look.Label($"{plan.Check.HitsPlaced}/{plan.Check.Hits} hits placed · {plan.Export.Moments} moments · {plan.Export.CustomIndices} custom indices · {plan.Export.SampleFiles.Count} hitsound files · {Count("new")} new / {Count("replace")} replaced / {Count("remove")} removed", 13));
        _report.Children.Add(Look.Dim($"{layers.Count} layers: {string.Join(", ", layers.Take(8).Select(l => $"{l.Name} ({l.SampleSet} {l.Hitsound}, {l.TimesMs.Count})"))}{(layers.Count > 8 ? "…" : "")}", 12));
        foreach (var d in plan.Difficulties)
            _report.Children.Add(Look.Dim(d.Error is { } e ? $"{d.Version}: {e}" : $"{d.Version}: {d.Matched} hits on objects, {d.Unmatched} on none, {d.ObjectsChanged} objects changed{(d.WillWrite ? "" : " (not written)")}", 12));
        if (plan.Warnings.Count > 0)
        {
            _report.Children.Add(Look.Label($"Warnings ({plan.Warnings.Count})", 13, FontWeight.SemiBold));
            foreach (var w in plan.Warnings.Take(30)) _report.Children.Add(new TextBlock { Text = $"{w.Code}: {w.Text}", Foreground = Look.FlagBrush, TextWrapping = TextWrapping.Wrap, FontSize = 12 });
        }
        var write = new Button { Content = $"Write {plan.Files.Count} files into the mapset", Classes = { "primary" }, IsEnabled = _planned && plan.Files.Count > 0 };
        write.Click += (_, _) =>
        {
            try
            {
                var result = OsuEndpoints.Write(P);
                _studio.Say($"Written: {result.Created} new, {result.Replaced} replaced, {result.Removed} removed.", info: true, reveal: result.BackupFolder);
                _planned = false;
                Build();
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { _studio.Say(e.Message); }
        };
        _report.Children.Add(Row(write, Look.Dim("Backs up first. Close the map in the osu! editor.")));
    }
}
