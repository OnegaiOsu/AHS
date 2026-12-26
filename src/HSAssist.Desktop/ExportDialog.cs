using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HSAssist.Core.Audio;
using HSAssist.Core.Sounds;
using HSAssist.Osu;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>
/// Export to osu! (Ctrl+Shift+R): pick the mapset and its difficulties, give each lane a sample set
/// and slot, set the options, then a dry run works everything out on copies in the project folder
/// (nothing in the mapset changes) and shows what would change in a strip over the settings; Write copies exactly that into the
/// mapset after backing up every file it replaces or removes; a backup can be restored.
/// </summary>
public sealed class ExportDialog : Window
{
    /// <summary>A muted count or range in a fixed column, so the rows' controls line up.</summary>
    private static TextBlock Column(string text) => new() { Text = text, FontSize = 12, Foreground = Look.MutedBrush, Width = 76, VerticalAlignment = VerticalAlignment.Center };

    private readonly Studio _studio;
    private readonly StackPanel _root = new() { Spacing = 12, Margin = new Thickness(16) };
    private readonly StackPanel _report = new() { Spacing = 6 };
    /// <summary>The dry run's result, a strip over the settings.</summary>
    private readonly Border _reportCard;
    /// <summary>The bar under the sections: Dry run, and what it does.</summary>
    private readonly Border _footer = new() { Background = Look.SurfaceBrush, BorderBrush = Look.LineBrush, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(16, 10) };
    /// <summary>The tag of the buttons that write to the mapset.</summary>
    private const string ChangesMapset = "changes the mapset";
    private bool _busy;
    private readonly ScrollViewer _scroll;
    private readonly ProgressBar _bar = new() { Minimum = 0, Maximum = 1, Height = 6, MinHeight = 6, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TimingFollower? _follower;
    /// <summary>The map's timing the user chose to export without: asked again only when the map changes once more.</summary>
    private string? _withoutTiming;

    /// <param name="follower">Compares the project's timing with the map's before a dry run and before writing.</param>
    public ExportDialog(Studio studio, TimingFollower? follower = null)
    {
        _studio = studio;
        _follower = follower;
        _reportCard = new Border { Background = Look.SurfaceBrush, BorderBrush = Look.LineBrush, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(14, 12), Child = _report };
        Title = "Export to osu!";
        Width = 900;
        Height = 820;
        MinWidth = 740;       // the lane columns and the footer need this much; narrower scrolls
        MinHeight = 480;
        Background = Look.BgBrush;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var layout = new DockPanel();
        DockPanel.SetDock(_footer, Dock.Bottom);
        layout.Children.Add(_footer);
        layout.Children.Add(_scroll = new ScrollViewer { Content = _root });
        Content = layout;
        // Esc closes, but not under a running dry run. Enter presses nothing here, not even the focused Write or
        // Restore: those change the mapset, so they take a click (or Space).
        DialogKeys.Attach(this, stay: () => _busy);
        AddHandler(Avalonia.Input.InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter && e.Source is Button { Tag: ChangesMapset }) e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Closed += (_, _) => { _readings++; _measures++; };       // one that is still going on stops
        _kept = _studio.DryRuns.GetValueOrDefault(P.OutDir);
        if (_kept?.Current(_studio, P) == true) (_result, _plan, _summary) = (Result.Ready, _kept.Plan, _kept.Summary);
        Build();
        LookAgain();
    }

    /// <summary>The project's last dry run, this window's or an earlier one's.</summary>
    private KeptDryRun? _kept;
    /// <summary>The time (seconds) the timeline is to show when the window has closed.</summary>
    public double? GoTo { get; private set; }

    /// <summary>The project may have got hits since the dry run: which clicks still have none is looked up beside the window.</summary>
    private async void LookAgain()
    {
        try { if (_kept is { } kept && await kept.LookAgain(_studio, P) && !_busy && IsVisible) Build(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { /* the dry run's own list stays */ }
    }

    private ProjectSession P => _studio.Project!;
    private OsuEndpoints.OsuSettings Settings => OsuEndpoints.SettingsOf(P);

    /// <summary>The tracks picked in the table: a sample set or sound chosen for one of them is set for all.</summary>
    private readonly HashSet<string> _picked = new(StringComparer.OrdinalIgnoreCase);
    private string? _pickedLast;

    private void Update(OsuEndpoints.OsuSettings next)
    {
        OsuEndpoints.SetSettings(P, next);
        Outdate();
        Build();
    }

    /// <summary>One section as a card: its title (and an optional note beside it) over its rows.</summary>
    private static Border Card(string title, string? note, params Control[] rows)
    {
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        if (note is not null) { var n = new TextBlock { Text = note, FontSize = 11, Foreground = Look.FaintBrush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) }; DockPanel.SetDock(n, Dock.Right); head.Children.Add(n); }
        head.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        var body = new StackPanel { Spacing = 6, Children = { head } };
        foreach (var r in rows) body.Children.Add(r);
        return new Border { Background = Look.SurfaceBrush, BorderBrush = Look.LineBrush, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(14, 12), Child = body };
    }

    /// <summary>The lanes table's columns: name, count, sample set, sound, length, what plays.</summary>
    private const string LaneColumns = "150,76,108,108,172,*";

    /// <summary>A table row on <see cref="LaneColumns"/>.</summary>
    private static Grid TableRow(params Control[] cells)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(LaneColumns), MinHeight = 30 };
        for (int i = 0; i < cells.Length; i++) { cells[i].VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(cells[i], i); grid.Children.Add(cells[i]); }
        return grid;
    }

    /// <summary>A lane's or MIDI track's name with its colour swatch.</summary>
    private static Control Named(string name, Color colour) => new StackPanel
    {
        Orientation = Orientation.Horizontal, Spacing = 8,
        Children = { new Border { Width = 4, Height = 16, CornerRadius = new CornerRadius(1), Background = Look.Brush(colour) }, new TextBlock { Text = name, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center } },
    };

    /// <summary>A labelled option: its name in a fixed column, the control beside it.</summary>
    private static Grid Option(string label, Control control)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("120,*"), MinHeight = 30 };
        var name = new TextBlock { Text = label, FontSize = 12, Foreground = Look.MutedBrush, VerticalAlignment = VerticalAlignment.Center };
        grid.Children.Add(name);
        control.VerticalAlignment = VerticalAlignment.Center;
        control.HorizontalAlignment = HorizontalAlignment.Left;
        Grid.SetColumn(control, 1);
        grid.Children.Add(control);
        return grid;
    }

    // ---- The mapset's size, and what length limits save -------------------------------------------

    private readonly SizeGauge _gauge = new();
    /// <summary>The lengths a track's sounds can be held to, in seconds.</summary>
    private static readonly double[] Lengths = [5, 3, 2, 1.5, 1, 0.5, 0.25];
    /// <summary>The rows' length lists, by track, and what they offer (0: whole).</summary>
    private readonly Dictionary<string, (ComboBox Box, double[] Choices)> _lengths = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, ExportSize.Savings> _savings = [];
    private int _measures;

    /// <summary>Beside the window: it reads and packs the mapset's files. Until then the window shows what it last knew.</summary>
    private async void Measure(ProjectSession p, OsuEndpoints.OsuSettings settings)
    {
        int mine = ++_measures;
        if (_busy) return;          // the dry run is making the files anew
        var plan = _result == Result.Ready ? _plan : null;
        double[] asked = [.. Lengths, .. settings.Limits.Values];
        var (size, savings) = await Task.Run(() => (ExportSize.Of(p, settings, plan), ExportSize.SavingsOf(p, settings, asked)));
        if (mine != _measures) return;
        _gauge.Show(size);
        _savings = savings;
        foreach (var (key, (box, choices)) in _lengths)
        {
            if (box.IsDropDownOpen) continue;
            int at = box.SelectedIndex;
            box.ItemsSource = choices.Select(c => LengthText(key, c)).ToList();
            box.SelectedIndex = at;
        }
    }

    /// <summary>"Whole (4.9 s)" with the track's longest sound, "Up to 2 s (−1.2 MB)" with what that takes off the mapset, as far as a dry run has shown it.</summary>
    private string LengthText(string key, double seconds)
    {
        var known = _savings.GetValueOrDefault(key);
        if (seconds <= 0) return known is null ? "Whole" : $"Whole ({SoundHeader.Text(known.Longest)})";
        long saved = known?.Saved.GetValueOrDefault(seconds) ?? 0;
        return FormattableString.Invariant($"Up to {seconds:0.##} s") + (Math.Abs(saved) < 512 ? "" : $" ({(saved > 0 ? "−" : "+")}{ExportSummary.Size(Math.Abs(saved))})");
    }

    // ---- What Mono centres: the last dry run's files, read once (the folder's time says when they changed) ----

    /// <summary>How many are panned or wide.</summary>
    private sealed record Wide(string Folder, DateTime Time, int Panned, int Total, bool WasMono);

    private static Wide? _wide;
    /// <summary>Which reading was asked for last: an older one that is still going on stops.</summary>
    private int _readings;

    private static string StagedSounds(ProjectSession p) => Path.Combine(OsuEndpoints.WorkFolder(p), "staging", "hitsounds");

    /// <summary>Null: there is no dry run, or there are files to look into and <paramref name="goOn"/> says no. Every file has to be decoded for it: only when Mono asks.</summary>
    private static Wide? ReadWide(string folder, Func<bool> goOn)
    {
        // A write empties the folder: what was in it still counts.
        if (!Directory.Exists(folder)) return _wide is { } last && last.Folder == folder ? last : null;
        var time = Directory.GetLastWriteTimeUtc(folder);
        if (_wide is { } known && known.Folder == folder && known.Time == time) return known;
        int panned = 0, total = 0, stereo = 0;
        foreach (string file in Directory.EnumerateFiles(folder).Where(SampleFiles.Is))
        {
            if (!goOn()) return null;
            try
            {
                var audio = AudioFile.Read(file);
                total++;
                if (audio.ChannelCount > 1) stereo++;
                if (SampleChecks.StereoShare(audio) > 0.05) panned++;
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { }
        }
        return _wide = new(folder, time, panned, total, total > 0 && stereo == 0);
    }

    /// <summary>
    /// What mono would centre: what the last dry run has panned or wide is lost (osu! still pans each hitsound by the object's
    /// place on the playfield, in mono and stereo alike). Null: files have to be read for it, and <paramref name="goOn"/> says no.
    /// </summary>
    private static string? MonoText(string folder, Func<bool> goOn)
    {
        const string unknown = "Mono centres files that are panned or wide: a dry run shows how many.";
        try
        {
            if (ReadWide(folder, goOn) is not { } wide) return Directory.Exists(folder) ? null : unknown;
            if (wide.WasMono) return "The last dry run was mono, so its pans can't be checked. A dry run in stereo shows what mono would centre.";
            return wide.Panned > 0 ? $"Mono centres {wide.Panned} of {wide.Total} files that are panned or wide (lane pan, pan automation, stereo devices or samples)."
                                   : "Mono loses nothing here: no file of the last dry run is panned or wide.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return unknown; }
    }

    private static StackPanel Row(params Control[] items) { var r = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 }; foreach (var i in items) r.Children.Add(i); return r; }

    private void Build()
    {
        var p = P;
        var s = Settings;
        _root.Children.Clear();

        // ---- Mapset ----
        string? songs = OsuEndpoints.SongsFolderOf(p);
        string? mapset = s.MapsetFolder ?? OsuEndpoints.SuggestedMapsetOf(p);
        var search = new TextBox { PlaceholderText = "Search mapsets (artist, title, id)", Width = 260, InnerLeftContent = new Border { Padding = new Thickness(8, 0, 0, 0), Child = Icons.Get("search", 13, Look.FaintBrush) } };
        var mapsets = new ComboBox { MaxDropDownHeight = 420, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(8, 0, 0, 0) };
        var searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        int searches = 0;
        // The list: the chosen mapset when nothing is typed; while typing, the matches, opened under the box
        // (the folder is listed off the UI thread, once a minute at most).
        void Show(List<string> found, bool typed)
        {
            if (!typed && mapset is not null && !found.Contains(mapset, StringComparer.OrdinalIgnoreCase)) found.Insert(0, mapset);
            mapsets.Tag = found;
            mapsets.ItemsSource = found.Count > 0 ? found.Select(Path.GetFileName).ToList() : ["No mapset matches"];
            mapsets.SelectedIndex = typed ? -1 : found.FindIndex(f => string.Equals(f, mapset, StringComparison.OrdinalIgnoreCase));
            if (typed && search.IsFocused) mapsets.IsDropDownOpen = found.Count > 0;
        }
        async void Find()
        {
            searchTimer.Stop();
            string query = search.Text ?? "";
            int mine = ++searches;
            var found = await Task.Run(() => OsuEndpoints.Mapsets(p, query));
            if (mine == searches) Show(found, query.Trim().Length > 0);
        }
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
            if (!string.Equals(chosen, s.MapsetFolder, StringComparison.OrdinalIgnoreCase)) Dispatcher.UIThread.Post(() => Update(s with { MapsetFolder = chosen, Difficulties = [], BaseDifficulty = null }));
        };
        var mapsetRow = new DockPanel { MaxWidth = 788, HorizontalAlignment = HorizontalAlignment.Left, Children = { search, mapsets } };
        var mapsetRows = new List<Control> { mapsetRow };

        // ---- Difficulties: the ones that get the hitsounds ----
        if (mapset is not null && Directory.Exists(mapset))
        {
            var difficulties = OsuFiles.ListDifficulties(mapset);
            var boxes = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 18, LineSpacing = 2 };
            foreach (var d in difficulties)
            {
                var box = new CheckBox
                {
                    Content = $"{d.Version}  ·  {d.Objects}{(d.Error is { } e ? $"  ·  {e}" : "")}",
                    IsChecked = s.Difficulties.Contains(d.FileName, StringComparer.OrdinalIgnoreCase), IsEnabled = d.Error is null,
                };
                box.IsCheckedChanged += (_, _) => Update(s with
                {
                    MapsetFolder = mapset,
                    Difficulties = box.IsChecked == true ? [.. s.Difficulties, d.FileName] : [.. s.Difficulties.Where(x => !string.Equals(x, d.FileName, StringComparison.OrdinalIgnoreCase))],
                });
                boxes.Children.Add(box);
            }
            mapsetRows.Add(Option("Difficulties", boxes));
        }
        _root.Children.Add(Card("Mapset", songs is null ? "No osu! Songs folder: set it in Settings" : songs, [.. mapsetRows]));

        // ---- Lanes: a table, one row per lane and MIDI track ----
        static TextBlock Header(string text) => new() { Text = text, FontSize = 11, Foreground = Look.FaintBrush };
        string[] keys = [.. p.Lanes.Select(l => l.Id), .. MidiTracks.Read(p).Tracks.Select(m => m.Lane)];
        _picked.IntersectWith(keys);
        _lengths.Clear();
        // A row's lists; with several rows picked, a change in one of them goes to all of them.
        string[] Meant(string key) => _picked.Contains(key) ? [.. _picked] : [key];
        (ComboBox Set, ComboBox Sound) Slot(string key, OsuEndpoints.SlotEntry slot)
        {
            var set = new ComboBox { ItemsSource = Enum.GetNames<OsuSampleSet>(), SelectedIndex = (int)slot.Set, Width = 100 };
            var sound = new ComboBox { ItemsSource = Enum.GetNames<OsuHitsound>(), SelectedIndex = (int)slot.Sound, Width = 100 };
            void Save(Func<OsuEndpoints.SlotEntry, OsuEndpoints.SlotEntry> with)
            {
                var slots = new Dictionary<string, OsuEndpoints.SlotEntry>(s.Slots);
                foreach (string k in Meant(key)) slots[k] = with(OsuEndpoints.SlotFor(p, s, k));
                Update(s with { Slots = new(slots) });
            }
            set.SelectionChanged += (_, _) => { if (set.SelectedIndex >= 0 && set.SelectedIndex != (int)slot.Set) Save(x => x with { Set = (OsuSampleSet)set.SelectedIndex }); };
            sound.SelectionChanged += (_, _) => { if (sound.SelectedIndex >= 0 && sound.SelectedIndex != (int)slot.Sound) Save(x => x with { Sound = (OsuHitsound)sound.SelectedIndex }); };
            return (set, sound);
        }
        ComboBox Length(string key)
        {
            double now = Math.Max(0, s.Limits.GetValueOrDefault(key));
            double[] choices = [0, .. Lengths.Append(now).Where(x => x > 0).Distinct().OrderDescending()];
            var box = new ComboBox { ItemsSource = choices.Select(c => LengthText(key, c)).ToList(), SelectedIndex = Array.IndexOf(choices, now), Width = 164 };
            ToolTip.SetTip(box, "Longer sounds end there with a short fade. Only in the mapset: AHS plays them whole");
            box.SelectionChanged += (_, _) =>
            {
                if (box.SelectedIndex < 0 || choices[box.SelectedIndex] == now) return;
                var limits = new Dictionary<string, double>(s.Limits);
                foreach (string k in Meant(key)) if (choices[box.SelectedIndex] is > 0 and var limit) limits[k] = limit; else limits.Remove(k);
                Update(s with { Limits = limits });
            };
            _lengths[key] = (box, choices);
            return box;
        }
        // A row picked by a click outside its lists: Ctrl adds one, Shift all up to it, as the track heads do.
        var rows = new Dictionary<string, Grid>();
        void ShowPicked() { foreach (var (k, row) in rows) row.Background = _picked.Contains(k) ? Look.AccentSoftBrush : Brushes.Transparent; }
        Grid Pick(string key, Grid row)
        {
            rows[key] = row;
            row.PointerPressed += (_, e) =>
            {
                // Its lists are not the row, neither closed nor open: a choice in them is for every row picked.
                if (!e.IsIn(row) || (e.Source as Visual)?.FindAncestorOfType<ComboBox>(includeSelf: true) is not null || !e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) return;
                bool ctrl = e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Control), shift = e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Shift);
                int from = Array.IndexOf(keys, _pickedLast ?? key), to = Array.IndexOf(keys, key);
                if (shift && from >= 0) _picked.UnionWith(keys[Math.Min(from, to)..(Math.Max(from, to) + 1)]);
                else if (ctrl) { if (!_picked.Remove(key)) _picked.Add(key); }
                else { bool only = _picked.Count == 1 && _picked.Contains(key); _picked.Clear(); if (!only) _picked.Add(key); }
                _pickedLast = key;
                ShowPicked();
                e.Handled = true;
            };
            return row;
        }
        var laneRows = new List<Control> { TableRow(Header("Track"), Header("Hits"), Header("Sample set"), Header("Sound"), Header("Length"), Header("Plays")) };
        foreach (var lane in p.Lanes)
        {
            var slot = OsuEndpoints.SlotFor(p, s, lane.Id);
            var (set, sound) = Slot(lane.Id, slot);
            int hits = p.Hits.Count(h => !h.Silent && string.Equals(h.Instrument, lane.Id, StringComparison.OrdinalIgnoreCase));
            string sample = string.Join(", ", p.LaneSamples(lane.Id).Files.Select(Path.GetFileName));
            if (_studio.Mutes.Muted.Contains(lane.Id)) sample = "muted (skipped)";
            var sk = Timeline.Paints.Of(lane);
            laneRows.Add(Pick(lane.Id, TableRow(Named(TrackNames.Of(lane), Color.FromRgb(sk.Red, sk.Green, sk.Blue)), Column($"{hits}"), set, sound, Length(lane.Id),
                                  new TextBlock { Text = sample.Length == 0 ? "no sample" : sample, FontSize = 11, Foreground = sample.Length == 0 ? Look.FaintBrush : Look.MutedBrush, TextTrimming = TextTrimming.CharacterEllipsis })));
        }

        // MIDI tracks: each note bounced by the track's instrument, placed like a lane's hits.
        foreach (var track in MidiTracks.Read(p).Tracks)
        {
            var slot = OsuEndpoints.SlotFor(p, s, track.Lane);
            var (set, sound) = Slot(track.Lane, slot);
            var instrument = Chains.Read(p).Of(track.Lane).Instrument;
            string what = track.Muted || _studio.Mutes.Muted.Contains(track.Lane) ? "muted (skipped)" : instrument is null ? "no instrument (skipped)" : instrument.Name;
            laneRows.Add(Pick(track.Lane, TableRow(Named(track.Name, Look.MidiDefault), Column($"{MidiTracks.Played(track).Count} notes"), set, sound, Length(track.Lane),
                                  new TextBlock { Text = what, FontSize = 11, Foreground = instrument is null || track.Muted ? Look.FaintBrush : Look.MutedBrush, TextTrimming = TextTrimming.CharacterEllipsis })));
        }
        _root.Children.Add(Card("Tracks", "Hits at one moment are mixed into one file. Higher tracks pick the sample set.", [.. laneRows]));
        ShowPicked();

        // ---- Options ----
        var mode = new ComboBox
        {
            ItemsSource = new[] { "Smart: only objects that get a hitsound change", "Overwrite everything: clear every object's hitsounds first" },
            SelectedIndex = s.Mode == CopyMode.Smart ? 0 : 1, MinWidth = 380,
        };
        mode.SelectionChanged += (_, _) => { var m = mode.SelectedIndex == 0 ? CopyMode.Smart : CopyMode.OverwriteEverything; if (m != s.Mode) Update(s with { Mode = m, HitsOnNoObject = m == CopyMode.Smart && s.HitsOnNoObject }); };
        var noObject = new CheckBox { Content = "Hits off objects play on slider ticks", IsChecked = s.HitsOnNoObject, IsEnabled = s.Mode == CopyMode.Smart };
        ToolTip.SetTip(noObject, "6 dB quieter than the hits. Without a tick at that moment they are dropped");
        noObject.IsCheckedChanged += (_, _) => Update(s with { HitsOnNoObject = noObject.IsChecked == true });
        // Volume: green lines carry it; a quieter sound sharing a moment has its level baked into its file, in these steps.
        double[] tolerances = [0, 0.5, 1, 2];
        var tolerance = new ComboBox
        {
            ItemsSource = new[] { "Exact", "0.5 dB steps", "1 dB steps", "2 dB steps" },
            SelectedIndex = Math.Max(0, Array.FindIndex(tolerances, t => Math.Abs(t - s.LevelStepDb) < 1e-9)), MinWidth = 160,
        };
        ToolTip.SetTip(tolerance, "How exactly a quieter sound at one moment keeps its level (off by half a step at most). Finer steps need more files");
        tolerance.SelectionChanged += (_, _) => { double t = tolerances[Math.Max(0, tolerance.SelectedIndex)]; if (Math.Abs(t - s.LevelStepDb) > 1e-9) Update(s with { LevelStepDb = t }); };
        var trimPeaks = new CheckBox { Content = "Trim late peaks (over 5 ms)", IsChecked = s.TrimLatePeaks };
        trimPeaks.IsCheckedChanged += (_, _) => Update(s with { TrimLatePeaks = trimPeaks.IsChecked == true });
        var muteEnds = new CheckBox { Content = "Mute slider ends with no hit", IsChecked = s.MuteSliderEnds };
        muteEnds.IsCheckedChanged += (_, _) => Update(s with { MuteSliderEnds = muteEnds.IsChecked == true });
        var muteSlides = new CheckBox { Content = "Mute slider slides", IsChecked = s.MuteSliderSlides };
        ToolTip.SetTip(muteSlides, "Adds an empty sliderslide file for every sample set and number the export uses. Off: removed on the next write");
        muteSlides.IsCheckedChanged += (_, _) => Update(s with { MuteSliderSlides = muteSlides.IsChecked == true });
        // The preview difficulty: every sound on its own object, to hear them in the osu! editor (hs-preview).
        var preview = new CheckBox { Content = "Write the preview difficulty (hs-preview)", IsChecked = s.PreviewDifficulty };
        ToolTip.SetTip(preview, "Hear the hitsounds in the osu! editor. Off: removed on the next write");
        preview.IsCheckedChanged += (_, _) => Update(s with { PreviewDifficulty = preview.IsChecked == true });

        // Sample files: WAV as they are, at a lower rate, in mono; or OGG Vorbis (small, keeps the timing).
        var f = s.Format;
        (string Name, string Kind, int Rate)[] kinds =
        [
            ("WAV, as they are", "wav", 0), ("WAV 44.1 kHz", "wav", 44100), ("WAV 22.05 kHz", "wav", 22050),
            ("OGG Vorbis", "ogg", 0), ("OGG Vorbis 22.05 kHz", "ogg", 22050),
        ];
        int kindIndex = Math.Max(0, Array.FindIndex(kinds, k => k.Kind == f.Kind && k.Rate == f.SampleRate));
        var kind = new ComboBox { ItemsSource = kinds.Select(k => k.Name).ToList(), SelectedIndex = kindIndex, MinWidth = 260 };
        var mono = new CheckBox { Content = "Mono", IsChecked = f.Mono };
        double[] qualities = [0, 0.2, 0.4, 0.6, 0.8, 1.0];
        var quality = new ComboBox
        {
            ItemsSource = qualities.Select(q => $"Quality {q * 10:0} (~{SampleFormat.OggKbps(q):0} kbps)").ToList(),
            SelectedIndex = Math.Max(0, Array.FindIndex(qualities, q => Math.Abs(q - f.OggQuality) < 0.05)), IsVisible = f.Kind == "ogg",
        };
        ToolTip.SetTip(quality, "Vorbis quality (stereo at 44.1 kHz; mono takes less)");
        var centres = new TextBlock { FontSize = 11, Foreground = Look.MutedBrush, TextWrapping = TextWrapping.Wrap };
        var monoRow = Option("", centres);
        SampleFormat Picked()
        {
            var k = kinds[Math.Max(0, kind.SelectedIndex)];
            return new(k.Kind, k.Rate, mono.IsChecked == true, qualities[Math.Max(0, quality.SelectedIndex)]);
        }
        async void SayMono()
        {
            var picked = Picked();
            quality.IsVisible = picked.Kind == "ogg";
            monoRow.IsVisible = picked.Mono;
            int mine = ++_readings;
            // A dry run that is running writes the files again.
            if (!picked.Mono || _busy || _studio.Job?.What == "osu! dry run") { centres.Text = "Mono centres files that are panned or wide."; return; }
            string staged = StagedSounds(p);
            if (MonoText(staged, () => false) is { } known) { centres.Text = known; return; }
            // There may be thousands, so not on this thread.
            centres.Text = "Mono centres files that are panned or wide: looking for them…";
            string? text = await Task.Run(() => MonoText(staged, () => mine == Volatile.Read(ref _readings)));
            if (text is not null && mine == _readings) centres.Text = text;
        }
        void SaveFormat() { SayMono(); if (Picked() != s.Format) Update(s with { Format = Picked() }); }
        kind.SelectionChanged += (_, _) => SaveFormat();
        mono.IsCheckedChanged += (_, _) => SaveFormat();
        quality.SelectionChanged += (_, _) => SaveFormat();
        SayMono();
        var ticks = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 18, LineSpacing = 2, Children = { noObject, muteEnds, muteSlides, trimPeaks, preview } };
        _root.Children.Add(Card("Options", null,
            Option("Objects", mode), Option("", ticks), Option("Default hitnormal", OwnHitnormal(p, s)), Option("", UnderSynths(s)), Option("Volume", tolerance),
            Option("Files", Row(kind, mono, quality)), monoRow));

        // ---- Dry run, write, backups ----
        var dryRun = new Button { Content = _busy ? "Working…" : "Dry run", IsEnabled = !_busy && mapset is not null && s.Difficulties.Count > 0, MinWidth = 96, HorizontalContentAlignment = HorizontalAlignment.Center };
        // One gold button at a time: Write, while there is a result to write.
        if (_result is not (Result.Ready or Result.Written or Result.Asking)) dryRun.Classes.Add("primary");
        ToolTip.SetTip(dryRun, "Works on copies: the mapset is not changed");
        dryRun.Click += (_, _) => DryRun();
        dryRun.Margin = new Thickness(16, 0, 0, 0);
        var footer = new DockPanel();
        DockPanel.SetDock(dryRun, Dock.Right);
        footer.Children.Add(dryRun);
        if (mapset is null || s.Difficulties.Count == 0)
        {
            var missing = new TextBlock { Text = mapset is null ? "Pick a mapset" : "Tick a difficulty", FontSize = 11, Foreground = Look.FaintBrush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0) };
            DockPanel.SetDock(missing, Dock.Right);
            footer.Children.Add(missing);
        }
        (_gauge.Parent as Panel)?.Children.Remove(_gauge);
        footer.Children.Add(_gauge);
        _footer.Child = footer;
        var backups = MapsetApply.Backups(OsuEndpoints.WorkFolder(p), out var unreadable);
        if (backups.Count + unreadable.Count > 0)
        {
            var backupRows = new List<Control>();
            foreach (string folder in unreadable)
            {
                var show = new Button { Content = "Show folder" };
                show.Click += (_, _) => Shell.Reveal(folder);
                backupRows.Add(Row(show, new TextBlock
                {
                    Text = $"The backup {Path.GetFileName(folder)} can't be restored: its list is damaged or missing. While it is there, AHS cleans up no old samples and no older backups. Move the folder elsewhere if you don't need it.",
                    Foreground = Look.FlagBrush, FontSize = 11, TextWrapping = TextWrapping.Wrap,
                }));
            }
            foreach (var (folder, manifest) in backups)
            {
                var restore = new Button { Tag = ChangesMapset, Content = manifest.Restored ? "Restored" : "Restore", IsEnabled = !manifest.Restored };
                restore.Click += (_, _) => Restore(folder);
                backupRows.Add(Row(restore, Look.Dim($"{manifest.Time.ToLocalTime():g} · {Path.GetFileName(manifest.MapsetFolder)} · {manifest.Created.Count} new, {manifest.Replaced.Count} replaced, {manifest.Removed.Count} removed", 11)));
            }
            _root.Children.Add(Card("Backups", null, [.. backupRows]));
        }
        BuildSilent(s);
        BuildResult();
        Measure(p, s with { MapsetFolder = mapset });
    }

    // ---- The project's own hitnormal ------------------------------------------------------------

    private Control OwnHitnormal(ProjectSession p, OsuEndpoints.OsuSettings s)
    {
        string? file = OsuEndpoints.HitnormalFile(p, s);
        bool there = file is not null && File.Exists(file);
        var name = new TextBlock { Text = file is null ? "Pick a sample…" : Path.GetFileName(file), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 220 };
        var pick = new Button { Content = name };
        ToolTip.SetTip(pick, "Plays under hits that have no hitnormal, such as a lone snare or clap. Without one the player's skin's plays; here you hear yours");
        pick.Click += async (_, _) =>
        {
            if (await SamplePicking.Pick(this, _studio, "Default hitnormal") is { } path && !_busy) Update(OsuEndpoints.WithHitnormal(P, Settings, path));
        };
        if (file is null) return pick;
        var remove = new Button { Content = "Remove" };
        remove.Click += (_, _) => Update(OsuEndpoints.WithHitnormal(P, Settings, null));
        if (!there) return Row(pick, remove, new TextBlock { Text = "not there any more: the skin's plays", FontSize = 11, Foreground = Look.FlagBrush, VerticalAlignment = VerticalAlignment.Center });
        var play = new Button { Content = "Play" };
        play.Click += (_, _) => _studio.Preview(file, gainDb: 20 * Math.Log10(Settings.Hitnormal.Level));
        var level = new NumberField("Volume of the default hitnormal", s.Hitnormal.Level * 100, 1, 100, 5, 1, v => $"{v:0} %", "Volume, against the loudest sound at that moment (drag, wheel or type)")
        { Bar = true, MinWidth = 64, Plain = v => $"{v:0}", VerticalAlignment = VerticalAlignment.Center };
        // The window is built again: the new field takes the keyboard, so the wheel and the arrow keys go on.
        level.Committed += v => { Update(Settings with { Hitnormal = Settings.Hitnormal with { Level = Math.Round(v) / 100 } }); _level?.Focus(); };
        _level = level;
        return Row(pick, play, remove, level);
    }
    private NumberField? _level;

    private CheckBox UnderSynths(OsuEndpoints.OsuSettings s)
    {
        var under = new CheckBox { Content = "Also quietly under clicks with only a synth", IsChecked = s.Hitnormal.UnderSynths, IsEnabled = s.Hitnormal.Sample is not null };
        ToolTip.SetTip(under, $"{-DefaultHitnormal.UnderSynthsDb:0} dB quieter than under the other hits");
        under.IsCheckedChanged += (_, _) => Update(Settings with { Hitnormal = Settings.Hitnormal with { UnderSynths = under.IsChecked == true } });
        return under;
    }

    // ---- Clicks without a sound ----------------------------------------------------------------

    private const int FewClicks = 12, MostClicks = 400;

    /// <summary>A card with the clicks nothing of the project plays on, each a button that goes there: shown from the first dry run on.</summary>
    private void BuildSilent(OsuEndpoints.OsuSettings s)
    {
        if (_kept is not { } kept || _busy || !string.Equals(kept.Plan.Options.MapsetFolder, s.MapsetFolder, StringComparison.OrdinalIgnoreCase)) return;
        var rows = new List<Control>();
        foreach (var d in kept.Plan.Difficulties.Where(d => s.Difficulties.Contains(d.FileName, StringComparer.OrdinalIgnoreCase)))
        {
            if (kept.Clicks.GetValueOrDefault(d.FileName) is not { Silent: { Count: > 0 } silent } found) continue;
            bool whole = kept.Whole.Contains(d.FileName) || silent.Count <= FewClicks + 2;
            var times = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 4, LineSpacing = 4 };
            static Button Small(string text) => new() { Content = text, FontSize = 11, Padding = new Thickness(7, 2), MinHeight = 0, MinWidth = 0 };
            foreach (double ms in silent.Take(whole ? MostClicks : FewClicks))
            {
                var go = Small(OsuTime(ms));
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
                var more = Small(whole ? "Show fewer" : $"Show all {silent.Count:N0}");
                more.Click += (_, _) => { if (!kept.Whole.Remove(d.FileName)) kept.Whole.Add(d.FileName); Build(); };
                if (whole && silent.Count > MostClicks) times.Children.Add(Look.Dim($"and {silent.Count - MostClicks:N0} more", 11));
                times.Children.Add(more);
            }
            var name = new TextBlock { Text = d.Version, FontSize = 12, Foreground = Look.InkBrush, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 3, 8, 0) };
            ToolTip.SetTip(name, d.Version);
            var count = new TextBlock { Text = $"{silent.Count:N0} of {found.Clicks:N0}", FontSize = 12, Foreground = Look.MutedBrush, Margin = new Thickness(0, 3, 0, 0) };
            Grid.SetColumn(count, 1);
            Grid.SetColumn(times, 2);
            rows.Add(new Grid { ColumnDefinitions = new("150,108,*"), Children = { name, count, times } });
        }
        if (rows.Count > 0) _root.Children.Insert(0, Card("Clicks without a sound of yours", "A time shows it in the timeline", [.. rows]));
    }

    /// <summary>A moment as the osu! editor writes it: "01:23:456".</summary>
    internal static string OsuTime(double ms)
    {
        int t = (int)Math.Round(Math.Abs(ms));
        return FormattableString.Invariant($"{(ms < 0 && t > 0 ? "-" : "")}{t / 60000:00}:{t / 1000 % 60:00}:{t % 1000:000}");
    }

    // ---- The result: a strip over the settings ---------------------------------------------

    /// <summary>What the strip over the settings shows.</summary>
    private enum Result { None, Asking, Running, Ready, OutOfDate, Written, Stopped }
    private Result _result;
    private ApplyPlan? _plan;
    private ExportSummary? _summary;
    private WriteResult? _written;
    private string _stopped = "";
    private bool _allWarnings;

    /// <summary>A setting or the mapset changed: what the last dry run found no longer holds, and cannot be written.</summary>
    private void Outdate()
    {
        if (_result == Result.Ready) _result = Result.OutOfDate;
        else if (_result is Result.Written or Result.Stopped or Result.Asking) _result = Result.None;
    }

    private void ShowResult(Result result)
    {
        _result = result;
        Build();
        // The strip is over the settings: brought into view, wherever they were scrolled to.
        Dispatcher.UIThread.Post(() => _scroll.Offset = default, DispatcherPriority.Loaded);
    }

    private static TextBlock Line(string text, IBrush colour, double size = 12) => new() { Text = text, Foreground = colour, FontSize = size, TextWrapping = TextWrapping.Wrap };

    /// <summary>A title with its buttons at the right end.</summary>
    private static DockPanel Head(string title, IBrush colour, params Control[] buttons)
    {
        var right = Row(buttons);
        DockPanel.SetDock(right, Dock.Right);
        return new DockPanel { Children = { right, new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = colour, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap } } };
    }

    private void BuildResult()
    {
        _report.Children.Clear();
        _report.Opacity = 1;
        switch (_result)
        {
            case Result.Asking: Ask(); break;
            case Result.Running:
                // The window shows the job's bar too, with its own Cancel.
                var stop = new Button { Content = "Cancel" };
                stop.Click += (_, _) => _studio.CancelJob();
                _report.Children.Add(Head("Dry run: rendering and exporting on copies…", Look.InkBrush, stop));
                _report.Children.Add(_bar);
                break;
            case Result.Stopped: _report.Children.Add(Head(_stopped, Look.ErrorBrush)); break;
            case Result.Ready or Result.OutOfDate when _summary is { } found: Found(found, _result == Result.Ready); break;
            case Result.Written when _written is { } done: Written(done); break;
        }
        if (_report.Children.Count > 0) _root.Children.Insert(0, _reportCard);
    }

    /// <summary>What the dry run found: the numbers, dropped hits, then the other warnings.</summary>
    private void Found(ExportSummary found, bool current)
    {
        if (!current) _report.Children.Add(Head("Out of date: something changed since this dry run", Look.FlagBrush));
        else if (found.Files == 0) _report.Children.Add(Head("Dry run done: nothing in the mapset would change", Look.InkBrush));
        else
        {
            var write = new Button { Tag = ChangesMapset, Content = $"Write {found.Files} file{(found.Files == 1 ? "" : "s")} into the mapset", Classes = { "primary" } };
            write.Click += (_, _) => Write();
            ToolTip.SetTip(write, "Backs up every file it replaces or removes first. Close the map in the osu! editor");
            _report.Children.Add(Head("Dry run done", Look.InkBrush, write));
        }
        var body = new StackPanel { Spacing = 6, Opacity = current ? 1 : 0.55 };
        _report.Children.Add(body);
        foreach (string dropped in found.DroppedLines) body.Children.Add(Line(dropped, Look.FlagBrush, 13));
        if (_withoutTiming is not null) body.Children.Add(Line("The map's timing changed and the project still has the old one: hits off the new timing land on no object.", Look.FlagBrush));
        body.Children.Add(Line($"{found.FilesText}  ·  {found.HitsText}", Look.InkBrush, 13));
        foreach (var d in _plan!.Difficulties.Where(d => d.Error is null))
            body.Children.Add(Look.Dim(d.WillWrite ? $"{d.Version}: {d.ObjectsChanged:N0} objects change" : $"{d.Version}: not written ({(d.TimingSafe ? "nothing in it changes" : "its timing would change")})", 12));
        if (found.Warnings.Count == 0) return;
        const int few = 4;
        body.Children.Add(Line($"{found.Warnings.Count} warning{(found.Warnings.Count == 1 ? "" : "s")}", Look.InkBrush));
        foreach (string w in found.Warnings.Take(_allWarnings ? int.MaxValue : few)) body.Children.Add(Line(w, Look.FlagBrush));
        if (found.Warnings.Count <= few) return;
        var more = new Button { Content = _allWarnings ? "Show fewer" : $"Show all {found.Warnings.Count}" };
        more.Click += (_, _) => { _allWarnings = !_allWarnings; Build(); };
        body.Children.Add(Row(more));
    }

    private void Written(WriteResult done)
    {
        var show = new Button { Content = "Show backup" };
        show.Click += (_, _) => Shell.Reveal(done.BackupFolder);
        var back = new Button { Tag = ChangesMapset, Content = "Restore the mapset" };
        ToolTip.SetTip(back, "Puts the mapset back as it was before this write");
        back.Click += (_, _) => Restore(done.BackupFolder);
        _report.Children.Add(Head("Written", Look.InkBrush, show, back));
        _report.Children.Add(Line($"{done.Created} new, {done.Replaced} replaced, {done.Removed} removed{(_summary is { } s ? $"  ·  {s.HitsText}" : "")}", Look.InkBrush, 13));
        _report.Children.Add(Look.Dim("Reload the map in the osu! editor to hear it.", 12));
        if (_cleaned is not { } c) return;
        var went = new[] { (c.Sounds, "rendered sound"), (c.Backups, "older backup") }.Where(x => x.Item1 > 0).Select(x => $"{x.Item1:N0} {x.Item2}{(x.Item1 == 1 ? "" : "s")}");
        _report.Children.Add(Look.Dim($"Cleaned up {string.Join(" and ", went)} that nothing needs any more: {ExportSummary.Size(c.Bytes)}.", 12));
    }

    private void Restore(string backup)
    {
        try { OsuEndpoints.Restore(P, backup); _studio.Say("Mapset restored from the backup.", info: true); Outdate(); Build(); }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException) { _studio.Say(e.Message); }
    }

    // ---- The map's timing --------------------------------------------------------------------

    /// <summary>
    /// Before a dry run or a write: true when the map's timing is the project's, or the user already chose to go on without it.
    /// Otherwise the strip asks, and nothing runs.
    /// </summary>
    private bool TimingIsSettled()
    {
        if (_follower is null) return true;
        var now = _follower.LookNow();
        if (now.State != TimingState.Changed) { _withoutTiming = null; return true; }
        if (_withoutTiming == now.What) return true;
        ShowResult(Result.Asking);
        return false;
    }

    private void Ask()
    {
        if (_follower is not { State: { State: TimingState.Changed } now }) { _result = Result.None; return; }
        var update = new Button { Content = "Update and dry run", Classes = { "primary" } };
        update.Click += (_, _) =>
        {
            _follower.Update();
            OsuEndpoints.SetSettings(P, Settings);      // a dry run from before no longer matches
            if (_follower.State.State != TimingState.Changed) DryRun(); else ShowResult(Result.None);
        };
        var skip = new Button { Content = "Dry run with the old timing" };
        skip.Click += (_, _) => { _withoutTiming = now.What; DryRun(); };
        _report.Children.Add(Head("The map's timing changed", Look.FlagBrush, skip, update));
        _report.Children.Add(Line($"{now.What}: {_follower.Plan?.Moving}.", Look.InkBrush, 13));
        _report.Children.Add(Look.Dim("Without the update, hits off the new timing land on no object and are dropped.", 12));
    }

    // ---- Dry run and write ---------------------------------------------------------------------

    private void DryRun()
    {
        if (!TimingIsSettled()) return;
        _busy = true;
        (_plan, _summary, _written, _allWarnings) = (null, null, null, false);       // nothing old stays to look current
        _bar.Value = 0;
        ShowResult(Result.Running);
        var p = P;
        bool cancelled = false;
        void Moved() { if (_studio.Job is { } j) (_bar.Value, cancelled) = (j.Fraction, cancelled || !j.CanCancel); }
        _studio.JobChanged += Moved;
        _ = Run();
        async Task Run()
        {
            var mutes = _studio.Mutes;
            string? error = null;
            string state = "";
            var result = await _studio.RunJob("osu! dry run", (progress, cancel) =>
            {
                try
                {
                    using var room = _studio.Engine.MakeRoom(p, () => ReferenceEquals(_studio.Project, p));
                    _studio.Plugins.KeepSettings();         // what open plug-in windows show now belongs to it
                    state = KeptDryRun.StateOf(_studio, p);
                    var (plan, _) = OsuEndpoints.DryRun(p, _studio.Plugins, progress, cancel, mutes);
                    return ((ApplyPlan Plan, ExportSummary Summary)?)(plan, ExportSummary.Of(plan));
                }
                catch (Exception e) { error = e.Message; throw; }       // said in the strip too, where the user is looking
            });
            _studio.JobChanged -= Moved;
            _busy = false;
            if (result is { } r) (_plan, _summary, _kept) = (r.Plan, r.Summary, _studio.DryRuns[p.OutDir] = new KeptDryRun(r.Plan, r.Summary, state));
            else _stopped = cancelled ? "Dry run cancelled. Nothing was changed." : $"The dry run failed: {error ?? "try again"}";
            ShowResult(result is null ? Result.Stopped : Result.Ready);
            Shell.Flash(this);
        }
    }

    private void Write()
    {
        if (!TimingIsSettled()) return;
        try
        {
            var result = _studio.History.Aside(() => OsuEndpoints.Write(P));
            _studio.Changed();      // lanes may play the project's own copies of their samples now
            _studio.Say($"Written: {result.Created} new, {result.Replaced} replaced, {result.Removed} removed.", info: true, reveal: result.BackupFolder);
            (_written, _cleaned) = (result, null);
            ShowResult(Result.Written);
            CleanUp(P, _plan!.Options.MapsetFolder);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _studio.Say(e.Message);
            _stopped = $"Not written: {e.Message}";
            ShowResult(Result.Stopped);
        }
        Shell.Flash(this);
    }

    private OsuEndpoints.Cleaned? _cleaned;

    /// <summary>What the write left behind that nothing needs, beside the window; the strip says what went.</summary>
    private async void CleanUp(ProjectSession p, string mapset)
    {
        var cleaned = await Task.Run(() => OsuEndpoints.CleanUp(p, mapset));
        if (_result != Result.Written || cleaned is { Backups: 0, Sounds: 0 }) return;
        _cleaned = cleaned;
        Build();
    }
}
