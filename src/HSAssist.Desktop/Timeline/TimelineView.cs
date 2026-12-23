using HSAssist.Core.Beats;

namespace HSAssist.Desktop.Timeline;

/// <summary>
/// What part of the song the timeline shows (shared by the ruler, the tracks and the playhead): its
/// start in seconds and its zoom in pixels per second, kept in range the same way the web editor did
/// (zooming out stops where the whole song fits; the view never scrolls past the song).
/// </summary>
public sealed class TimelineView
{
    public const double MinPxPerSec = 2, MaxPxPerSec = 800;
    private double _start, _pxPerSec = 40, _width = 800;

    public double Duration { get; set; } = 1;
    public double Start => _start;
    public double PxPerSec => _pxPerSec;
    /// <summary>Pixels of song visible (the track area's width).</summary>
    public double Width => _width;
    public double Visible => _width / _pxPerSec;
    /// <summary>Scroll with the playhead while playing (F).</summary>
    public bool Follow { get => _follow; set { if (_follow == value) return; _follow = value; FollowChanged?.Invoke(); } }
    private bool _follow = true;
    /// <summary>Follow switched, by its button, its key or a click in the overview.</summary>
    public event Action? FollowChanged;
    /// <summary>Changes only when the view moves or zooms, so drawings cached for one view can be reused.</summary>
    public int Version { get; private set; }

    public event Action? Changed;

    public double X(double seconds) => (seconds - _start) * _pxPerSec;
    public double Time(double x) => _start + x / _pxPerSec;

    public void SetWidth(double width)
    {
        if (width <= 0 || Math.Abs(width - _width) < 0.5) return;
        _width = width;
        Set(_start, _pxPerSec);
    }

    public void Set(double start, double pxPerSec)
    {
        double fit = Math.Clamp(_width / Math.Max(1, Duration), MinPxPerSec, MaxPxPerSec);
        pxPerSec = Math.Max(fit, Math.Min(MaxPxPerSec, pxPerSec));
        double visible = _width / pxPerSec;
        start = Math.Max(0, Math.Min(Math.Max(0, Duration - visible * 0.9), start));
        if (start == _start && pxPerSec == _pxPerSec) return;
        _start = start;
        _pxPerSec = pxPerSec;
        Version++;
        Changed?.Invoke();
    }

    /// <summary>Zooms keeping the song time under <paramref name="anchorX"/> (px from the left of the tracks) in place.</summary>
    public void ZoomBy(double factor, double anchorX)
    {
        double t = Time(anchorX);
        double pxPerSec = Math.Clamp(_pxPerSec * factor, MinPxPerSec, MaxPxPerSec);
        Set(t - anchorX / pxPerSec, pxPerSec);
    }

    public void ScrollBy(double px) => Set(_start + px / _pxPerSec, _pxPerSec);

    public void Fit() => Set(0, _width / Math.Max(1, Duration));

    /// <summary>While playing with Follow on: turns the page when the playhead reaches the right edge (or is out of view).</summary>
    public void Keep(double position)
    {
        if (!Follow) return;
        if (position < _start || position > _start + Visible * 0.97) Set(position - Visible * 0.03, _pxPerSec);
    }

    /// <summary>Scrolls to a place that is out of view (it lands a little way in); one in view stays where it is.</summary>
    public void Reveal(double position)
    {
        if (position < _start || position > _start + Visible) Set(position - Visible * 0.1, _pxPerSec);
    }

    /// <summary>The grid division shown at this zoom: the finest of 1, 2, 4 or 8 cells per beat at least 12 px wide.</summary>
    public int Division(BeatGrid grid)
    {
        var beats = grid.BeatTimes;
        double beat = beats.Count > 1 ? (beats[^1] - beats[0]) / (beats.Count - 1) : 0.5;
        foreach (int d in new[] { 8, 4, 2, 1 })
            if (beat / d * _pxPerSec >= 12) return d;
        return 0;     // beats only (or bars only, see the grid painter)
    }
}
