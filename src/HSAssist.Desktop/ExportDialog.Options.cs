using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HSAssist.Core.Audio;
using HSAssist.Core.Sounds;
using HSAssist.Osu;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>The options: how objects get their hitsounds, the project's own hitnormal, volumes and the files' format.</summary>
public sealed partial class ExportDialog
{
    private Border OptionsCard(ProjectSession p, OsuEndpoints.OsuSettings s)
    {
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
        ToolTip.SetTip(muteSlides, "Adds an empty sliderslide file wherever a slider plays one. Export again after adding sliders. Off: removed on the next write");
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
        var centres = new TextBlock { FontSize = TextSize.Text, Foreground = Look.MutedBrush, TextWrapping = TextWrapping.Wrap };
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
        return Card("Options", null,
            Option("Objects", mode), Option("", ticks), Option("Default hitnormal", OwnHitnormal(p, s)), Option("", UnderSynths(s)), Option("Volume", tolerance),
            Option("Files", Row(kind, mono, quality)), monoRow);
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
        if (!there) return Row(pick, remove, new TextBlock { Text = "not there any more: the skin's plays", FontSize = TextSize.Text, Foreground = Look.FlagBrush, VerticalAlignment = VerticalAlignment.Center });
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
}
