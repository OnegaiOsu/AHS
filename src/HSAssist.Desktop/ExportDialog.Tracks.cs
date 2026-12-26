using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using HSAssist.Core.Audio;
using HSAssist.Core.Sounds;
using HSAssist.Osu;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>The table of tracks: each one's sample set, sound and length, and what a length saves.</summary>
public sealed partial class ExportDialog
{
    /// <summary>The tracks picked in the table: a sample set or sound chosen for one of them is set for all.</summary>
    private readonly HashSet<string> _picked = new(StringComparer.OrdinalIgnoreCase);
    private string? _pickedLast;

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

    /// <summary>A muted count or range in a fixed column, so the rows' controls line up.</summary>
    private static TextBlock Column(string text) => new() { Text = text, FontSize = TextSize.Text, Foreground = Look.MutedBrush, Width = 76, VerticalAlignment = VerticalAlignment.Center };

    private Border TracksCard(ProjectSession p, OsuEndpoints.OsuSettings s)
    {
        static TextBlock Header(string text) => new() { Text = text, FontSize = TextSize.Text, Foreground = Look.MutedBrush };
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
            ToolTip.SetTip(box, "Longer sounds fade out there, only in the mapset");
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
            bool muted = _studio.Mutes.Muted.Contains(lane.Id);
            if (muted) sample = "muted (skipped)";
            var sk = Timeline.Paints.Of(lane);
            laneRows.Add(Pick(lane.Id, TableRow(Named(TrackNames.Of(lane), Color.FromRgb(sk.Red, sk.Green, sk.Blue)), Column($"{ExportSummary.N(hits)}"), set, sound, Length(lane.Id),
                                  new TextBlock { Text = sample.Length == 0 ? "no sample" : sample, FontSize = TextSize.Text, Foreground = muted ? Look.FaintBrush : Look.MutedBrush, TextTrimming = TextTrimming.CharacterEllipsis, [ToolTip.TipProperty] = sample })));
        }

        // MIDI tracks: each note bounced by the track's instrument, placed like a lane's hits.
        foreach (var track in MidiTracks.Read(p).Tracks)
        {
            var slot = OsuEndpoints.SlotFor(p, s, track.Lane);
            var (set, sound) = Slot(track.Lane, slot);
            var instrument = Chains.Read(p).Of(track.Lane).Instrument;
            bool muted = track.Muted || _studio.Mutes.Muted.Contains(track.Lane);
            string what = muted ? "muted (skipped)" : instrument is null ? "no instrument (skipped)" : instrument.Name;
            laneRows.Add(Pick(track.Lane, TableRow(Named(track.Name, Look.MidiDefault), Column(MidiTracks.Played(track).Count is var notes && notes == 1 ? "1 note" : $"{ExportSummary.N(notes)} notes"), set, sound, Length(track.Lane),
                                  new TextBlock { Text = what, FontSize = TextSize.Text, Foreground = muted ? Look.FaintBrush : Look.MutedBrush, TextTrimming = TextTrimming.CharacterEllipsis, [ToolTip.TipProperty] = what })));
        }
        ShowPicked();
        return Card("Tracks", "Hits at one moment share a file. Higher tracks pick the sample set.", [.. laneRows]);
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
}
