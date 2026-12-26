using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>
/// The project's timing (detail view, Timing). The map is where timing is made: this shows the difficulty the project follows,
/// takes its red lines again when they changed, and holds the audio offset. A song without a mapset follows the detected beats
/// until a difficulty is chosen.
/// </summary>
public sealed class TimingView : ScrollViewer
{
    private static readonly string[] Modes = ["osu!", "taiko", "catch", "mania"];
    private readonly Studio _studio;
    private readonly TimingFollower _follower;
    private readonly StackPanel _root = new() { Spacing = 10, Margin = new Thickness(12, 4, 12, 12) };

    /// <summary>Looks and works as the scroll viewer it is: without this it had no scrolling, and a low detail view cut its end off.</summary>
    protected override Type StyleKeyOverride => typeof(ScrollViewer);

    public TimingView(Studio studio, TimingFollower follower)
    {
        _studio = studio;
        _follower = follower;
        Content = _root;
        Build();
    }

    private static TextBlock H(string text) => Look.Label(text, FontWeight.SemiBold);
    private static TextBlock Hint(string text) { var t = Look.Dim(text); t.TextWrapping = TextWrapping.Wrap; return t; }
    private static StackPanel Row(params Control[] items) { var r = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 }; foreach (var i in items) r.Children.Add(i); return r; }
    private static Button B(string text, Action click, bool enabled = true) { var b = new Button { Content = text, IsEnabled = enabled }; b.Click += (_, _) => click(); return b; }

    /// <summary>A difficulty in a list: its name, mode, objects and tempo.</summary>
    internal static string NameOf(HSAssist.Osu.OsuTimingCandidate c) =>
        $"{c.Version} · {Modes.ElementAtOrDefault(c.Mode) ?? c.Mode.ToString()} · {c.Objects} objects · {c.Bpm:0.##} BPM{(c.RedLines > 1 ? $" ({c.RedLines} red lines)" : "")}";

    private void Build()
    {
        if (_studio.Project is not { } p) return;
        _root.Children.Clear();
        var timing = p.Timing;
        var candidates = TimingUpdate.Candidates(p);
        var check = TimingUpdate.Check(p);
        bool gone = timing?.OsuFile is { } file && !File.Exists(file);

        _root.Children.Add(H("Difficulty"));
        if (candidates.Count == 0)
            _root.Children.Add(Hint(timing?.OsuFile is { } old ? $"The timing came from {Path.GetFileNameWithoutExtension(old)}, which is not on this computer. It stays as it is."
                : timing is null ? "No osu! mapset for this song: the grid follows the detected beats. Pick a mapset in Export to follow one of its difficulties."
                : "This project's timing does not come from a difficulty. Pick a mapset in Export to follow one of its difficulties."));
        else
        {
            int now = timing?.OsuFile is { } own ? candidates.ToList().FindIndex(c => string.Equals(c.Path, own, StringComparison.OrdinalIgnoreCase)) : -1;
            var pick = new ComboBox { ItemsSource = candidates.Select(NameOf).ToList(), SelectedIndex = now, MinWidth = 380, PlaceholderText = "Choose a difficulty" };
            var follow = B("Follow this difficulty", () => { if (pick.SelectedIndex >= 0) _follower.Follow(candidates[pick.SelectedIndex].Path); }, enabled: false);
            pick.SelectionChanged += (_, _) => follow.IsEnabled = pick.SelectedIndex >= 0 && pick.SelectedIndex != now;
            _root.Children.Add(Row(pick, follow));
            if (gone) _root.Children.Add(Hint($"{Path.GetFileNameWithoutExtension(timing!.OsuFile!)} is gone or renamed. Choose the difficulty to follow."));
            else if (now < 0) _root.Children.Add(Hint(timing is null ? "The grid follows the detected beats until a difficulty is chosen." : "This project's timing does not come from one of these difficulties."));
        }

        if (timing is not null)
        {
            var lines = timing.RedLines;
            string tempos = lines.Count == 0 ? "" : lines.Count == 1 ? $"{lines[0].Bpm:0.###} BPM from {lines[0].OffsetMs:0.###} ms"
                : $"{lines.Count} red lines, {(lines.Max(l => l.Bpm) - lines.Min(l => l.Bpm) < 0.0005 ? "all" : $"{lines.Min(l => l.Bpm):0.###} to")} {lines.Max(l => l.Bpm):0.###} BPM, the first at {lines[0].OffsetMs:0.###} ms";
            bool changed = check.State == TimingState.Changed;
            _root.Children.Add(Hint($"{tempos} · {(changed ? $"the map has changed: {check.What}" : gone || timing.OsuFile is null ? "kept in this project" : "the same as the map's")}"));
            _root.Children.Add(Row(B("Update from map", _follower.Update, changed)));

            _root.Children.Add(H("Audio offset"));
            _root.Children.Add(Hint("Milliseconds between the song as AHS plays it and osu!'s clock. Hits move with the grid."));
            var offset = new NumericUpDown { Value = (decimal)timing.AudioOffsetMs, Increment = 0.5m, Width = 130, FormatString = "0.#" };
            var apply = B("Apply", () => _follower.Offset((double)(offset.Value ?? 0)), enabled: false);
            offset.ValueChanged += (_, _) => apply.IsEnabled = offset.Value is { } v && (double)v != timing.AudioOffsetMs;
            _root.Children.Add(Row(offset, Look.Dim("ms"), apply));
        }

        var scores = Hint("");
        _root.Children.Add(scores);
        if (timing is null || timing.RedLines.Count == 0) return;
        // Reads the whole song's hits and the map's objects: beside the window, not in its way.
        _ = Task.Run(() =>
        {
            try
            {
                var s = TimingEndpoints.ScoresOf(p, timing);
                return $"Against the beats heard in the song: {s.MedianErrorMs:0.#} ms off, {s.Within10Ms * 100:0} % within 10 ms"
                    + (s.OnObjects is { } o ? $" · {o * 100:0} % of hits on objects of {s.ObjectsFile}" : "")
                    + (s.SuggestedOffsetMs is { } so ? $" · these beats suggest an offset of {so:0.#} ms" : "");
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException) { return e.Message; }
        }).ContinueWith(t => Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (t.IsCompletedSuccessfully) scores.Text = t.Result; }), TaskScheduler.Default);
    }
}
