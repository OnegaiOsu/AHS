using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace HSAssist.Desktop;

/// <summary>What a filter does to each frequency, as a small curve: 20 Hz to 20 kHz across, each octave as wide as the next, with lines at 0 dB and at 100 Hz, 1 and 10 kHz.</summary>
internal sealed class ResponseCurve : Control
{
    public const double Low = 20, High = 20000;

    private readonly double _bottom, _top;
    private readonly Func<double[]> _settings;
    private readonly Func<double[], double, double> _gainDb;
    private readonly bool _on;

    /// <param name="settings">The filter's settings now.</param>
    /// <param name="gainDb">How much louder a tone of so many Hz comes out at these settings, dB.</param>
    /// <param name="on">False: the device is off, so its curve is grey.</param>
    public ResponseCurve(double bottom, double top, Func<double[]> settings, Func<double[], double, double> gainDb, bool on)
    {
        (_bottom, _top, _settings, _gainDb, _on) = (bottom, top, settings, gainDb, on);
        Height = 48;
        ClipToBounds = true;
    }

    private double X(double hz) => Bounds.Width * Math.Log(hz / Low) / Math.Log(High / Low);
    private double Y(double db) => Bounds.Height * (_top - Math.Clamp(db, _bottom - 6, _top + 6)) / (_top - _bottom);

    /// <summary>The curve's points, one for each pixel across.</summary>
    internal IEnumerable<Point> Points()
    {
        double[] settings = _settings();
        for (int x = 0; x <= (int)Bounds.Width; x++)
            yield return new Point(x, Y(_gainDb(settings, Low * Math.Pow(High / Low, x / Bounds.Width))));
    }

    public override void Render(DrawingContext context)
    {
        var r = new Rect(Bounds.Size);
        context.FillRectangle(Look.FieldBrush, r, 1);
        var grid = new Pen(Look.Brush(Color.FromArgb(40, Look.InkMuted.R, Look.InkMuted.G, Look.InkMuted.B)), 1);
        foreach (double hz in new[] { 100.0, 1000, 10000 }) { double x = Math.Round(X(hz)) + 0.5; context.DrawLine(grid, new Point(x, 0), new Point(x, r.Height)); }
        double zero = Math.Round(Y(0)) + 0.5;
        context.DrawLine(grid, new Point(0, zero), new Point(r.Width, zero));
        var points = Points().ToList();
        var (line, area) = (new StreamGeometry(), new StreamGeometry());
        using (var draw = line.Open())
        using (var fill = area.Open())
        {
            draw.BeginFigure(points[0], false);
            fill.BeginFigure(new Point(0, zero), true);
            fill.LineTo(points[0]);
            foreach (var point in points.Skip(1)) { draw.LineTo(point); fill.LineTo(point); }
            fill.LineTo(new Point(r.Width, zero));
            fill.EndFigure(true);
        }
        var colour = _on ? Look.Accent : Look.InkFaint;
        context.DrawGeometry(Look.Brush(Color.FromArgb(48, colour.R, colour.G, colour.B)), null, area);
        context.DrawGeometry(null, new Pen(Look.Brush(colour), 1.5, lineJoin: PenLineJoin.Round), line);
        context.DrawRectangle(new Pen(Look.FieldLineBrush, 1), r.Deflate(0.5), 1);
    }
}
