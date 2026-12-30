using HSAssist.Server;
using SkiaSharp;

namespace HSAssist.Desktop.Timeline;

/// <summary>A folded group's row: what its tracks hold, small, one line for each track in its own colour.</summary>
public sealed class GroupTrack(Studio studio, TimelineView view, Editing editing, IReadOnlyList<string> members) : SkiaControl
{
    protected override Action<SKCanvas, float, float>? Paint()
    {
        if (studio.Project is not { } p) return null;
        double start = view.Start, pps = view.PxPerSec, end = start + view.Visible;
        var grid = p.Grid;
        int division = editing.Division(grid);
        var silent = editing.Silenced();
        var lines = new List<(SKColor Colour, float[] Hits, (float X0, float X1)[] Clips)>();
        foreach (string key in members)
        {
            bool off = silent.Contains(key, StringComparer.OrdinalIgnoreCase);
            if (Midi.MidiStore.TrackOf(key) is { } id)
            {
                if (studio.Midi.Track(id) is not { } track) continue;
                var own = track.Colour is { } picked && SKColor.TryParse(Look.Shown(picked), out var parsed) ? parsed : Paints.Midi;
                lines.Add((Paints.Mark(own).WithAlpha((byte)(off || track.Muted ? 90 : 230)), [],
                    [.. (track.Clips ?? []).Where(c => c.Start < end && c.Start + c.Length > start).Select(c => ((float)((c.Start - start) * pps), (float)((c.Start + c.Length - start) * pps)))]));
            }
            else if (p.Lanes.FirstOrDefault(l => l.Id.Equals(key, StringComparison.OrdinalIgnoreCase)) is { } lane)
                lines.Add((Paints.Mark(Paints.Of(lane)).WithAlpha((byte)(off ? 90 : 230)),
                    [.. p.Hits.Where(h => !h.Silent && h.OutputTime >= start - 0.1 && h.OutputTime <= end && string.Equals(h.Instrument, lane.Id, StringComparison.OrdinalIgnoreCase)).Select(h => (float)((h.OutputTime - start) * pps))], []));
        }
        return (c, w, h) =>
        {
            c.Clear(Paints.Sunken);
            Paints.Grid(c, grid, start, pps, w, h, division);
            if (lines.Count == 0) return;
            float room = (h - 4) / lines.Count, height = Math.Max(1, room - (room >= 4 ? 1 : 0));
            using var fill = new SKPaint { IsAntialias = false };
            for (int i = 0; i < lines.Count; i++)
            {
                float y = 2 + i * room;
                fill.Color = lines[i].Colour;
                foreach (float x in lines[i].Hits) c.DrawRect((float)Math.Round(x), y, 2, height, fill);
                foreach (var (x0, x1) in lines[i].Clips) c.DrawRect(x0, y, Math.Max(2, x1 - x0 - 1), height, fill);
            }
        };
    }
}
