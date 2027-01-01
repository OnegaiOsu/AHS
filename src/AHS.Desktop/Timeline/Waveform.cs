using AHS.Core.Audio;
using SkiaSharp;

namespace AHS.Desktop.Timeline;

/// <summary>
/// A recording's waveform for drawing at any zoom, from its <see cref="PeakPyramid"/> (min/max peaks, each level up
/// half as many as the one below), drawn into 256 px wide tiles that are cached per level and height. A frame draws a
/// handful of cached tiles scaled to the zoom; only newly shown tiles are drawn. Its tiles go with <see cref="Dispose"/>; a drawing that
/// is still on its way by then makes those it needs and keeps none.
/// </summary>
public sealed class Waveform : IDisposable
{
    private const int TileWidth = PeakPyramid.TopBins, MaxTiles = 256;
    private readonly IReadOnlyList<(float[] Min, float[] Max)> _levels;
    private readonly double _binSeconds;
    private readonly float _gain;
    private readonly Dictionary<(int Level, int Index, int Height, uint Colour), (SKImage Image, long Used)> _tiles = [];
    private long _clock;
    private readonly object _gate = new();
    private bool _gone;

    /// <summary>The tiles of all waveforms there are now (the checks).</summary>
    internal static int Tiles => Volatile.Read(ref _count);
    private static int _count;

    /// <summary>On any thread, also while it is drawn. What was drawn or recorded with a tile keeps that itself.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _gone = true;
            foreach (var key in _tiles.Keys.ToList()) Remove(key);
        }
    }

    /// <param name="normalise">Scaled up so the loudest peak reaches the top (as far as 8 times; quiet stems still show).</param>
    public Waveform(PeakPyramid peaks, bool normalise = false)
    {
        _levels = peaks.Levels;
        _binSeconds = peaks.BinSeconds;
        _gain = normalise && peaks.Peak > 1e-4f ? Math.Clamp(0.95f / peaks.Peak, 1f, 8f) : 1f;
    }

    public Waveform(AudioBuffer audio) : this(PeakPyramid.Build(audio)) { }

    /// <summary>Draws the waveform for [<paramref name="start"/>, start + width / pxPerSec) into a band of the given height.</summary>
    public void Draw(SKCanvas canvas, double start, double pxPerSec, float width, float height, SKColor colour)
    {
        lock (_gate)
        {
            DrawTiles(canvas, start, pxPerSec, width, height, colour);
            if (_gone) foreach (var key in _tiles.Keys.ToList()) Remove(key);
        }
    }

    private void DrawTiles(SKCanvas canvas, double start, double pxPerSec, float width, float height, SKColor colour)
    {
        // The coarsest level still at most one bin per pixel (0.5 to 1 px per bin): tiles are only ever shrunk, so they stay sharp.
        int level = 0;
        while (level + 1 < _levels.Count && _binSeconds * (1 << (level + 1)) * pxPerSec <= 1) level++;
        double binSeconds = _binSeconds * (1 << level);
        double tileSeconds = binSeconds * TileWidth;
        int first = Math.Max(0, (int)Math.Floor(start / tileSeconds));
        int last = (int)Math.Floor((start + width / pxPerSec) / tileSeconds);
        int bins = _levels[level].Min.Length;
        int h = Math.Max(1, (int)Math.Round(height));
        using var paint = new SKPaint { IsAntialias = false };
        for (int index = first; index <= last && index * TileWidth < bins; index++)
        {
            var image = Tile(level, index, h, colour);
            float x0 = (float)((index * tileSeconds - start) * pxPerSec), x1 = (float)(((index + 1) * tileSeconds - start) * pxPerSec);
            canvas.DrawImage(image, new SKRect(x0, 0, x1, height), new SKSamplingOptions(SKFilterMode.Linear), paint);
        }
        if (_tiles.Count > MaxTiles) Evict();
    }

    private SKImage Tile(int level, int index, int height, SKColor colour)
    {
        var key = (level, index, height, (uint)colour);
        if (_tiles.TryGetValue(key, out var cached))
        {
            _tiles[key] = (cached.Image, ++_clock);
            return cached.Image;
        }
        var (min, max) = _levels[level];
        using var surface = SKSurface.Create(new SKImageInfo(TileWidth, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        var c = surface.Canvas;
        c.Clear(SKColors.Transparent);
        using var paint = new SKPaint { Color = colour, IsAntialias = false };
        float mid = height / 2f;
        for (int x = 0; x < TileWidth; x++)
        {
            int b = index * TileWidth + x;
            if (b >= min.Length) break;
            float top = mid - Math.Min(1f, max[b] * _gain) * mid, bottom = mid - Math.Max(-1f, min[b] * _gain) * mid;
            c.DrawRect(x, top, 1, Math.Max(1, bottom - top), paint);
        }
        var image = surface.Snapshot();
        _tiles[key] = (image, ++_clock);
        Interlocked.Increment(ref _count);
        return image;
    }

    private void Evict()
    {
        foreach (var key in _tiles.OrderBy(t => t.Value.Used).Take(_tiles.Count - MaxTiles / 2).Select(t => t.Key).ToList()) Remove(key);
    }

    private void Remove((int Level, int Index, int Height, uint Colour) key)
    {
        _tiles[key].Image.Dispose();
        _tiles.Remove(key);
        Interlocked.Decrement(ref _count);
    }
}
