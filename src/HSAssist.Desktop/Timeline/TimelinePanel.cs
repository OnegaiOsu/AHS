using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using HSAssist.Server.Playback;

namespace HSAssist.Desktop.Timeline;

/// <summary>
/// The arrangement: the ruler, the song's waveform, one track per lane (heads on the left), the
/// playhead over them and a scrollbar under them. Ctrl+wheel zooms around the pointer, Shift+wheel
/// (or a sideways swipe, or a plain wheel over the ruler) scrolls the song, a plain wheel scrolls
/// the lanes; + and - zoom, 0 fits the song, F follows the playhead. A click sets where Play starts.
/// </summary>
public sealed class TimelinePanel : Grid
{
    public const double HeadWidth = 200, RulerHeight = 46, SongHeight = 70, LaneHeight = 64;
    private readonly Studio _studio;
    private readonly Func<double> _cursor;
    private readonly Action<double> _setCursor;
    private readonly TimelineView _view = new();
    private readonly StackPanel _heads = new(), _tracks = new();
    private readonly Ruler _ruler;
    private readonly Playhead _playhead;
    private readonly ScrollBar _scroll = new() { Orientation = Orientation.Horizontal, Height = 14, AllowAutoHide = false };
    private readonly ScrollViewer _vertical;
    private Waveform? _wave;
    private (double Position, long At, bool Playing) _clock;
    private bool _animating, _syncingScroll, _simulated;

    public TimelinePanel(Studio studio, Func<double> cursor, Action<double> setCursor)
    {
        _studio = studio;
        _cursor = cursor;
        _setCursor = setCursor;
        RowDefinitions = new RowDefinitions($"{RulerHeight},*,Auto");
        ColumnDefinitions = new ColumnDefinitions($"{HeadWidth},*");
        ClipToBounds = true;

        var rulerHead = new Border { Background = Look.SurfaceBrush, BorderBrush = Look.LineBrush, BorderThickness = new Thickness(0, 0, 1, 1), Child = Look.Dim("  Arrangement", 12) };
        Children.Add(rulerHead);
        _ruler = new Ruler(studio, _view, () => null);
        SetColumn(_ruler, 1);
        Children.Add(_ruler);

        var rows = new Grid { ColumnDefinitions = new ColumnDefinitions($"{HeadWidth},*") };
        rows.Children.Add(_heads);
        SetColumn(_tracks, 1);
        rows.Children.Add(_tracks);
        _vertical = new ScrollViewer { Content = rows, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        SetRow(_vertical, 1);
        SetColumnSpan(_vertical, 2);
        Children.Add(_vertical);

        _playhead = new Playhead(_view, PlayheadTime, () => _clock.Playing) { IsHitTestVisible = false };
        SetColumn(_playhead, 1);
        SetRowSpan(_playhead, 2);
        Children.Add(_playhead);

        var zoomHead = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(6, 2) };
        foreach (var (label, tip, act) in new (string, string, Action)[]
                 {
                     ("−", "Zoom out (-)", () => _view.ZoomBy(1 / 1.5, PlayheadX())), ("Fit", "Whole song (0)", _view.Fit), ("+", "Zoom in (+)", () => _view.ZoomBy(1.5, PlayheadX())),
                 })
        {
            var b = new Button { Content = label, Padding = new Thickness(8, 0), FontSize = 12 };
            ToolTip.SetTip(b, tip);
            b.Click += (_, _) => act();
            zoomHead.Children.Add(b);
        }
        SetRow(zoomHead, 2);
        Children.Add(zoomHead);
        SetRow(_scroll, 2);
        SetColumn(_scroll, 1);
        Children.Add(_scroll);

        _scroll.Scroll += (_, e) => { if (!_syncingScroll) _view.Set(e.NewValue, _view.PxPerSec); };
        _view.Changed += OnViewChanged;
        _tracks.SizeChanged += (_, e) => _view.SetWidth(e.NewSize.Width);
        studio.StatusChanged += OnStatus;
        AddHandler(PointerWheelChangedEvent, OnWheel, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _ruler.PointerPressed += (_, e) => Seek(e);
        _tracks.PointerPressed += (_, e) => Seek(e);
        Rebuild();
    }

    public TimelineView View => _view;

    /// <summary>After opening a project, or an edit that adds or removes lanes.</summary>
    public void Rebuild()
    {
        _heads.Children.Clear();
        _tracks.Children.Clear();
        if (_studio.Project is not { } p) return;
        _view.Duration = p.Mix.DurationSeconds;
        var mix = p.Mix;
        _ = Task.Run(() =>
        {
            var wave = new Waveform(mix);
            Dispatcher.UIThread.Post(() => { _wave = wave; Redraw(); });
        });
        AddRow(Head("Song", "the mix", Look.LineStrong), new WaveTrack(_studio, _view, () => _wave, Look.InkMuted), SongHeight);
        foreach (var lane in p.Lanes)
        {
            var sample = p.LaneSamples(lane.Id).Files.FirstOrDefault();
            var colour = Paints.Lane(lane.Type);
            AddRow(Head(lane.Name ?? Capital(lane.Id), sample is null ? "no sample" : Path.GetFileNameWithoutExtension(sample), Color.FromRgb(colour.Red, colour.Green, colour.Blue)),
                   new LaneTrack(_studio, _view, lane), LaneHeight);
        }
        if (p.Lanes.Count == 0) AddRow(Head("No lanes yet", "Ctrl+T adds one (next build)", Look.LineStrong), new Border { Background = Look.BgBrush }, LaneHeight);
    }

    private static string Capital(string id) => id.Length == 0 ? id : char.ToUpperInvariant(id[0]) + id[1..];

    private void AddRow(Control head, Control track, double height)
    {
        head.Height = track.Height = height;
        _heads.Children.Add(head);
        _tracks.Children.Add(new Border { BorderBrush = Look.LineBrush, BorderThickness = new Thickness(0, 0, 0, 1), Child = track, Height = height });
    }

    private static Control Head(string name, string detail, Color colour) => new Border
    {
        Background = Look.RaisedBrush, BorderBrush = Look.LineBrush, BorderThickness = new Thickness(0, 0, 1, 1),
        Child = new DockPanel
        {
            Children =
            {
                new Border { Width = 4, Background = new SolidColorBrush(colour), [DockPanel.DockProperty] = Dock.Left },
                new StackPanel
                {
                    Margin = new Thickness(10, 6), Spacing = 2,
                    Children = { Look.Label(name, 13, FontWeight.SemiBold), new TextBlock { Text = detail, Foreground = Look.MutedBrush, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis } },
                },
            },
        },
    };

    // ---- View --------------------------------------------------------------------------------

    private void OnViewChanged()
    {
        _syncingScroll = true;
        _scroll.Minimum = 0;
        _scroll.Maximum = Math.Max(0, _view.Duration - _view.Visible * 0.9);
        _scroll.ViewportSize = _view.Visible;
        _scroll.Value = _view.Start;
        _syncingScroll = false;
        Redraw();
    }

    public void Redraw()
    {
        _ruler.InvalidateVisual();
        foreach (var child in _tracks.Children)
            if (child is Border { Child: Control c }) c.InvalidateVisual();
        _playhead.InvalidateVisual();
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        double x = e.GetPosition(_tracks).X;
        bool overRuler = e.GetPosition(_ruler).Y is >= 0 and < RulerHeight;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            _view.ZoomBy(Math.Pow(1.0015, e.Delta.Y * 120), x);
            e.Handled = true;
        }
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) || Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y) || overRuler)
        {
            double delta = Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y) ? e.Delta.X : e.Delta.Y;
            _view.ScrollBy(-delta * 60);
            e.Handled = true;
        }
    }

    private double PlayheadX() => Math.Clamp(_view.X(PlayheadTime()), 0, _view.Width);

    private void Seek(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        double t = Math.Clamp(_view.Time(e.GetPosition(_tracks).X), 0, _view.Duration);
        _setCursor(t);
        if (_clock.Playing && _studio.Project is { } p) _studio.Background(() => _studio.Engine.Play(p, t, _studio.Mix()), "Play");
        _playhead.InvalidateVisual();
    }

    public void Key(Key key)
    {
        switch (key)
        {
            case Avalonia.Input.Key.OemPlus or Avalonia.Input.Key.Add: _view.ZoomBy(1.5, PlayheadX()); break;
            case Avalonia.Input.Key.OemMinus or Avalonia.Input.Key.Subtract: _view.ZoomBy(1 / 1.5, PlayheadX()); break;
            case Avalonia.Input.Key.D0 or Avalonia.Input.Key.NumPad0: _view.Fit(); break;
            case Avalonia.Input.Key.F: _view.Follow = !_view.Follow; break;
        }
    }

    // ---- Playhead ----------------------------------------------------------------------------

    private double PlayheadTime() => _clock.Playing ? _clock.Position + Stopwatch.GetElapsedTime(_clock.At).TotalSeconds : _cursor();

    private void OnStatus(EngineStatus s)
    {
        if (_simulated) return;
        bool was = _clock.Playing;
        _clock = (s.Position, Stopwatch.GetTimestamp(), s.Playing);
        if (s.Playing && !_animating) Animate();
        if (was && !s.Playing) _playhead.InvalidateVisual();
    }

    /// <summary>While playing: every display frame moves the playhead (and turns the page with Follow on).</summary>
    private void Animate()
    {
        _animating = true;
        TopLevel.GetTopLevel(this)?.RequestAnimationFrame(_ =>
        {
            _animating = false;
            if (!_clock.Playing || !IsAttachedToVisualTree()) return;
            _view.Keep(PlayheadTime());
            _playhead.InvalidateVisual();
            Animate();
        });
    }

    private bool IsAttachedToVisualTree() => TopLevel.GetTopLevel(this) is not null;

    /// <summary>For the bench: animate as if playing from <paramref name="from"/> (no sound), for scroll and zoom numbers.</summary>
    public void SimulatePlay(double from, bool on)
    {
        _simulated = on;
        _clock = (from, Stopwatch.GetTimestamp(), on);
        if (on && !_animating) Animate();
    }
}
