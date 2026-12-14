using HSAssist.Core.Audio;
using SkiaSharp;

namespace HSAssist.Desktop.Timeline;

/// <summary>
/// A song's waveform for drawing at any zoom: a pyramid of min/max peaks (level 0 = one pair per 128
/// samples, each level up half as many), drawn into 256 px wide tiles that are cached per level and
/// height. A frame draws a handful of cached tiles scaled to the zoom; only newly shown tiles are drawn.
/// </summary>
public sealed class Waveform
{
    private const int BaseBin = 128, TileWidth = 256, MaxTiles = 256;
    private readonly List<(float[] Min, float[] Max)> _levels = [];
    private readonly double _binSeconds;
    private readonly Dictionary<(int Level, int Index, int Height, uint Colour), (SKImage Image, long Used)> _tiles = [];
    private long _clock;

    public Waveform(AudioBuffer audio)
    {
        _binSeconds = (double)BaseBin / audio.SampleRate;
        int bins = (audio.Length + BaseBin - 1) / BaseBin;
        var min = new float[bins];
        var max = new float[bins];
        var channels = audio.Channels;
        for (int b = 0; b < bins; b++)
        {
            float lo = 0, hi = 0;
            int from = b * BaseBin, to = Math.Min(audio.Length, from + BaseBin);
            for (int i = from; i < to; i++)
            {
                float v = 0;
                foreach (var ch in channels) v += ch[i];
                v /= channels.Length;
                if (v < lo) lo = v;
                if (v > hi) hi = v;
            }
            min[b] = lo;
            max[b] = hi;
        }
        _levels.Add((min, max));
        while (_levels[^1].Min.Length > TileWidth)
        {
            var (pMin, pMax) = _levels[^1];
            int n = (pMin.Length + 1) / 2;
            var nMin = new float[n];
            var nMax = new float[n];
            for (int i = 0; i < n; i++)
            {
                int j = 2 * i, k = Math.Min(pMin.Length - 1, j + 1);
                nMin[i] = Math.Min(pMin[j], pMin[k]);
                nMax[i] = Math.Max(pMax[j], pMax[k]);
            }
            _levels.Add((nMin, nMax));
        }
    }

    /// <summary>Draws the waveform for [<paramref name="start"/>, start + width / pxPerSec) into a band of the given height. Render thread only.</summary>
    public void Draw(SKCanvas canvas, double start, double pxPerSec, float width, float height, SKColor colour)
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
            float top = mid - max[b] * mid, bottom = mid - min[b] * mid;
            c.DrawRect(x, top, 1, Math.Max(1, bottom - top), paint);
        }
        var image = surface.Snapshot();
        _tiles[key] = (image, ++_clock);
        return image;
    }

    private void Evict()
    {
        foreach (var key in _tiles.OrderBy(t => t.Value.Used).Take(_tiles.Count - MaxTiles / 2).Select(t => t.Key).ToList())
        {
            _tiles[key].Image.Dispose();
            _tiles.Remove(key);
        }
    }
}
