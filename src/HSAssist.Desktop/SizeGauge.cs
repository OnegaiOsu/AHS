using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using HSAssist.Osu;
using HSAssist.Server;

namespace HSAssist.Desktop;

/// <summary>What the mapset takes of the size osu! allows: a bar of its parts, the figure, and what each part takes.</summary>
internal sealed class SizeGauge : Grid
{
    private static readonly (string Name, IBrush Colour, Func<MapsetSize, long> Bytes)[] Parts =
    [
        ("Song", Look.Brush(Look.Original), s => s.Song),
        ("Background", Look.Brush(Color.Parse(Look.TrackColours[3][5])), s => s.Background),
        ("Hitsounds", Look.Brush(Look.Accent), s => s.Hitsounds - s.Unplayed),
        ("Not played", new ImmutableSolidColorBrush(Look.Accent, 0.4), s => s.Unplayed),
        ("Other", Look.Brush(Look.LineStrong), s => s.Other),
    ];
    /// <summary>A part smaller than this says nothing: "0 KB".</summary>
    private const long Shown = 512;

    private readonly Bar _bar = new() { Height = 8, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _figure = new() { FontSize = TextSize.Text, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly StackPanel _legend = new() { Orientation = Orientation.Horizontal, Spacing = 14, VerticalAlignment = VerticalAlignment.Center };

    public SizeGauge()
    {
        RowDefinitions = new("10,Auto,Auto");
        ColumnDefinitions = new("*,Auto");
        RowSpacing = 4;
        ColumnSpacing = 14;
        Background = Brushes.Transparent;        // the hint comes up between its parts too
        SetColumnSpan(_bar, 2);
        SetRow(_figure, 1);
        SetRow(_legend, 1);
        SetColumn(_legend, 1);
        Children.AddRange([_bar, _figure, _legend]);
        MinHeight = 32;
        ToolTip.SetTip(this, "The mapset packed as a .osz, the way osu! measures it.\nThe limit: 5 MB, and 10 MB for every minute up to the last object. At most 100 MB.\nNot played: sounds that no difficulty and no storyboard uses, such as those of an earlier export. They count too");
    }

    /// <summary>The parts stand beside the figure, or under it where the two don't fit on one line.</summary>
    protected override Size MeasureOverride(Size available)
    {
        _figure.Measure(Size.Infinity);
        _legend.Measure(Size.Infinity);
        bool under = _figure.DesiredSize.Width + ColumnSpacing + _legend.DesiredSize.Width > available.Width;
        SetRow(_legend, under ? 2 : 1);
        SetColumn(_legend, under ? 0 : 1);
        SetColumnSpan(_legend, under ? 2 : 1);
        SetColumnSpan(_figure, under ? 2 : 1);
        return base.MeasureOverride(available);
    }

    /// <summary>Null: there is no mapset, or it cannot be read.</summary>
    public void Show(ExportSize.Reading? reading)
    {
        _legend.Children.Clear();
        _bar.Size = reading?.Size;
        _figure.Text = reading is null ? "" : Text(reading);
        if (reading is null) return;
        _figure.Foreground = reading.Size.Over > 0 ? Look.FlagBrush : Look.InkBrush;
        foreach (var (name, colour, bytes) in Parts)
            if (bytes(reading.Size) is >= Shown and var size)
                _legend.Children.Add(new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 5,
                    Children = { new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = colour, VerticalAlignment = VerticalAlignment.Center }, new TextBlock { Text = $"{name} {ExportSummary.Size(size)}", FontSize = TextSize.Text, Foreground = Look.MutedBrush, VerticalAlignment = VerticalAlignment.Center } },
                });
    }

    /// <summary>"24.6 of 26.6 MB now", "About 29.7 of 26.6 MB after writing: 3.1 MB over osu!'s limit".</summary>
    internal static string Text(ExportSize.Reading reading)
    {
        static string Mb(long bytes) => (bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture);
        var size = reading.Size;
        return $"{(reading.Kind == ExportSize.Kind.About ? "About " : "")}{Mb(size.Total)} of {Mb(size.Limit)} MB {(reading.Kind == ExportSize.Kind.Now ? "now" : "after writing")}"
            + (size.Over > 0 ? $": {ExportSummary.Size(size.Over)} over osu!'s limit" : "");
    }

    /// <summary>The parts from left to right against the limit. Over it, the whole bar is the mapset and a line marks where the limit is.</summary>
    private sealed class Bar : Control
    {
        private const double Gap = 2, Least = 3;

        public MapsetSize? Size { get; set { field = value; InvalidateVisual(); } }

        public override void Render(DrawingContext context)
        {
            double width = Bounds.Width, height = Bounds.Height;
            using (context.PushClip(new RoundedRect(new Rect(0, 0, width, height), height / 2)))
            {
                context.FillRectangle(Look.LineBrush, new Rect(0, 0, width, height));
                if (Size is not { Total: > 0 } size) return;
                double scale = width / Math.Max(size.Limit, size.Total), x = 0;
                foreach (var (_, colour, bytes) in Parts)
                {
                    if (bytes(size) < Shown) continue;
                    double end = Math.Min(width, x + Math.Max(Least + Gap, bytes(size) * scale));
                    context.FillRectangle(Look.SurfaceBrush, new Rect(x, 0, end - x, height));
                    context.FillRectangle(colour, new Rect(x, 0, Math.Max(0, end >= width ? end - x : end - x - Gap), height));
                    x = end;
                }
            }
            if (Size is { Over: > 0 } over) context.FillRectangle(Look.InkBrush, new Rect(width * over.Limit / over.Total - 1, -1, 2, height + 2));
        }
    }
}
