using System.Globalization;
using HSAssist.Core.Automation;
using HSAssist.Server.Playback;

namespace HSAssist.Server;

/// <summary>
/// What setting an older project's volume boxes to what osu! played changed. Up to 0.2.0 a volume was heard on a curve that osu! does
/// not have, and the export wrote the volume lines by it: a track turned down came out at two thirds of that in osu! (-6 dB at -4).
/// </summary>
/// <param name="Boxes">Boxes that say something else now.</param>
/// <param name="LargestDb">The most that one of them went up by.</param>
/// <param name="Unfrozen">Frozen tracks that play live again: their audio has a volume curve in it as it was heard before.</param>
public sealed record PlayedVolumes(int Boxes, double LargestDb, IReadOnlyList<string> Unfrozen)
{
    /// <summary>For the message after opening; null when no box changed.</summary>
    public string? Note
    {
        get
        {
            string text = Boxes == 0 ? ""
                : $"Volume boxes now say what osu! plays: a track turned down by 6 dB came out at -4 dB there. {(Boxes == 1 ? "One box was" : $"{Boxes} boxes were")} set to that "
                  + $"(up to {LargestDb.ToString("0.0", CultureInfo.InvariantCulture)} dB louder), so your map keeps its volumes and playback sounds like it.";
            if (Unfrozen.Count > 0) text += $" {string.Join(", ", Unfrozen)}: not frozen any more, as the volume curve in the audio was the old one. Freeze again if you like.";
            return text.Length == 0 ? null : text.TrimStart();
        }
    }

    /// <summary>
    /// The level (amplitude) osu! played for one that was set. What is turned up came out as it was: the export puts that into the
    /// files. Volume curves are the lines' own percents, and stay.
    /// </summary>
    private static double Played(double set) => set < 1 ? Math.Pow(set, 2 / 3.0) : set;

    /// <summary>
    /// Sets the boxes: the groups' and Main's by themselves, and each track's so that it comes out as it did through all three (one
    /// turned down inside a group that is turned up was not turned down at all). The song's and the global one are not osu!'s.
    /// </summary>
    public static PlayedVolumes Carry(ProjectSession p)
    {
        var levels = new Dictionary<string, double>(p.Refine.Levels ?? []);
        double Gain(string key) => p.Refine.Levels?.TryGetValue(key, out double level) == true ? level * level : 1;
        int boxes = 0;
        double largest = 0;
        void Set(string key, double gain)
        {
            double before = Gain(key), db = 20 * Math.Log10(gain / before);
            if (Math.Abs(db) < 0.05) return;
            levels[key] = Math.Min(Math.Sqrt(gain), ProjectSession.MaxLevel);
            boxes++;
            largest = Math.Max(largest, db);
        }
        var groups = TrackGroups.Load(p);
        var tracks = MidiTracks.Load(p).Tracks;
        double main = Gain(MainTrack.Id);
        foreach (string lane in p.Instruments.Concat(tracks.Select(t => t.Lane)))
        {
            double own = Gain(lane), group = TrackGroups.Of(groups, lane) is { } g ? Gain(g.Key) : 1;
            if (own * group * main > 0) Set(lane, Played(own * group * main) / (Played(group) * Played(main)));
        }
        foreach (string bus in groups.Select(g => g.Key).Append(MainTrack.Id))
            if (Gain(bus) > 0) Set(bus, Played(Gain(bus)));
        if (boxes > 0) p.Refine.Levels = levels;

        var automation = AutomationEndpoints.Read(p);
        bool Curved(string lane) => automation.Has(lane, AutomationParameter.Volume);
        var old = tracks.Where(t => t.Frozen && (Curved(t.Lane) || Curved(MainTrack.Id) && !File.Exists(MidiTracks.FrozenPath(p, t.Id)))).ToList();
        if (old.Count > 0) MidiTracks.SaveAll(p, [.. tracks.Select(t => old.Contains(t) ? t with { Frozen = false } : t)]);
        return new(boxes, largest, [.. old.Select(t => t.Name)]);
    }
}
