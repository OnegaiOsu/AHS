using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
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
    /// <summary>A muted count or range in a fixed column, so the rows' controls line up.</summary>
    private static TextBlock Column(string text) => new() { Text = text, FontSize = 12, Foreground = Look.MutedBrush, Width = 84, VerticalAlignment = VerticalAlignment.Center };

    private readonly Studio _studio;
    private readonly StackPanel _root = new() { Spacing = 12, Margin = new Thickness(16) };
    private readonly StackPanel _report = new() { Spacing = 6 };
    /// <summary>The dry run's result, in a card of its own (kept: the report outlives a rebuild).</summary>
    private readonly Border _reportCard;
    /// <summary>The bar under the sections: Dry run, and what it does.</summary>
    private readonly Border _footer = new() { Background = Look.SurfaceBrush, BorderBrush = Look.LineBrush, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(16, 10) };
    /// <summary>The tag of the buttons that write to the mapset.</summary>
    private const string ChangesMapset = "changes the mapset";
    private bool _busy;
    private bool _planned;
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
        MinWidth = 640;       // the lane columns and the footer need this much; narrower scrolls
        MinHeight = 480;
        Background = Look.BgBrush;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var layout = new DockPanel();
        DockPanel.SetDock(_footer, Dock.Bottom);
        layout.Children.Add(_footer);
        layout.Children.Add(new ScrollViewer { Content = _root });
        Content = layout;
        // Esc closes, but not under a running dry run. Enter presses nothing here, not even the focused Write or
        // Restore: those change the mapset, so they take a click (or Space).
        DialogKeys.Attach(this, stay: () => _busy);
        AddHandler(Avalonia.Input.InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter && e.Source is Button { Tag: ChangesMapset }) e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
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

    /// <summary>The lanes table's columns: name, count, sample set, sound, what plays.</summary>
    private const string LaneColumns = "170,80,128,128,*";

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
    /// <summary>The last dry run's files that are panned or wide (cached by the folder's time).</summary>
    private static (string Folder, DateTime Time, (int Panned, int Total, bool WasMono) Result)? _stereo;

    private static (int Panned, int Total, bool WasMono) StereoFiles(string folder)
    {
        var time = Directory.GetLastWriteTimeUtc(folder);
        if (_stereo is { } c && c.Folder == folder && c.Time == time) return c.Result;
        int panned = 0, total = 0, stereo = 0;
        foreach (string file in Directory.EnumerateFiles(folder).Where(x => new[] { ".wav", ".mp3", ".ogg" }.Contains(Path.GetExtension(x).ToLowerInvariant())))
        {
            try
            {
                var audio = HSAssist.Core.Audio.AudioFile.Read(file);
                total++;
                if (audio.ChannelCount > 1) stereo++;
                if (HSAssist.Osu.SampleChecks.StereoShare(audio) > 0.05) panned++;
            }
            catch (Exception e) when (e is IOException or InvalidDataException or FormatException or NotSupportedException) { }
        }
        var result = (panned, total, total > 0 && stereo == 0);
        _stereo = (folder, time, result);
        return result;
    }

    /// <summary>A sample file's length, rate and channels (WAV and MP3 by their header; OGG decoded).</summary>
    private static (double Seconds, int Rate, int Channels) Measure(string file)
    {
        if (file.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase))
        {
            var audio = HSAssist.Core.Audio.AudioFile.Read(file);
            return (audio.Length / (double)audio.SampleRate, audio.SampleRate, audio.ChannelCount);
        }
        using var reader = new NAudio.Wave.AudioFileReader(file);
        return (reader.TotalTime.TotalSeconds, reader.WaveFormat.SampleRate, reader.WaveFormat.Channels);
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
        var mapsets = new ComboBox { MinWidth = 520, MaxDropDownHeight = 420 };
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
        var mapsetRows = new List<Control> { Row(search, mapsets) };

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
        var laneRows = new List<Control> { TableRow(Header("Lane"), Header("Hits"), Header("Sample set"), Header("Sound"), Header("Plays")) };
        foreach (var lane in p.Lanes)
        {
            var slot = OsuEndpoints.SlotFor(p, s, lane.Id);
            var set = new ComboBox { ItemsSource = Enum.GetNames<OsuSampleSet>(), SelectedIndex = (int)slot.Set, Width = 120 };
            var sound = new ComboBox { ItemsSource = Enum.GetNames<OsuHitsound>(), SelectedIndex = (int)slot.Sound, Width = 120 };
            void Save() => Update(s with { Slots = new(s.Slots) { [lane.Id] = new((OsuSampleSet)set.SelectedIndex, (OsuHitsound)sound.SelectedIndex) } });
            set.SelectionChanged += (_, _) => { if (set.SelectedIndex != (int)slot.Set) Save(); };
            sound.SelectionChanged += (_, _) => { if (sound.SelectedIndex != (int)slot.Sound) Save(); };
            int hits = p.Hits.Count(h => !h.Silent && string.Equals(h.Instrument, lane.Id, StringComparison.OrdinalIgnoreCase));
            string sample = string.Join(", ", p.LaneSamples(lane.Id).Files.Select(Path.GetFileName));
            if (_studio.Mutes.Muted.Contains(lane.Id)) sample = "muted (skipped)";
            var sk = Timeline.Paints.Of(lane);
            laneRows.Add(TableRow(Named(lane.Name ?? lane.Id, Color.FromRgb(sk.Red, sk.Green, sk.Blue)), Column($"{hits}"), set, sound,
                                  new TextBlock { Text = sample.Length == 0 ? "no sample" : sample, FontSize = 11, Foreground = sample.Length == 0 ? Look.FaintBrush : Look.MutedBrush, TextTrimming = TextTrimming.CharacterEllipsis }));
        }

        // MIDI tracks: each note bounced by the track's instrument, placed like a lane's hits.
        foreach (var track in MidiTracks.Read(p).Tracks)
        {
            var slot = OsuEndpoints.SlotFor(p, s, track.Lane);
            var set = new ComboBox { ItemsSource = Enum.GetNames<OsuSampleSet>(), SelectedIndex = (int)slot.Set, Width = 120 };
            var sound = new ComboBox { ItemsSource = Enum.GetNames<OsuHitsound>(), SelectedIndex = (int)slot.Sound, Width = 120 };
            void Save() => Update(s with { Slots = new(s.Slots) { [track.Lane] = new((OsuSampleSet)set.SelectedIndex, (OsuHitsound)sound.SelectedIndex) } });
            set.SelectionChanged += (_, _) => { if (set.SelectedIndex != (int)slot.Set) Save(); };
            sound.SelectionChanged += (_, _) => { if (sound.SelectedIndex != (int)slot.Sound) Save(); };
            var instrument = Chains.Read(p).Of(track.Lane).Instrument;
            string what = track.Muted || _studio.Mutes.Muted.Contains(track.Lane) ? "muted (skipped)" : instrument is null ? "no instrument (skipped)" : instrument.Name;
            laneRows.Add(TableRow(Named(track.Name, Look.MidiDefault), Column($"{MidiTracks.Played(track).Count} notes"), set, sound,
                                  new TextBlock { Text = what, FontSize = 11, Foreground = instrument is null || track.Muted ? Look.FaintBrush : Look.MutedBrush, TextTrimming = TextTrimming.CharacterEllipsis }));
        }
        _root.Children.Add(Card("Lanes", "Hits at one moment are mixed into one file. Higher lanes pick the sample set.", [.. laneRows]));

        // ---- Options ----
        var mode = new ComboBox
        {
            ItemsSource = new[] { "Smart: only objects that get a hitsound change", "Overwrite everything: clear every object's hitsounds first" },
            SelectedIndex = s.Mode == CopyMode.Smart ? 0 : 1, MinWidth = 380,
        };
        mode.SelectionChanged += (_, _) => { var m = mode.SelectedIndex == 0 ? CopyMode.Smart : CopyMode.OverwriteEverything; if (m != s.Mode) Update(s with { Mode = m, HitsOnNoObject = m == CopyMode.Smart && s.HitsOnNoObject }); };
        var noObject = new CheckBox { Content = "Hits off objects play on slider ticks and bodies", IsChecked = s.HitsOnNoObject, IsEnabled = s.Mode == CopyMode.Smart };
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
        // The preview difficulty: every sound on its own object, to hear them in the osu! editor (hs-preview).
        var preview = new CheckBox { Content = "Write the preview difficulty (hs-preview)", IsChecked = s.PreviewDifficulty };
        ToolTip.SetTip(preview, "Hear the hitsounds in the osu! editor. Off: removed on the next write");
        preview.IsCheckedChanged += (_, _) => Update(s with { PreviewDifficulty = preview.IsChecked == true });

        // Sample files: WAV as they are, at a lower rate, in mono; OGG Vorbis (small, keeps the
        // timing); or MP3 (smaller, but its start silence breaks the 5 ms rule). The estimate reads
        // the last dry run's files.
        var f = s.Format;
        (string Name, string Kind, int Rate)[] kinds =
        [
            ("WAV, as they are", "wav", 0), ("WAV 44.1 kHz", "wav", 44100), ("WAV 22.05 kHz", "wav", 22050),
            ("OGG Vorbis", "ogg", 0), ("OGG Vorbis 22.05 kHz", "ogg", 22050),
            ("MP3 (not for ranked: adds ~25 ms of silence)", "mp3", 0),
        ];
        int kindIndex = Math.Max(0, Array.FindIndex(kinds, k => k.Kind == f.Kind && (k.Kind == "mp3" || k.Rate == f.SampleRate)));
        var kind = new ComboBox { ItemsSource = kinds.Select(k => k.Name).ToList(), SelectedIndex = kindIndex, MinWidth = 260 };
        var mono = new CheckBox { Content = "Mono", IsChecked = f.Mono };
        int[] rates = [96, 128, 192, 256, 320];
        var kbps = new ComboBox { ItemsSource = rates.Select(r => $"{r} kbps").ToList(), SelectedIndex = Math.Max(0, Array.IndexOf(rates, f.Mp3Kbps)), IsVisible = f.Kind == "mp3" };
        double[] qualities = [0, 0.2, 0.4, 0.6, 0.8, 1.0];
        var quality = new ComboBox
        {
            ItemsSource = qualities.Select(q => $"Quality {q * 10:0} (~{SampleFormat.OggKbps(q):0} kbps)").ToList(),
            SelectedIndex = Math.Max(0, Array.FindIndex(qualities, q => Math.Abs(q - f.OggQuality) < 0.05)), IsVisible = f.Kind == "ogg",
        };
        ToolTip.SetTip(quality, "Vorbis quality (stereo at 44.1 kHz; mono takes less)");
        var estimate = new TextBlock { FontSize = 11, Foreground = Look.MutedBrush, TextWrapping = TextWrapping.Wrap };
        SampleFormat Picked()
        {
            var k = kinds[Math.Max(0, kind.SelectedIndex)];
            return new(k.Kind, k.Rate, mono.IsChecked == true, rates[Math.Max(0, kbps.SelectedIndex)], qualities[Math.Max(0, quality.SelectedIndex)]);
        }
        void Estimate()
        {
            var picked = Picked();
            kbps.IsVisible = picked.Kind == "mp3";
            quality.IsVisible = picked.Kind == "ogg";
            string staged = Path.Combine(OsuEndpoints.WorkFolder(p), "staging", "hitsounds");
            if (!Directory.Exists(staged)) { estimate.Text = "Estimated size: after a dry run"; return; }
            long now = 0, then = 0;
            int files = 0;
            foreach (string file in Directory.EnumerateFiles(staged).Where(x => new[] { ".wav", ".mp3", ".ogg" }.Contains(Path.GetExtension(x).ToLowerInvariant())))
            {
                try
                {
                    var (seconds, rate, channels) = Measure(file);
                    now += new FileInfo(file).Length;
                    then += picked.EstimateBytes(seconds, rate, channels);
                    files++;
                }
                catch (Exception e) when (e is IOException or InvalidDataException or FormatException or System.Runtime.InteropServices.COMException) { }
            }
            estimate.Text = $"About {then / 1048576.0:0.0} MB in {files} files (last dry run: {now / 1048576.0:0.0} MB)";
            // Mono centres every file: what the last dry run has panned or wide is lost (osu! still
            // pans each hitsound by the object's place on the playfield, in mono and stereo alike).
            if (picked.Mono)
            {
                var (panned, total, wasMono) = StereoFiles(staged);
                if (wasMono) estimate.Text += "\nMono: the last dry run was mono, so its pans can't be checked; dry run in stereo to see what mono would centre.";
                else if (panned > 0) estimate.Text += $"\nMono centres {panned} of {total} files that are panned or wide (lane pan, pan automation, stereo devices or samples). Untick Mono to keep them.";
                else estimate.Text += "\nMono loses nothing here: no file of the last dry run is panned or wide.";
            }
        }
        void SaveFormat() { Estimate(); if (Picked() != s.Format) Update(s with { Format = Picked() }); }
        kind.SelectionChanged += (_, _) => SaveFormat();
        mono.IsCheckedChanged += (_, _) => SaveFormat();
        kbps.SelectionChanged += (_, _) => SaveFormat();
        quality.SelectionChanged += (_, _) => SaveFormat();
        Estimate();
        var ticks = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 18, LineSpacing = 2, Children = { noObject, muteEnds, trimPeaks, preview } };
        _root.Children.Add(Card("Options", null,
            Option("Objects", mode), Option("", ticks), Option("Volume", tolerance),
            Option("Files", Row(kind, mono, kbps, quality)), Option("", estimate)));

        // ---- Dry run, write, backups ----
        var dryRun = new Button { Content = _busy ? "Working…" : "Dry run", Classes = { "primary" }, IsEnabled = !_busy && mapset is not null && s.Difficulties.Count > 0, MinWidth = 96, HorizontalContentAlignment = HorizontalAlignment.Center };
        dryRun.Click += (_, _) => DryRun();
        var footer = new DockPanel();
        DockPanel.SetDock(dryRun, Dock.Right);
        footer.Children.Add(dryRun);
        footer.Children.Add(new TextBlock { Text = mapset is null ? "Pick a mapset" : s.Difficulties.Count == 0 ? "Tick a difficulty" : "Dry run works on copies: the mapset is not changed.", FontSize = 11, Foreground = Look.FaintBrush, VerticalAlignment = VerticalAlignment.Center });
        _footer.Child = footer;
        if (_report.Children.Count > 0) _root.Children.Add(_reportCard);
        var backups = MapsetApply.Backups(OsuEndpoints.WorkFolder(p));
        if (backups.Count > 0)
        {
            var backupRows = new List<Control>();
            foreach (var (folder, manifest) in backups)
            {
                var restore = new Button { Tag = ChangesMapset, Content = manifest.Restored ? "Restored" : "Restore", IsEnabled = !manifest.Restored };
                restore.Click += (_, _) =>
                {
                    try { MapsetApply.Restore(folder); _studio.Say("Mapset restored from the backup.", info: true); Build(); }
                    catch (Exception e) when (e is InvalidOperationException or IOException) { _studio.Say(e.Message); }
                };
                backupRows.Add(Row(restore, Look.Dim($"{manifest.Time.ToLocalTime():g} · {Path.GetFileName(manifest.MapsetFolder)} · {manifest.Created.Count} new, {manifest.Replaced.Count} replaced, {manifest.Removed.Count} removed", 11)));
            }
            _root.Children.Add(Card("Backups", null, [.. backupRows]));
        }
    }

    private const string OldTiming = "The map's timing changed and the project still has the old one: hits off the new timing land on no object and are dropped.";

    /// <summary>
    /// Before a dry run or a write: true when the map's timing is the project's, or the user already chose to go on without it.
    /// Otherwise the report asks, and nothing runs.
    /// </summary>
    private bool TimingIsSettled()
    {
        if (_follower is null) return true;
        var now = _follower.LookNow();
        if (now.State != TimingState.Changed) { _withoutTiming = null; return true; }
        if (_withoutTiming == now.What) return true;
        _planned = false;
        _report.Children.Clear();
        _report.Children.Add(new TextBlock { Text = $"The map's timing changed: {now.What}, {_follower.Plan?.Moving}.", FontWeight = FontWeight.SemiBold, Foreground = Look.FlagBrush, TextWrapping = TextWrapping.Wrap });
        _report.Children.Add(Look.Dim("Without the update, hits off the new timing land on no object and are dropped."));
        var update = new Button { Content = "Update and dry run", Classes = { "primary" } };
        update.Click += (_, _) =>
        {
            _follower.Update();
            OsuEndpoints.SetSettings(P, Settings);      // a dry run from before no longer matches
            _report.Children.Clear();
            if (_follower.State.State != TimingState.Changed) DryRun(); else Build();
        };
        var skip = new Button { Content = "Dry run with the old timing" };
        skip.Click += (_, _) => { _withoutTiming = now.What; DryRun(); };
        _report.Children.Add(Row(update, skip));
        Build();
        return false;
    }

    private void DryRun()
    {
        if (!TimingIsSettled()) return;
        _busy = true;
        _report.Children.Clear();
        _report.Children.Add(Look.Dim("Rendering and exporting on copies…"));
        Build();
        var p = P;
        // The window shows the job's bar too, with its own Cancel.
        var bar = new ProgressBar { Minimum = 0, Maximum = 1, Height = 6, MinHeight = 6, Width = 320, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        var stop = new Button { Content = "Cancel" };
        stop.Click += (_, _) => _studio.CancelJob();
        _report.Children.Add(Row(bar, stop));
        void Moved() { if (_studio.Job is { } j) bar.Value = j.Fraction; }
        _studio.JobChanged += Moved;
        _ = Run();
        async Task Run()
        {
            var mutes = _studio.Mutes;
            var result = await _studio.RunJob("osu! dry run", (progress, cancel) => ((ApplyPlan Plan, List<OsuLayer> Layers)?)OsuEndpoints.DryRun(p, _studio.Plugins, progress, cancel, mutes));
            _studio.JobChanged -= Moved;
            _busy = false;
            if (result is { } r) { _planned = true; Build(); Show(r.Plan, r.Layers); }
            else { Build(); _report.Children.Clear(); _report.Children.Add(new TextBlock { Text = "Stopped, or it failed: see the status bar.", Foreground = Look.ErrorBrush, TextWrapping = TextWrapping.Wrap }); }
        }
    }

    private void Show(ApplyPlan plan, List<OsuLayer> layers)
    {
        _report.Children.Clear();
        int Count(string action) => plan.Files.Count(f => f.Action == action);
        _report.Children.Add(Look.Label("Dry run", 13, FontWeight.SemiBold));
        _report.Children.Add(Look.Label($"{plan.Check.HitsPlaced}/{plan.Check.Hits} hits placed · {plan.Export.Moments} moments · {plan.Export.CustomIndices} custom indices · {plan.Export.SampleFiles.Count} hitsound files · {Count("new")} new / {Count("replace")} replaced / {Count("remove")} removed", 13));
        _report.Children.Add(Look.Dim($"{layers.Count} layers: {string.Join(", ", layers.Take(8).Select(l => $"{l.Name} ({l.SampleSet} {l.Hitsound}, {l.TimesMs.Count})"))}{(layers.Count > 8 ? "…" : "")}", 12));
        foreach (var d in plan.Difficulties)
            _report.Children.Add(Look.Dim(d.Error is { } e ? $"{d.Version}: {e}" : $"{d.Version}: {d.Matched} hits on objects, {d.Unmatched} on none, {d.ObjectsChanged} objects changed{(d.WillWrite ? "" : " (not written)")}", 12));
        if (_withoutTiming is not null) _report.Children.Add(new TextBlock { Text = OldTiming, Foreground = Look.FlagBrush, TextWrapping = TextWrapping.Wrap, FontSize = 12 });
        if (plan.Warnings.Count > 0)
        {
            _report.Children.Add(Look.Label($"Warnings ({plan.Warnings.Count})", 13, FontWeight.SemiBold));
            foreach (var w in plan.Warnings.Take(30)) _report.Children.Add(new TextBlock { Text = $"{w.Code}: {w.Text}", Foreground = Look.FlagBrush, TextWrapping = TextWrapping.Wrap, FontSize = 12 });
        }
        var write = new Button { Tag = ChangesMapset, Content = $"Write {plan.Files.Count} files into the mapset", Classes = { "primary" }, IsEnabled = _planned && plan.Files.Count > 0 };
        write.Click += (_, _) =>
        {
            if (!TimingIsSettled()) return;
            try
            {
                var result = _studio.History.Aside(() => OsuEndpoints.Write(P));
                _studio.Changed();      // lanes may play the project's own copies of their samples now
                _studio.Say($"Written: {result.Created} new, {result.Replaced} replaced, {result.Removed} removed.", info: true, reveal: result.BackupFolder);
                _planned = false;
                Build();
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { _studio.Say(e.Message); }
        };
        _report.Children.Add(Row(write, Look.Dim("Backs up first. Close the map in the osu! editor.")));
    }
}
