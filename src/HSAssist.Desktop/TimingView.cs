using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using HSAssist.Core.Beats;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>
/// The timing editor (detail view, Timing). A song from an osu! mapset takes a difficulty's red lines;
/// any other follows the detected beats. Lift from another difficulty, nudge the audio offset, set
/// BPMs by number or by tapping (T while playing), add or remove red lines; the scores show how well
/// it fits the detected beats and how many hits land on the beatmap's objects. Apply snaps every hit
/// to the new grid.
/// </summary>
public sealed class TimingView : ScrollViewer
{
    private static readonly string[] Modes = ["osu!", "taiko", "catch", "mania"];
    private readonly Studio _studio;
    private readonly Action _applied;
    private TimingMap _draft;
    private readonly StackPanel _root = new() { Spacing = 10, Margin = new Thickness(12, 4, 12, 12) };
    private readonly TextBlock _scores = new() { TextWrapping = TextWrapping.Wrap };
    private readonly List<double> _taps = [];
    private int _selected;
    private DispatcherTimer? _scoreDelay;

    public TimingView(Studio studio, Action applied)
    {
        _studio = studio;
        _applied = applied;
        var p = studio.Project!;
        _draft = p.Timing ?? TimingMap.FromBeatGrid(p.DetectedGrid);
        Content = _root;
        Build();
    }

    private ProjectSession P => _studio.Project!;
    private bool Dirty => !_draft.Equals(P.Timing ?? TimingMap.FromBeatGrid(P.DetectedGrid)) || !_draft.RedLines.SequenceEqual((P.Timing ?? TimingMap.FromBeatGrid(P.DetectedGrid)).RedLines);

    private void Edit(TimingMap next)
    {
        _draft = next with { Source = "edited" };
        Build();
        _scoreDelay?.Stop();
        _scoreDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _scoreDelay.Tick += (_, _) => { _scoreDelay!.Stop(); ShowScores(); };
        _scoreDelay.Start();
    }

    private void ShowScores()
    {
        try
        {
            var s = TimingEndpoints.ScoresOf(P, _draft);
            _scores.Text = $"Median beat error {s.MedianErrorMs:0.#} ms · {s.Within10Ms * 100:0} % of detected beats within 10 ms"
                + (s.OnObjects is { } o ? $" · {o * 100:0} % of hits on the objects of {s.ObjectsFile}" : "")
                + (s.SuggestedOffsetMs is { } so ? $" · suggested offset {so} ms" : "");
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { _scores.Text = e.Message; }
    }

    private void Run(Action action, string message)
    {
        try { action(); _draft = P.Timing ?? TimingMap.FromBeatGrid(P.DetectedGrid); _studio.Changed(); _applied(); _studio.Say(message, info: true); Build(); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException) { _studio.Say(e.Message); }
    }

    private static TextBlock H(string text) => Look.Label(text, 14, FontWeight.SemiBold);
    private static StackPanel Row(params Control[] items) { var r = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 }; foreach (var i in items) r.Children.Add(i); return r; }
    private static Button B(string text, Action click, bool enabled = true) { var b = new Button { Content = text, IsEnabled = enabled }; b.Click += (_, _) => click(); return b; }

    private void Build()
    {
        var p = P;
        _root.Children.Clear();
        string source = _draft.Source switch { "osu" => "lifted from an osu! difficulty", "detected" => "the beats HSAssist detected", "edited" => "edited by hand", _ => _draft.Source };
        _root.Children.Add(H("Timing"));
        _root.Children.Add(Look.Dim($"The grid, the snapping and the osu! export follow this timing. It is now {source}{(_draft.OsuFile is { } f ? $" ({Path.GetFileName(f)})" : "")}. {p.Hits.Count(h => !h.Silent)} hits, {p.Hits.Count(h => !h.Silent && h.Flag == "off-grid")} left off the grid."));
        _root.Children.Add(_scores);
        ShowScores();

        _root.Children.Add(H("Source"));
        var candidates = p.OsuTimingCandidates();
        if (candidates.Count > 0)
        {
            var pick = new ComboBox { ItemsSource = candidates.Select(c => $"{c.Version} · {Modes.ElementAtOrDefault(c.Mode) ?? c.Mode.ToString()} · {c.Objects} objects · {c.Bpm:0.##} BPM{(c.RedLines > 1 ? $" ({c.RedLines} red lines)" : "")}").ToList(), SelectedIndex = 0, MinWidth = 380 };
            _root.Children.Add(Row(pick, B("Lift timing from this difficulty", () => Run(() => TimingEndpoints.Lift(p, candidates[Math.Max(0, pick.SelectedIndex)].Path), "Timing lifted from the difficulty; hits snapped again."))));
        }
        else _root.Children.Add(Look.Dim("The song is not from an osu! mapset, so its timing comes from the detected beats."));
        _root.Children.Add(Row(B("Use the detected beats", () => Run(() => p.SetTiming(null), "Back to the detected beats."), p.Timing is not null)));

        _root.Children.Add(H("Audio offset"));
        _root.Children.Add(Look.Dim("osu! time = song time as HSAssist plays it + this offset. The export adds it back so hits land on the beatmap's objects."));
        var offset = new NumericUpDown { Value = (decimal)_draft.AudioOffsetMs, Increment = 0.5m, Width = 130, FormatString = "0.#" };
        offset.ValueChanged += (_, _) => { if ((double)(offset.Value ?? 0) != _draft.AudioOffsetMs) Edit(_draft with { AudioOffsetMs = (double)(offset.Value ?? 0) }); };
        _root.Children.Add(Row(B("-5", () => Edit(_draft with { AudioOffsetMs = _draft.AudioOffsetMs - 5 })), B("-1", () => Edit(_draft with { AudioOffsetMs = _draft.AudioOffsetMs - 1 })),
                               offset, Look.Dim("ms"), B("+1", () => Edit(_draft with { AudioOffsetMs = _draft.AudioOffsetMs + 1 })), B("+5", () => Edit(_draft with { AudioOffsetMs = _draft.AudioOffsetMs + 5 }))));

        _root.Children.Add(H("Red lines"));
        var lines = _draft.RedLines.ToList();
        _selected = Math.Clamp(_selected, 0, Math.Max(0, lines.Count - 1));
        for (int i = 0; i < lines.Count; i++)
        {
            int index = i;
            var l = lines[i];
            var pickLine = new RadioButton { IsChecked = i == _selected, GroupName = "redline" };
            pickLine.IsCheckedChanged += (_, _) => { if (pickLine.IsChecked == true) _selected = index; };
            var at = new NumericUpDown { Value = (decimal)Math.Round(l.OffsetMs, 3), Increment = 1, Width = 140, FormatString = "0.###" };
            var bpm = new NumericUpDown { Value = (decimal)Math.Round(60000 / l.MsPerBeat, 3), Increment = 0.01m, Width = 120, FormatString = "0.###", Minimum = 1 };
            var meter = new NumericUpDown { Value = l.Meter, Minimum = 1, Maximum = 16, Width = 90, FormatString = "0" };
            void Set(RedLine next) { lines[index] = next; Edit(_draft with { RedLines = [.. lines] }); }
            at.LostFocus += (_, _) => { if ((double)(at.Value ?? 0) != Math.Round(l.OffsetMs, 3)) Set(l with { OffsetMs = (double)(at.Value ?? 0) }); };
            bpm.LostFocus += (_, _) => { double v = (double)(bpm.Value ?? 120); if (Math.Abs(v - 60000 / l.MsPerBeat) > 0.0005) Set(l with { MsPerBeat = 60000 / v }); };
            meter.LostFocus += (_, _) => { int v = (int)(meter.Value ?? 4); if (v != l.Meter) Set(l with { Meter = v }); };
            _root.Children.Add(Row(pickLine, Look.Dim("offset ms"), at, Look.Dim("BPM"), bpm, Look.Dim("meter"), meter,
                B("Remove", () => { lines.RemoveAt(index); _selected = 0; Edit(_draft with { RedLines = [.. lines] }); }, lines.Count > 1)));
        }
        double osuNow = (_studio.Status?.Position ?? 0) * 1000 + _draft.AudioOffsetMs;
        _root.Children.Add(Row(B($"Add a red line at the playhead ({osuNow:0} ms)", () =>
        {
            var line = lines.Count > 0 ? lines[_selected] : new RedLine(0, 500);
            lines.Add(line with { OffsetMs = Math.Round(osuNow) });
            lines.Sort((a, b) => a.OffsetMs.CompareTo(b.OffsetMs));
            _selected = lines.FindIndex(x => x.OffsetMs == Math.Round(osuNow));
            Edit(_draft with { RedLines = [.. lines] });
        })));

        _root.Children.Add(H("Tap to sync"));
        var fit = TapFit();
        _root.Children.Add(Row(B("Tap (T)", Tap), B("Clear taps", () => { _taps.Clear(); Build(); }, _taps.Count > 0),
                               Look.Dim($"{_taps.Count} taps{(fit is { } ft ? $": {ft.Bpm:0.##} BPM" : "")} (play the song, tap along)")));
        if (fit is { } fx && lines.Count > 0)
            _root.Children.Add(Row(
                B($"Set the selected red line to {fx.Bpm:0.##} BPM", () => { lines[_selected] = lines[_selected] with { MsPerBeat = 60000 / fx.Bpm }; Edit(_draft with { RedLines = [.. lines] }); }),
                B("Move its offset onto the taps", () =>
                {
                    double phase = fx.First * 1000 + _draft.AudioOffsetMs;
                    double beats = Math.Round((lines[_selected].OffsetMs - phase) / fx.MsPerBeat);
                    lines[_selected] = lines[_selected] with { OffsetMs = Math.Round(phase + beats * fx.MsPerBeat, 1) };
                    Edit(_draft with { RedLines = [.. lines] });
                })));

        _root.Children.Add(Row(
            new Button { Content = "Apply timing", Classes = { "primary" }, IsEnabled = Dirty }.With(b => b.Click += (_, _) => Run(() => p.SetTiming(_draft), "Timing applied; hits snapped again.")),
            B("Discard changes", () => { _draft = p.Timing ?? TimingMap.FromBeatGrid(p.DetectedGrid); Build(); }, Dirty),
            Look.Dim("Applying snaps every hit to the new grid.")));
    }

    /// <summary>T while the song plays: a tap at the playhead (a pause over 2 s starts again).</summary>
    public void Tap()
    {
        if (_studio.Status is not { Playing: true } s) { _studio.Say("Play the song, then tap along with the beat (T).", info: true); return; }
        if (_taps.Count > 0 && s.Position - _taps[^1] > 2) _taps.Clear();
        _taps.Add(s.Position);
        if (_taps.Count > 32) _taps.RemoveAt(0);
        Build();
    }

    /// <summary>A straight line through the taps: beat length from the slope, phase from the intercept.</summary>
    private (double Bpm, double MsPerBeat, double First)? TapFit()
    {
        int n = _taps.Count;
        if (n < 4) return null;
        double mx = (n - 1) / 2.0, my = _taps.Average(), num = 0, den = 0;
        for (int i = 0; i < n; i++) { num += (i - mx) * (_taps[i] - my); den += (i - mx) * (i - mx); }
        double slope = num / den;
        if (slope is <= 0.15 or >= 2) return null;
        return (60 / slope, slope * 1000, my - slope * mx);
    }
}

internal static class ControlExtensions
{
    public static T With<T>(this T control, Action<T> setup) { setup(control); return control; }
}
