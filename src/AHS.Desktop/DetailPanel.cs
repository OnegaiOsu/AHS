using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AHS.Core.Audio;
using AHS.Core.Effects;
using AHS.Core.IO;
using AHS.Desktop.Timeline;
using AHS.Osu;
using AHS.Osu.Effects;
using AHS.Plugins;
using AHS.Server;
using SkiaSharp;

namespace AHS.Desktop;

/// <summary>
/// Live's detail view, under the arrangement: the selected lane's Clip (its sample box and gain, the
/// section's hits) or Device chain (its plug-ins and built-in devices). Tab switches between them, as
/// do the Clip and Device selectors, which sit at the top left of this view, under the divide with the
/// arrangement. Timing opens here from the app menu.
/// </summary>
public sealed class DetailPanel : DockPanel
{
    private readonly Studio _studio;
    private readonly Func<TimelinePanel> _timeline;
    private readonly ToggleButton _clipTab = Selector("Clip", "Clip view (Ctrl+Alt+3, Tab switches)"), _deviceTab = Selector("Device", "Device view (Ctrl+Alt+4, Tab switches)");

    private static ToggleButton Selector(string label, string tip)
    {
        var t = new ToggleButton { Content = label, Height = 20, MinHeight = 0, Padding = new Thickness(8, 0), CornerRadius = new CornerRadius(2) };
        ToolTip.SetTip(t, tip);
        return t;
    }

    /// <summary>The Clip and Device selectors (the top left of the detail view).</summary>
    public Control Selectors { get; }
    private readonly ContentControl _body = new();
    /// <summary>What the detail view shows now (the unattended check).</summary>
    public object? Body => _body.Content;
    /// <summary>What shows brings its own tools for the right end of the title line, and a line about what the pointer is on.</summary>
    private readonly ContentControl _tools = new() { VerticalAlignment = VerticalAlignment.Center }, _readout = new();
    private readonly TextBlock _title = Look.Label("", FontWeight.SemiBold);

    public DetailPanel(Studio studio, Func<TimelinePanel> timeline)
    {
        _studio = studio;
        _timeline = timeline;
        Background = Look.SurfaceBrush;
        // The slim line at the top of the detail view (right under the divide with the arrangement): the
        // Clip and Device selectors, then the title of what shows (the lane, the MIDI track, Timing).
        Selectors = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { _clipTab, _deviceTab } };
        _title.Margin = new Thickness(10, 0, 0, 0);
        _title.VerticalAlignment = VerticalAlignment.Center;
        _title.TextTrimming = TextTrimming.CharacterEllipsis;
        _title[!ToolTip.TipProperty] = _title[!TextBlock.TextProperty];
        var bar = new DockPanel { Height = 28, Margin = new Thickness(8, 0) };
        SetDock(Selectors, Dock.Left);
        _title.MaxWidth = 260;
        // In a stack: a line given exactly its own width can still end in an ellipsis.
        var title = new StackPanel { Orientation = Orientation.Horizontal, Children = { _title } };
        SetDock(title, Dock.Left);
        SetDock(_tools, Dock.Right);
        foreach (var part in new Control[] { Selectors, _tools, title, _readout }) bar.Children.Add(part);
        SetDock(bar, Dock.Top);
        Children.Add(bar);
        Children.Add(_body);
        _clipTab.Click += (_, _) => Show(device: false);
        _deviceTab.Click += (_, _) => Show(device: true);
    }

    private bool _device, _timing;
    /// <summary>The MIDI clip it showed last: it stays until another is selected, or another track.</summary>
    private (string? Track, string? Clip) _clip;
    public bool ShowingDevice => _device;
    public bool ShowingTiming => _timing;
    /// <summary>Tab: between the selected lane's clip and its devices.</summary>
    public void Toggle() => Show(IsVisible ? !_device : _device);

    /// <summary>Asked to show something: the view opens when it is closed.</summary>
    public event Action? Asked;

    /// <summary>What it shows, as view.json keeps it.</summary>
    public string View
    {
        get => _timing ? "timing" : _device ? "device" : "clip";
        set => (_device, _timing) = (value == "device", value == "timing");
    }

    public void Show(bool device)
    {
        _device = device;
        _timing = false;
        Asked?.Invoke();
        Refresh();
    }

    /// <summary>Follows the map's timing (the project view's own).</summary>
    public required TimingFollower Follower { get; init; }

    public void ShowTiming()
    {
        _timing = true;
        Asked?.Invoke();
        Refresh();
    }

    /// <summary>After the selected lane changed, or the project did.</summary>
    public void Refresh()
    {
        // Closed: nothing is built until it opens.
        if (IsVisible) Fill(); else _body.Content = null;
        var roll = _body.Content as Midi.PianoRollView;
        _tools.Content = roll?.Tools;
        _readout.Content = roll?.Readout;
    }

    private void Fill()
    {
        _clipTab.IsChecked = !_device && !_timing;
        _deviceTab.IsChecked = _device && !_timing;
        var lane = _timeline().Editing.SelectedLane;
        var p = _studio.Project;
        if (p is not null && _timing)
        {
            _title.Text = "Timing";
            _body.Content = new TimingView(_studio, Follower);
            return;
        }
        if (p is not null && Midi.MidiStore.TrackOf(lane) is { } trackId && _studio.Midi.Track(trackId) is { } track)
        {
            _title.Text = track.Name;
            var clip = ViewChoices.ClipToShow(track, _studio.Midi.Selected is { } s && s.Track == trackId ? s.Clip : null, _clip.Track == trackId ? _clip.Clip : null, _timeline().PlayheadTime());
            _clip = (trackId, clip?.Id);
            _body.Content = _device ? new DeviceView(_studio, lane!, Refresh, _timeline)
                : new Midi.PianoRollView(_studio, _studio.Midi, _timeline().Editing, trackId, _timeline().StartPoint, _timeline(), clip);
            return;
        }
        _clip = default;
        if (p is not null && lane == AHS.Server.Playback.MainTrack.Id)
        {
            _title.Text = "Main";
            _body.Content = _device ? new DeviceView(_studio, lane, Refresh, _timeline)
                : new TextBlock { Text = "Main has no clip.", Foreground = Look.MutedBrush, Margin = new Thickness(12) };
            return;
        }
        if (p is not null && lane is not null && lane.StartsWith("group:", StringComparison.Ordinal))
        {
            var group = AHS.Server.TrackGroups.Load(p).FirstOrDefault(g => g.Key == lane);
            _title.Text = group?.Name ?? "";
            _body.Content = group is null ? new TextBlock { Text = "No track selected", Foreground = Look.MutedBrush, Margin = new Thickness(12) }
                : _device ? new DeviceView(_studio, lane, Refresh, _timeline)
                : new TextBlock { Text = "A group has no clip.", Foreground = Look.MutedBrush, Margin = new Thickness(12) };
            return;
        }
        var entry = p?.Lanes.FirstOrDefault(l => string.Equals(l.Id, lane, StringComparison.OrdinalIgnoreCase));
        if (p is null || entry is null)
        {
            _title.Text = "";
            _body.Content = new TextBlock { Text = "No track selected", Foreground = Look.MutedBrush, Margin = new Thickness(12) };
            return;
        }
        _title.Text = TrackNames.Of(entry);
        _body.Content = _device ? new DeviceView(_studio, entry.Id, Refresh, _timeline) : new ClipView(_studio, entry.Id, _timeline());
    }
}

/// <summary>
/// The clip view: the lane's sample as a waveform with its box (drag the start and end handles) and
/// gain, Play to hear it as the lane plays it; Quantise moves the lane's hits in the section at the
/// start point onto the grid; Draw (B) lets clicks on the lane add and remove hits, and a drag place one on every grid cell.
/// </summary>
public sealed class ClipView : DockPanel
{
    public ClipView(Studio studio, string lane, TimelinePanel timeline)
    {
        var p = studio.Project!;
        string? sample = p.LaneSamples(lane).Files.FirstOrDefault();
        var trim = ClipEndpoints.Load(p).GetValueOrDefault(lane) ?? new SampleTrim();
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var play = new Button { Content = Icons.WithLabel("play", "Play", 12), IsEnabled = sample is not null };
        var swap = new Button { Content = "Sample…" };
        var gain = new Timeline.DragBox(trim.GainDb, -60, 24, 0, 0.25, v => v.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture), Timeline.DragBox.VolumeFill,
                                        "Gain (double-click: 0 dB)") { Width = 44, VerticalAlignment = VerticalAlignment.Center };
        var draw = new ToggleButton { Content = "Draw (B)", IsChecked = timeline.Editing.DrawMode };
        var quantise = new Button { Content = "Quantise section" };
        ToolTip.SetTip(quantise, "Quantise this section");
        ToolTip.SetTip(draw, "Draw hits with a click (B)");
        tools.Children.Add(play);
        tools.Children.Add(swap);
        tools.Children.Add(Look.Dim("Gain dB"));
        tools.Children.Add(gain);
        tools.Children.Add(draw);
        tools.Children.Add(quantise);
        // The file's name gets the room that is left.
        var file = Look.Dim(sample is null ? "No sample" : Path.GetFileName(sample));
        file.TextTrimming = TextTrimming.CharacterEllipsis;
        file.Margin = new Thickness(6, 0, 0, 0);
        ToolTip.SetTip(file, sample);
        SetDock(tools, Dock.Left);
        var top = new DockPanel { Margin = new Thickness(8, 0, 8, 6), Children = { tools, file } };
        SetDock(top, Dock.Top);
        Children.Add(top);

        var box = new SampleBox(sample, trim, work => studio.Start(work));
        // The numbers, and on a click what the peak means.
        var readout = new Button { FontFamily = Look.Mono, FontSize = TextSize.Text, Width = double.NaN, Padding = new Thickness(4, 1), Classes = { "flat" } };       // as wide as its text, not as an icon
        ToolTip.SetTip(readout, "Kept part and peak (click: more)");
        readout.Click += (_, _) =>
        {
            var (title, late, lines) = PeakSaid();
            new Flyout { Placement = PlacementMode.TopEdgeAlignedLeft, Content = Look.Explained(title, late, lines) }.ShowAt(readout);
        };
        bool Trims() => OsuEndpoints.SettingsOf(p).TrimLatePeaks;
        (string Title, bool Late, string[] Lines) PeakSaid()
        {
            double peak = box.Readout().PeakMs;
            const string rule = "osu! wants it within 5 ms.";
            return peak <= 5 ? ("On time", false, [$"The sound peaks after {peak:0.#} ms. {rule}"])
                : Trims() ? ("Trimmed on export", false, [$"The sound peaks after {peak:0.#} ms. {rule}", "The export cuts what comes before the peak."])
                : ("Late in the map", true, [$"The sound peaks after {peak:0.#} ms. {rule}", "Move the start handle, or turn on Trim late peaks in Export."]);
        }
        var reset = new Button { Content = "Reset", Padding = new Thickness(8, 1) };
        ToolTip.SetTip(reset, "The whole sample at 0 dB");
        var foot = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(8, 0, 8, 6), Children = { readout, reset } };
        SetDock(foot, Dock.Bottom);
        Children.Add(foot);
        void ShowReadout()
        {
            // Nothing as long as a big sample is read.
            if (!box.Measured) return;
            var (start, end, peak) = box.Readout();
            readout.Content = $"{start:0.#}–{end:0.#} ms   peak +{peak:0.#} ms";
            readout.Foreground = PeakSaid().Late ? Look.ErrorBrush : Look.MutedBrush;
        }
        box.Measures += ShowReadout;
        ShowReadout();
        Children.Add(new Border { Margin = new Thickness(8, 0, 8, 8), Background = Look.SunkenBrush, Child = box });
        void Save(SampleTrim t)
        {
            try { ClipEndpoints.Save(p, lane, t); studio.Changed(); }
            catch (ArgumentException e) { studio.Say(e.Message); }
        }
        box.Committed += t => { Save(t with { GainDb = Math.Round(gain.Value, 1) }); };
        reset.Click += (_, _) => { var zero = new SampleTrim(); box.SetTrim(zero); gain.Show(0); Save(zero); };
        gain.Committed += v => Save(box.Trim with { GainDb = Math.Round(v, 1) });
        play.Click += (_, _) => { if (sample is not null) studio.Preview(sample, box.Trim.StartMs, box.Trim.EndMs, Math.Round(gain.Value, 1)); };
        swap.Click += async (_, _) =>
        {
            if (await SamplePicking.Ask(this, studio, lane) is { } path) { p.SetLaneSamples(lane, [path]); studio.Changed(); timeline.Rebuild(); }
        };
        draw.Click += (_, _) => timeline.Editing.DrawMode = draw.IsChecked == true;
        // B switches it too.
        void ShowDraw() => draw.IsChecked = timeline.Editing.DrawMode;
        AttachedToVisualTree += (_, _) => { timeline.Editing.Changed += ShowDraw; ShowDraw(); };
        DetachedFromVisualTree += (_, _) => timeline.Editing.Changed -= ShowDraw;
        quantise.Click += (_, _) =>
        {
            double at = timeline.StartPoint();
            if (p.Plan().FirstOrDefault(s => at >= s.Start && at < s.End) is not { } section) return;
            int moved = p.QuantiseHits(lane, section.Start, section.End, timeline.Editing.Division(p.Grid));
            studio.Changed();
            studio.Say($"Quantised {moved} hit{(moved == 1 ? "" : "s")}.", info: true);
        };
    }
}

/// <summary>A sample as the clip view shows it: its sound, and the wave drawn of it. Read off the window's thread (<see cref="Waves"/>).</summary>
internal sealed class Wave
{
    private const int Columns = 1200;

    /// <summary>There is no wave to show.</summary>
    /// <param name="nothing">What stands in the box then.</param>
    public Wave(string nothing) => Nothing = nothing;

    public Wave(AudioBuffer audio, FileStamp stamp)
    {
        (Audio, Stamp, Seconds, Nothing) = (audio, stamp, audio.DurationSeconds, "");
        Peaks = new float[Columns];
        var mono = audio.ToMono();
        for (int b = 0; b < Columns; b++)
        {
            int from = (int)((long)b * mono.Length / Columns), to = (int)((long)(b + 1) * mono.Length / Columns);
            float peak = 0;
            for (int i = from; i < to; i++) peak = Math.Max(peak, Math.Abs(mono[i]));
            Peaks[b] = peak;
        }
    }

    public string Nothing { get; }
    public AudioBuffer? Audio { get; }
    public float[]? Peaks { get; }
    public double Seconds { get; }
    /// <summary>The file it was read from, as it was then.</summary>
    public FileStamp Stamp { get; }
    public long Bytes => Audio is null ? 0 : (long)Audio.Length * Audio.ChannelCount * sizeof(float);

    /// <summary>What is kept of it, in ms, and where that is loudest first after its start.</summary>
    public sealed record Kept(double StartMs, double EndMs, double PeakMs);
    private (double Start, double End, Kept Kept)? _last;
    private readonly object _gate = new();

    public double EndOf(SampleTrim trim) => trim.EndMs > 0 ? trim.EndMs : Seconds * 1000;

    /// <summary>Measured already, or in no time. Null: it takes a while (<see cref="Measure"/>).</summary>
    public Kept? Quick(SampleTrim trim)
    {
        lock (_gate) if (_last is { } last && last.Start == trim.StartMs && last.End == trim.EndMs) return last.Kept;
        return Bytes <= 1 << 20 ? Measure(trim) : null;
    }

    public Kept Measure(SampleTrim trim)
    {
        if (Audio is not { Length: > 0 } audio) return new(trim.StartMs, trim.EndMs, 0);
        // In the sound itself, as the export finds it: a column of the wave is some ms of a long sample.
        double end = EndOf(trim);
        int from = Math.Clamp((int)(trim.StartMs / 1000 * audio.SampleRate), 0, audio.Length), to = Math.Clamp((int)Math.Ceiling(end / 1000 * audio.SampleRate), from, audio.Length);
        var kept = new Kept(trim.StartMs, end, SampleChecks.FirstPeakMs(new AudioBuffer(audio.SampleRate, [.. audio.Channels.Select(c => c[from..to])])) ?? 0);
        lock (_gate) _last = (trim.StartMs, trim.EndMs, kept);
        return kept;
    }
}

/// <summary>
/// The waves of the samples looked at last, read on other threads, two at a time. A click on a track asks for one; those whose view is
/// gone by the time it is their turn are not read.
/// </summary>
internal static class Waves
{
    /// <summary>What is kept of sounds that no view shows, bytes. A bigger one goes with its view.</summary>
    private const long Most = 32L << 20;
    private const int Count = 64;

    private static readonly object Gate = new();
    /// <summary>Those used last come first.</summary>
    private static readonly List<(string Path, WeakReference<Wave> Wave, Wave? Kept)> Known = [];
    private static readonly SemaphoreSlim Turns = new(2);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> Files = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The wave as it was read last, without a look at the file (null: it was not read, or is forgotten).</summary>
    public static Wave? Last(string path)
    {
        lock (Gate) return Known.FirstOrDefault(k => k.Path.Equals(path, StringComparison.OrdinalIgnoreCase)).Wave?.TryGetTarget(out var wave) == true ? wave : null;
    }

    /// <summary>The wave as the file is now, on another thread: read only if the file is another than it was.</summary>
    /// <param name="wanted">Whether anyone still waits for it.</param>
    public static Task Read(string path, Func<bool> wanted, Action<Wave> done) => Task.Run(async () =>
    {
        Wave? wave = null;
        await Turns.WaitAsync().ConfigureAwait(false);
        try
        {
            // A view built again while its sample is read waits for that one.
            lock (Files.GetOrAdd(path, static _ => new object())) if (wanted()) wave = Now(path);
        }
        finally { Turns.Release(); }
        if (wave is not null) done(wave);
    });

    private static Wave Now(string path)
    {
        var last = Last(path);
        Wave? wave = null;
        string nothing = "No sample";
        try
        {
            if (File.Exists(path))
            {
                var stamp = FileStamp.Of(path, AtomicFile.Version(path));
                wave = last is not null && last.Stamp == stamp ? last : new Wave(AudioFile.Read(path), stamp);
            }
        }
        // Whatever it is: nobody waits for this thread who could be told.
        catch (Exception) { nothing = "Can't be read"; }
        lock (Gate)
        {
            Known.RemoveAll(k => k.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (wave is not null) Known.Insert(0, (path, new(wave), wave));
            long all = 0;
            for (int i = 0; i < Known.Count; i++)
                if (Known[i].Kept is { } kept && (all += kept.Bytes) > Most) { all -= kept.Bytes; Known[i] = Known[i] with { Kept = null }; }
            if (Known.Count > Count) Known.RemoveRange(Count, Known.Count - Count);
        }
        return wave ?? new Wave(nothing);
    }
}

/// <summary>
/// A sample's waveform with its box: drag the start or end handle; Committed fires on release. The sample is read on another thread: one
/// that was shown a moment ago is there at once, a big one comes a moment later.
/// </summary>
public sealed class SampleBox : SkiaControl
{
    private static readonly Cursor Slide = new(StandardCursorType.SizeWestEast);
    private readonly string? _path;
    private Wave? _wave;
    private Wave.Kept? _kept;
    /// <summary>It is not in the window any more: nobody waits for its wave.</summary>
    private volatile bool _gone;
    /// <summary>What stands in the box when there is no wave to show.</summary>
    private string _nothing = "";
    private string? _dragging;
    private readonly Action<Func<Task>> _start;

    /// <param name="start">Starts the work beside the window, and says what goes wrong in it (<see cref="Studio.Start"/>).</param>
    public SampleBox(string? path, SampleTrim trim, Action<Func<Task>>? start = null)
    {
        (_path, Trim, _start) = (path, trim, start ?? (work => work()));
        if (path is null) { Show(new Wave("No sample")); return; }
        if (Waves.Last(path) is { } last) Show(last);
        Read();
    }

    private void Read()
    {
        if (_path is null) return;
        string path = _path;
        _start(() => Waves.Read(path, () => !_gone, wave => Dispatcher.UIThread.Post(() => { if (!_gone) Show(wave); })));
        if (_wave is null) DispatcherTimer.RunOnce(() => { if (_wave is null) { _nothing = "Reading…"; InvalidateVisual(); } }, TimeSpan.FromMilliseconds(300));
    }

    private void Show(Wave wave)
    {
        if (ReferenceEquals(wave, _wave)) return;
        (_wave, _nothing) = (wave, wave.Nothing);
        Cursor = wave.Peaks is null ? null : Slide;
        InvalidateVisual();
        Measure();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!_gone) return;
        _gone = false;
        Read();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _gone = true;
        base.OnDetachedFromVisualTree(e);
    }

    public SampleTrim Trim { get; private set; }
    public event Action<SampleTrim>? Committed;

    /// <summary>The box from outside (Reset).</summary>
    public void SetTrim(SampleTrim trim) { Trim = trim; InvalidateVisual(); Measure(); }

    /// <summary>The numbers of <see cref="Readout"/> are there.</summary>
    public bool Measured => _kept is not null;
    /// <summary>They are there, or others than before: the sample was read, or its box was changed.</summary>
    public event Action? Measures;

    /// <summary>The box in ms, and where its loudest point is after its start (osu! wants it within 5 ms), as it was measured last.</summary>
    public (double StartMs, double EndMs, double PeakMs) Readout() => _kept is { } kept ? (kept.StartMs, kept.EndMs, kept.PeakMs) : (Trim.StartMs, Trim.EndMs, 0);

    /// <summary>The numbers for the box as it is now: of a big sample on another thread, and the last ones asked for count.</summary>
    private void Measure()
    {
        if (_wave is not { } wave) return;
        var trim = Trim;
        void Done(Wave.Kept kept) { _kept = kept; Measures?.Invoke(); }
        if (wave.Quick(trim) is { } quick) { Done(quick); return; }
        _start(() => Task.Run(() =>
        {
            var kept = wave.Measure(trim);
            Dispatcher.UIThread.Post(() => { if (ReferenceEquals(wave, _wave) && (Trim.StartMs, Trim.EndMs) == (trim.StartMs, trim.EndMs)) Done(kept); });
        }));
    }

    /// <summary>It was let go of.</summary>
    private void Commit() { Measure(); Committed?.Invoke(Trim); }

    private double Seconds => _wave?.Seconds ?? 0;
    private double EndMs => Trim.EndMs > 0 ? Trim.EndMs : Seconds * 1000;

    protected override Action<SKCanvas, float, float>? Paint()
    {
        var (peaks, nothing) = (_wave?.Peaks, _nothing);
        double total = Seconds * 1000, start = Trim.StartMs, end = EndMs;
        return (c, w, h) =>
        {
            c.Clear(Paints.Sunken);
            using var text = new SKPaint { Color = Paints.Muted, IsAntialias = true };
            if (peaks is null) { c.DrawText(nothing, 10, h / 2, Paints.Text, text); return; }
            using var wave = new SKPaint { Color = Paints.Muted };
            using var kept = new SKPaint { Color = Paints.Accent };
            float mid = h / 2;
            for (int x = 0; x < w; x++)
            {
                int b = (int)((long)x * peaks.Length / Math.Max(1, (int)w));
                double ms = x / w * total;
                float a = peaks[Math.Min(peaks.Length - 1, b)] * mid;
                c.DrawRect(x, mid - a, 1, Math.Max(1, 2 * a), ms >= start && ms <= end ? kept : wave);
            }
            using var handle = new SKPaint { Color = Paints.Ink };
            float xs = (float)(start / total * w), xe = (float)(end / total * w);
            c.DrawRect(xs, 0, 2, h, handle);
            c.DrawRect(xe - 2, 0, 2, h, handle);
            // On a dark plate: the waveform under it is as gold as the text.
            string span = $"{start:0} - {end:0} ms of {total:0} ms";
            using var plate = new SKPaint { Color = Paints.Sk(Look.Field, 225) };
            c.DrawRect(4, 2, Paints.Text.MeasureText(span) + 8, 18, plate);
            c.DrawText(span, 8, 15, Paints.Text, text);
        };
    }

    private double MsAt(double x) => Math.Clamp(x / Math.Max(1, Bounds.Width) * Seconds * 1000, 0, Seconds * 1000);

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (_wave?.Peaks is null) return;
        double ms = MsAt(e.GetPosition(this).X);
        _dragging = Math.Abs(ms - Trim.StartMs) <= Math.Abs(ms - EndMs) ? "start" : "end";
        e.Pointer.Capture(this);
        Move(ms);
    }

    protected override void OnPointerMoved(PointerEventArgs e) { if (_dragging is not null) Move(MsAt(e.GetPosition(this).X)); }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_dragging is null) return;
        _dragging = null;
        e.Pointer.Capture(null);
        Commit();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_dragging is null) return;
        _dragging = null;
        Commit();
    }

    private void Move(double ms)
    {
        double total = Seconds * 1000;
        if (_dragging == "start") Trim = Trim with { StartMs = Math.Round(Math.Min(ms, EndMs - 1)) };
        else Trim = Trim with { EndMs = ms >= total - 0.5 ? 0 : Math.Round(Math.Max(ms, Trim.StartMs + 1)) };
        InvalidateVisual();
    }
}

/// <summary>
/// The device view: the lane's chain in the order the export renders it (sample → devices → pan).
/// A panel: on/off, name, presets (.vstpreset), move left or right, remove; a plug-in opens its window
/// or unfolds its parameters inside the panel; a built-in device shows its settings. Hear plays the lane's sample through the chain; Render anew does so on the next export.
/// </summary>
public sealed class DeviceView : ScrollViewer
{
    private readonly Studio _studio;
    private readonly string _lane;
    private readonly Action _refresh;
    private readonly Func<TimelinePanel> _timeline;
    /// <summary>How wide the view has room to be: beside the browser, under the timeline.</summary>
    private readonly Func<double> _room;

    /// <summary>Looks and works as the scroll viewer it is: without this a long chain had no scroll bar.</summary>
    protected override Type StyleKeyOverride => typeof(ScrollViewer);

    public DeviceView(Studio studio, string lane, Action refresh, Func<TimelinePanel> timeline)
    {
        _room = () => timeline().Bounds.Width;
        _studio = studio;
        _lane = lane;
        _refresh = refresh;
        _timeline = timeline;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        var p = studio.Project!;
        var chain = Chains.Read(p).Of(lane);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(8, 0, 8, 8) };
        if (chain.Instrument is { } instrument) row.Children.Add(InstrumentPanel(instrument));
        else if (lane == AHS.Server.Playback.MainTrack.Id) row.Children.Add(Fixed("Every lane"));
        else if (lane.StartsWith("group:", StringComparison.Ordinal)) row.Children.Add(Fixed("Group"));
        else row.Children.Add(Fixed(Midi.MidiStore.TrackOf(lane) is null ? "Sample" : "No instrument"));
        for (int i = 0; i < chain.Devices.Count; i++) row.Children.Add(Panel(chain.Devices[i], i, chain.Devices.Count));
        if (chain.Devices.Count == 0)
            row.Children.Add(new TextBlock { Text = "Double-click a plug-in to add it", Foreground = Look.MutedBrush, Width = 170, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(Fixed("Pan"));
        var actions = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        if (chain.Active.Count > 0 && lane != AHS.Server.Playback.MainTrack.Id && !lane.StartsWith("group:", StringComparison.Ordinal))
        {
            var hear = new Button { Content = Icons.WithLabel("hear", "Hear") };
            ToolTip.SetTip(hear, "Play it with its devices");
            hear.Click += (_, _) => Run(async () => { var notes = await Chains.Audition(p, studio.Plugins, studio.Engine, lane); if (notes.Count > 0) studio.Say(string.Join(" ", notes)); });
            actions.Children.Add(hear);
            var reroll = new Button { Content = "Render anew" };
            ToolTip.SetTip(reroll, "New files on the next export, for plug-ins that sound different each time");
            reroll.Click += (_, _) => Run(() => { Chains.Reroll(p, lane); studio.Say($"The next export renders {studio.NameOf(lane)} anew.", info: true); return Task.CompletedTask; });
            actions.Children.Add(reroll);
        }
        row.Children.Add(actions);
        Content = row;
        WatchCurves();
    }

    /// <summary>The lane's instrument (a MIDI track's, or a drum lane playing a note): on/off, its window, remove.</summary>
    private Control InstrumentPanel(ChainDevice i)
    {
        var p = _studio.Project!;
        bool open = _studio.Plugins.IsOpen(PluginService.EditorKey(p.OutDir, _lane, i.Id));
        var window = new Button { Content = open ? "Window open" : "Open window", IsEnabled = LaneChain.Installed(i) };
        ToolTip.SetTip(window, "Instrument window");
        window.Click += (_, _) => Run(() => Chains.OpenEditor(p, _studio.Plugins, _studio.Engine, _lane, i.Id));
        var remove = Icons.On(new Button { Padding = new Thickness(6, 2) }, "close", "Delete", 12);
        remove.Click += (_, _) => Run(() => { Chains.RemoveInstrument(p, _lane); return Task.CompletedTask; });
        var power = Icons.On(new ToggleButton { IsChecked = !i.Bypass, Padding = new Thickness(6, 2) }, "power", "On / off", 13);
        power.Click += (_, _) => Run(() => { Chains.InstrumentSettings(p, _lane, new ChainEndpoints.InstrumentSettings(null, null, null, null, !i.Bypass)); return Task.CompletedTask; });
        var card = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new DockPanel { Children = { new Border { Child = remove, [DockPanel.DockProperty] = Dock.Right }, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { power, new TextBlock { Text = i.Name, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center } } } } },
                window,
                Look.Dim(LaneChain.Installed(i) ? i.Vendor : "Not installed"),
            },
        };
        if (LeftOut(i) is { } without) card.Children.Insert(1, without);
        return Lit(i.Id, new Border
        {
            Width = 240, Background = Look.RaisedBrush, CornerRadius = new CornerRadius(4), Padding = new Thickness(8), BorderBrush = Look.AccentBrush, BorderThickness = new Thickness(1),
            Child = card,
        });
    }

    /// <summary>On the card of a plug-in that playback goes without: why, and another try (null: it is there).</summary>
    private Control? LeftOut(ChainDevice d)
    {
        if (_studio.Engine.LeftOut.Why(_lane, d) is not { } why) return null;
        var again = new Button { Content = "Try again", Padding = new Thickness(8, 2) };
        string lane = _lane;
        again.Click += (_, _) => { again.IsEnabled = false; Run(() => { _studio.TryAgain(lane, d); return Task.CompletedTask; }); };
        return new StackPanel
        {
            Spacing = 4,
            Children = { new TextBlock { Text = $"Not playing: it {why.TrimEnd('.')}.", Foreground = Look.FlagBrush, FontSize = TextSize.Text, TextWrapping = TextWrapping.Wrap }, again },
        };
    }

    /// <summary>The card of a device just added: scrolled to, and lit for a moment.</summary>
    private Border Lit(string id, Border card)
    {
        if (_studio.NewDevice is not { } added || added.Id != id || added.Until - DateTime.UtcNow is not { Ticks: > 0 } left) return card;
        var (edge, back) = (card.BorderBrush, card.Background);
        (card.BorderBrush, card.Background) = (Look.AccentBrush, Look.HoverBrush);
        card.AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(card.BringIntoView, DispatcherPriority.Loaded);
        DispatcherTimer.RunOnce(() => (card.BorderBrush, card.Background) = (edge, back), left);
        return card;
    }

    private static Control Fixed(string name) => new Border
    {
        MinWidth = 60, Background = Look.RaisedBrush, CornerRadius = new CornerRadius(4), Padding = new Thickness(8),
        Child = new TextBlock { Text = name, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
    };

    /// <summary>A change to the chain, off the UI thread (the plug-in host may be asked), then the view is built again.</summary>
    private void Run(Func<Task> work) => _studio.Start(() => Task.Run(async () =>
    {
        try { await work(); }
        finally { Dispatcher.UIThread.Post(() => { _studio.Changed(); _refresh(); }); }
    }));

    private Control Panel(ChainDevice d, int index, int count)
    {
        var p = _studio.Project!;
        var power = Icons.On(new ToggleButton { IsChecked = !d.Bypass, Padding = new Thickness(6, 2) }, "power", "On / off", 13);
        ToolTip.SetTip(power, d.Bypass ? "Off: click to turn on" : "On: click to turn off");
        power.Click += (_, _) => Run(() => { Chains.ChangeDevice(p, _lane, d.Id, !d.Bypass, null, null); return Task.CompletedTask; });
        var left = Icons.On(new Button { IsEnabled = index > 0, Padding = new Thickness(6, 2) }, "chev-left", "Move left", 12);
        var right = Icons.On(new Button { IsEnabled = index < count - 1, Padding = new Thickness(6, 2) }, "chev-right", "Move right", 12);
        var remove = Icons.On(new Button { Padding = new Thickness(6, 2) }, "close", "Delete", 12);
        left.Click += (_, _) => Run(() => { Chains.ChangeDevice(p, _lane, d.Id, null, index - 1, null); return Task.CompletedTask; });
        right.Click += (_, _) => Run(() => { Chains.ChangeDevice(p, _lane, d.Id, null, index + 1, null); return Task.CompletedTask; });
        remove.Click += (_, _) => Run(() => { Chains.RemoveDevice(p, _lane, d.Id); return Task.CompletedTask; });
        foreach (var button in new[] { left, right, remove }) button.Classes.Add("flat");
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, [DockPanel.DockProperty] = Dock.Right };
        var name = new TextBlock { Text = d.Name, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTip.SetTip(name, d.Name);
        Control? unfolded = null;
        var title = new DockPanel
        {
            Children =
            {
                buttons,
                new Border { Child = power, Margin = new Thickness(0, 0, 6, 0), [DockPanel.DockProperty] = Dock.Left },
                name,
            },
        };
        var body = new StackPanel { Spacing = 4, Margin = new Thickness(0, 6, 0, 0) };
        if (LaneChain.IsNative(d)) body.Children.Add(NativeSettings(d));
        else if (!LaneChain.Installed(d)) body.Children.Add(new TextBlock { Text = "Not installed (skipped in export)", FontSize = TextSize.Text, Foreground = Look.FlagBrush, TextWrapping = TextWrapping.Wrap });
        else
        {
            bool open = _studio.Plugins.IsOpen(PluginService.EditorKey(p.OutDir, _lane, d.Id));
            var window = new Button { Content = open ? "Window open" : "Open window" };
            window.Click += (_, _) => Run(() => Chains.OpenEditor(p, _studio.Plugins, _studio.Engine, _lane, d.Id));
            var shelf = _studio.Parameters.Of(_lane, d.Id);
            var parameters = new ToggleButton { Content = Icons.WithLabel(shelf.Open ? "fold-open" : "fold-shut", "Parameters", 11), IsChecked = shelf.Open };
            ToolTip.SetTip(parameters, shelf.Open ? "Fold the parameters" : "Unfold the parameters");
            parameters.Click += (_, _) => { shelf.Open = !shelf.Open; _refresh(); };
            if (shelf.Open) unfolded = new ParameterPanel(_studio, _lane, d, _timeline, _room);
            var save = Icons.On(new Button { Classes = { "flat" } }, "save", "Save preset", 13);
            save.Click += (_, _) => Run(async () => { string file = await Chains.SavePreset(p, _studio.Plugins, _lane, d.Id, null); _studio.Say($"Preset saved: {Path.GetFileName(file)}", info: true, reveal: file); });
            var load = Icons.On(new Button { Classes = { "flat" } }, "folder", "Load preset…", 13);
            load.Click += async (_, _) =>
            {
                if (TopLevel.GetTopLevel(this) is not { } top) return;
                var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Load a preset", FileTypeFilter = [new FilePickerFileType("VST3 preset") { Patterns = ["*.vstpreset"] }] });
                if (files.Count > 0 && files[0].TryGetLocalPath() is { } file) Run(() => Chains.LoadPreset(p, _studio.Plugins, _lane, d.Id, file));
            };
            if (LeftOut(d) is { } without) body.Children.Add(without);
            body.Children.Add(window);
            body.Children.Add(parameters);
            buttons.Children.AddRange([save, load]);
            body.Children.Add(Look.Dim(d.Vendor));
        }
        buttons.Children.AddRange([left, right, remove]);
        Control inside = body;
        if (unfolded is not null)
        {
            // Beside the card's own buttons, as Live unfolds a device to the right.
            body.Width = 118;
            var beside = new DockPanel();
            DockPanel.SetDock(body, Dock.Left);
            beside.Children.Add(body);
            beside.Children.Add(new Border { BorderBrush = Look.LineBrush, BorderThickness = new Thickness(1, 0, 0, 0), Margin = new Thickness(8, 6, 0, 0), Padding = new Thickness(8, 0, 0, 0), Child = unfolded });
            inside = beside;
        }
        DockPanel.SetDock(title, Dock.Top);
        return Lit(d.Id, new Border
        {
            Width = unfolded is null ? 260 : double.NaN, Background = d.Bypass ? Look.SunkenBrush : Look.RaisedBrush, CornerRadius = new CornerRadius(4), Padding = new Thickness(8),
            BorderBrush = Look.LineBrush, BorderThickness = new Thickness(1),
            Child = new DockPanel { Children = { title, inside } },
        });
    }

    /// <summary>The unfolded parameters now, by device (the checks).</summary>
    internal IEnumerable<ParameterPanel> Unfolded => this.GetVisualDescendants().OfType<ParameterPanel>();

    /// <summary>The built-in devices' boxes that follow a curve (the checks).</summary>
    internal AutomationLinks? Links => _links;

    /// <summary>The lane's curves of built-in devices: their boxes are linked to them as the view is built, so one more (or less) builds it anew.</summary>
    private (string Curves, int Overridden) NativeCurves()
    {
        if (_studio.Project is not { } p) return ("", 0);
        var native = Chains.Read(p).Of(_lane).Devices.Where(LaneChain.IsNative).Select(d => d.Id).ToHashSet();
        var file = AutomationEndpoints.Read(p);
        var keys = (file.Devices.GetValueOrDefault(_lane)?.Keys ?? Enumerable.Empty<string>()).Where(k => native.Contains(AutomationMenu.DeviceOf(k))).ToList();
        return (string.Join('|', keys), keys.Count(k => file.Overridden.Contains(AHS.Core.Automation.AutomationFile.DeviceKeyOf(_lane, k))));
    }

    private void WatchCurves()
    {
        var built = NativeCurves();
        void Check()
        {
            var now = NativeCurves();
            // One more overridden is a hand on a box right now: it shows that itself, and must not be taken away under the drag.
            bool same = now.Curves == built.Curves && now.Overridden >= built.Overridden;
            built = now;
            if (!same) Dispatcher.UIThread.Post(() => { if (VisualRoot is not null) _refresh(); });
        }
        AttachedToVisualTree += (_, _) => _studio.ProjectChanged += Check;
        DetachedFromVisualTree += (_, _) => _studio.ProjectChanged -= Check;
    }

    /// <summary>A built-in device's settings as fields (saved when one changes).</summary>
    private AutomationLinks? _links;

    /// <summary>
    /// A built-in device's settings as Live-style boxes (drag, Shift fine, double-click default). Each
    /// automatable one shows Live's dot when it has a curve on this lane (follows it while playing; a
    /// hand on it overrides it until right-click > Re-enable Automation); right-click > Show
    /// automation opens it on the lane. On Main, one curve drives every lane.
    /// </summary>
    private Control NativeSettings(ChainDevice d)
    {
        var p = _studio.Project!;
        if (_links is null)
        {
            _links = new AutomationLinks(_studio, text => _studio.Say(text, info: true));
            void Follow(double t) => _links.Follow(t);
            AttachedToVisualTree += (_, _) => _timeline().PlayFrame += Follow;
            DetachedFromVisualTree += (_, _) => _timeline().PlayFrame -= Follow;
        }
        var json = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var panel = new StackPanel { Spacing = 4 };
        string state = d.State;
        void Save(string next) { state = next; Run(() => { Chains.ChangeDevice(p, _lane, d.Id, null, null, next); return Task.CompletedTask; }); }
        void Row(string label, Control box) => panel.Children.Add(new DockPanel { Children = { new Border { Child = box, [DockPanel.DockProperty] = Dock.Right }, Look.Dim(label) } });
        static string Text(double v) => Math.Abs(v) >= 100 ? v.ToString("0", System.Globalization.CultureInfo.InvariantCulture) : v.ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture);
        var file = _links.File();
        var effect = BuiltInEffect.Of(d.Path);
        var controls = NativeDevices.Parameters(d.Path);
        var boxes = new List<DragBox>();
        foreach (var x in controls)
        {
            string key = $"{d.Id}:{x.Id}";
            // A box of a frequency or a time holds its place on the scale, so a pixel is as much of an octave everywhere.
            double Place(double value) => x.Log ? x.Normalized(value) : value;
            double At(double place) => x.Log ? x.Value(place) : place;
            double perPixel = x.Switch ? 0.05 : (Place(x.Max) - Place(x.Min)) / 200;
            var box = new DragBox(Place(NativeDevices.ValueOf(d.Path, d.State, x.Id)), Place(x.Min), Place(x.Max), x.Switch ? 0 : Place(NativeDevices.ValueOf(d.Path, NativeDevices.DefaultState(d.Path), x.Id)), perPixel,
                                  v => effect is not null ? x.Short(At(v)) : x.Switch ? (v >= 0.5 ? "On" : "Off") : Text(v), DragBox.PanFill,
                                  x.Units.Length > 0 && x.Units != "bit" ? $"{x.Title} ({x.Units})" : x.Title)
                      { Width = 52, Switch = x.Switch, Choices = x.Choices, Words = x.Choices is not null };
            box.Committed += v => Save(NativeDevices.WithParameters(d.Path, state, new Dictionary<uint, double> { [x.Id] = x.Normalized(At(v)) }));
            var show = new MenuItem { Header = "Show automation" };
            show.Click += (_, _) =>
            {
                _timeline().ShowDeviceAutomation(_lane, key, new($"{d.Name}: {x.Title}", x.Normalized(NativeDevices.ValueOf(d.Path, state, x.Id)), x.Steps) { Drawn = true });
            };
            if (file.HasDevice(_lane, key))
                _links.Bind(box, _lane, AHS.Core.Automation.AutomationFile.DeviceKeyOf(_lane, key), $"{d.Name} {x.Title.ToLowerInvariant()}",
                            (f, t) => f.DeviceValueAt(_lane, key, t) is { } n ? Place(x.Value(n)) : null, show);
            else if (!_lane.StartsWith("group:", StringComparison.Ordinal)) box.ContextMenu = new ContextMenu { ItemsSource = new[] { show } };      // a group has no automation row
            boxes.Add(box);
        }
        if (effect is not null)
        {
            double[] Now() => [.. controls.Select((x, i) => x.Log ? x.Value(boxes[i].Value) : boxes[i].Value)];
            const int rate = 48000;
            var curve = d.Path switch
            {
                "native:eq" => new ResponseCurve(-18, 18, Now, (now, hz) => Equalizer.GainDb(now, hz, rate), !d.Bypass),
                "native:filter" => new ResponseCurve(-30, 24, Now, (now, hz) => PassFilter.GainDb(now, hz, rate), !d.Bypass),
                _ => null,
            };
            if (curve is not null)
            {
                foreach (var box in boxes) box.Moved += curve.InvalidateVisual;
                panel.Children.Add(curve);
            }
        }
        if (d.Path == "native:eq") panel.Children.Add(Bands(boxes));
        else
            foreach (var (x, box) in controls.Zip(boxes))
            {
                string label = x.Units.Length > 0 && x.Units != "bit" ? $"{x.Title} {x.Units}" : x.Title;
                if (x.Choices is null) { Row(label, box); continue; }
                // Its choices say what it is.
                box.Width = double.NaN;
                panel.Children.Add(box);
            }
        if (d.Path == NativeDevices.LimiterPath)
        {
            var s = System.Text.Json.JsonSerializer.Deserialize<LimiterSettings>(d.State, json) ?? new LimiterSettings();
            var ahead = new DragBox(s.LookaheadMs, 0.1, 10, 1.5, 0.05, Text, DragBox.PanFill, "Look-ahead (ms)") { Width = 52 };
            ahead.Committed += v => Save(System.Text.Json.JsonSerializer.Serialize((System.Text.Json.JsonSerializer.Deserialize<LimiterSettings>(state, json) ?? s) with { LookaheadMs = Math.Round(v, 2) }, json));
            Row("Look-ahead ms", ahead);
            // Live: how far the limiter turned the sound down since the last status (while playing).
            var reduction = new TextBlock { FontFamily = Look.Mono, FontSize = TextSize.Small, Text = "0.0", Foreground = Look.MutedBrush };
            void ShowReduction(AHS.Server.Playback.EngineStatus st) { if (st.Playing) reduction.Text = st.Meters.GetValueOrDefault($"gr:{_lane}/{d.Id}").ToString("0.0", System.Globalization.CultureInfo.InvariantCulture); }
            AttachedToVisualTree += (_, _) => _studio.StatusChanged += ShowReduction;
            DetachedFromVisualTree += (_, _) => _studio.StatusChanged -= ShowReduction;
            Row("Reduction dB", reduction);
        }
        return panel;
    }

    /// <summary>The EQ's controls as a table: a column for each band, a row for what they share.</summary>
    private static Grid Bands(List<DragBox> boxes)
    {
        var table = new Grid { ColumnSpacing = 4, RowSpacing = 4, ColumnDefinitions = new("Auto,Auto,*,*,*"), RowDefinitions = new("Auto,Auto,Auto,Auto") };
        void Put(Control what, int column, int row)
        {
            Grid.SetColumn(what, column);
            Grid.SetRow(what, row);
            table.Children.Add(what);
        }
        foreach (var (name, column) in new[] { ("Low cut", 1), ("Low", 2), ("Mid", 3), ("High", 4) })
        {
            var title = Look.Dim(name);
            title.HorizontalAlignment = HorizontalAlignment.Center;
            Put(title, column, 0);
        }
        foreach (var (name, row) in new[] { ("Hz", 1), ("Gain dB", 2), ("Width oct", 3) }) Put(Look.Dim(name), 0, row);
        foreach (var (control, column, row) in new[]
        {
            (Equalizer.LowCut, 1, 1), (Equalizer.LowHz, 2, 1), (Equalizer.MidHz, 3, 1), (Equalizer.HighHz, 4, 1),
            (Equalizer.LowGain, 2, 2), (Equalizer.MidGain, 3, 2), (Equalizer.HighGain, 4, 2), (Equalizer.MidWidth, 3, 3),
        })
        {
            boxes[control].Width = double.NaN;
            Put(boxes[control], column, row);
        }
        return table;
    }
}
