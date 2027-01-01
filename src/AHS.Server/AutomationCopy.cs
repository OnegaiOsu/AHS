using AHS.Core.Automation;
using AHS.Plugins;

namespace AHS.Server;

/// <summary>A copied curve, or a piece of one, with what finds its control on another track.</summary>
/// <param name="Mixer">The mixer's control it is of (null: a device's).</param>
/// <param name="Key">The device curve's key, "deviceId:parameterId" (null: the mixer's).</param>
/// <param name="Plugin">The device, without its settings (null: the mixer's curve, or one a deleted device left behind).</param>
/// <param name="Nth">Which of the track's devices with this plug-in it is, from 0.</param>
/// <param name="Piece">The points; a whole curve's are in song time.</param>
public sealed record CopiedCurve(AutomationParameter? Mixer, string? Key, ChainDevice? Plugin, int Nth, CurvePiece Piece, double Step, string Label, double Default)
{
    /// <summary>The points with their values carried over to another control's range: the shape stays.</summary>
    public CurvePiece ScaledTo(double min, double max)
    {
        var (low, high) = Mixer is { } mixer ? (AutomationFile.Range(mixer).Min, AutomationFile.Range(mixer).Max) : (0, 1);
        if (low == min && high == max || max - min < 1e-12) return Piece;
        return Piece with { Points = [.. Piece.Points.Select(p => p with { Value = Math.Clamp(min + (p.Value - low) / (high - low) * (max - min), min, max) })] };
    }
}

/// <summary>What a paste did.</summary>
/// <param name="Curves">How many curves it put on the track.</param>
/// <param name="LeftOut">The names of those whose plug-in the track does not have.</param>
public sealed record PasteResult(int Curves, IReadOnlyList<string> LeftOut)
{
    public static readonly PasteResult Nothing = new(0, []);
    /// <summary>The names of the mixer's that a group does not have.</summary>
    public IReadOnlyList<string> NotOnGroups { get; init; } = [];
    public PasteResult And(PasteResult other) => new(Curves + other.Curves, [.. LeftOut, .. other.LeftOut]) { NotOnGroups = [.. NotOnGroups, .. other.NotOnGroups] };

    /// <summary>The sentence a message adds for what was left out ("": nothing was).</summary>
    public string Note(string track)
    {
        const int named = 4;
        string mixer = NotOnGroups.Count == 0 ? "" : $" Left out, as groups have none: {string.Join(", ", NotOnGroups)}.";
        if (LeftOut.Count == 0) return mixer;
        string more = LeftOut.Count > named ? $" and {LeftOut.Count - named} more" : "";
        return $"{mixer} Left out, as {track} does not have the plug-in: {string.Join(", ", LeftOut.Take(named))}{more}.";
    }
}

/// <summary>
/// Curves copied from a track, to be put on any track of any project. Volume, pan and pitch go onto every track (onto a group only the volume); a device's curve
/// goes to the same plug-in there (two of a kind in their order), and is left out where that is missing.
/// </summary>
/// <param name="Project">The folder of the project they are from.</param>
public sealed record AutomationCopy(string Project, string Track, IReadOnlyList<CopiedCurve> Curves)
{
    /// <summary>Every curve of a track, whole.</summary>
    public static AutomationCopy Whole(string project, AutomationFile file, LaneChain chain, string track) =>
        Of(project, file, chain, track, points => new CurvePiece(points, 0));

    /// <summary>What a track's curves are from one time to another.</summary>
    public static AutomationCopy Range(string project, AutomationFile file, LaneChain chain, string track, double start, double end) =>
        Of(project, file, chain, track, points => CurvePieces.Cut(points, start, end, 0));

    private static AutomationCopy Of(string project, AutomationFile file, LaneChain chain, string track, Func<IReadOnlyList<AutomationPoint>, CurvePiece> piece)
    {
        var curves = new List<CopiedCurve>();
        foreach (var (mixer, curve) in file.Lanes.GetValueOrDefault(track) ?? [])
            if (curve.Points.Count > 0) curves.Add(Curve(chain, mixer, null, piece(curve.Points), curve.Step, mixer.ToString(), AutomationFile.Range(mixer).Default));
        foreach (var (key, curve) in file.Devices.GetValueOrDefault(track) ?? [])
            if (curve.Points.Count > 0) curves.Add(Curve(chain, null, key, piece(curve.Points), curve.Step, curve.Label, curve.Default));
        return new AutomationCopy(project, track, curves);
    }

    /// <summary>One curve of a track (<paramref name="chain"/> is the track's), or a piece of it.</summary>
    public static CopiedCurve Curve(LaneChain chain, AutomationParameter? mixer, string? key, CurvePiece piece, double step, string label, double standing)
    {
        if (key is null) return new CopiedCurve(mixer, null, null, 0, piece, step, label, standing);
        var all = AutomationMenu.All(chain).ToList();
        int at = all.FindIndex(d => d.Id == AutomationMenu.DeviceOf(key));
        return at < 0 ? new CopiedCurve(null, key, null, 0, piece, step, label, standing)
            : new CopiedCurve(null, key, all[at] with { State = "" }, all.Take(at).Count(d => Same(d, all[at])), piece, step, label, standing);
    }

    /// <summary>The same plug-in, wherever its file is; of the built-in devices, the same one.</summary>
    private static bool Same(ChainDevice a, ChainDevice b) =>
        a.ClassId.Length + b.ClassId.Length > 0 ? a.ClassId.Equals(b.ClassId, StringComparison.OrdinalIgnoreCase) : a.Path.Equals(b.Path, StringComparison.OrdinalIgnoreCase);

    /// <summary>Which device of a track the copied curves of each device go to, by id; those without one are not in it.</summary>
    private Dictionary<string, string> DevicesOn(string project, string track, LaneChain chain)
    {
        var there = AutomationMenu.All(chain).ToList();
        var copied = Curves.Where(c => c.Key is not null).GroupBy(c => AutomationMenu.DeviceOf(c.Key!)).Select(g => (Id: g.Key, g.First().Plugin, g.First().Nth)).ToList();
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        // Back on the track it came from, a curve is the same device's, also one that a deleted device left behind.
        if (Project.Equals(project, StringComparison.OrdinalIgnoreCase) && Track.Equals(track, StringComparison.OrdinalIgnoreCase))
            foreach (var d in copied)
                if (there.FirstOrDefault(t => t.Id == d.Id) is var own && (own is null ? d.Plugin is null : d.Plugin is null || Same(own, d.Plugin))) map[d.Id] = d.Id;
        foreach (bool inOrder in new[] { true, false })
            foreach (var d in copied.Where(d => d.Plugin is not null && !map.ContainsKey(d.Id)).ToList())
            {
                var same = there.Where(t => Same(t, d.Plugin!)).ToList();
                if ((inOrder ? same.ElementAtOrDefault(d.Nth) : same.FirstOrDefault(t => !map.ContainsValue(t.Id))) is { } to && !map.ContainsValue(to.Id)) map[d.Id] = to.Id;
            }
        return map;
    }

    /// <summary>The key a copied device curve has on a track (null: its plug-in is not there).</summary>
    private static string? KeyOn(Dictionary<string, string> devices, string key) =>
        AutomationMenu.DeviceOf(key) is var from && devices.TryGetValue(from, out string? to) ? to + key[from.Length..] : null;

    /// <inheritdoc cref="KeyOn(Dictionary{string, string}, string)"/>
    public string? KeyOn(CopiedCurve curve, string project, string track, LaneChain chain) =>
        curve.Key is { } key ? KeyOn(DevicesOn(project, track, chain), key) : null;

    /// <summary>The whole curves onto a track, each in place of the one its control has there. Its other curves stay.</summary>
    public PasteResult PasteWhole(AutomationFile file, string project, string track, LaneChain chain) => Paste(project, track, chain, (curve, key) =>
    {
        // A hand on the control there overrode the curve that is replaced, not this one.
        if (curve.Mixer is { } mixer)
        {
            file.SetOverride(track, mixer, false);
            file.Set(track, mixer, new AutomationCurve(curve.Piece.Points, curve.Step));
        }
        else
        {
            file.SetOverride(AutomationFile.DeviceKeyOf(track, key!), false);
            file.SetDevice(track, key!, new DeviceCurve(curve.Piece.Points, curve.Step, LabelOf(file, track, key!) ?? curve.Label, curve.Default));
        }
        return true;
    });

    /// <summary>
    /// The copied pieces onto a track from <paramref name="at"/> on, in place of what its curves have there; before and after, they
    /// stay as they are. A control without a curve goes back to where it stands (<paramref name="standing"/>, by the curve's key: a
    /// device's, 0 to 1, when that is known).
    /// </summary>
    public PasteResult PasteAt(AutomationFile file, string project, string track, LaneChain chain, double at, Func<string, double?>? standing = null) => Paste(project, track, chain, (curve, key) =>
    {
        if (curve.Mixer is { } mixer)
        {
            var old = file.Lanes.GetValueOrDefault(track)?.GetValueOrDefault(mixer);
            if (CurvePieces.Put(old?.Points ?? [], AutomationFile.Range(mixer).Default, curve.Piece, at) is not { Count: > 0 } points) return false;
            file.Set(track, mixer, new AutomationCurve(points, old?.Step ?? curve.Step));
        }
        else
        {
            var old = file.Devices.GetValueOrDefault(track)?.GetValueOrDefault(key!);
            double stands = old?.Default ?? standing?.Invoke(key!) ?? curve.Default;
            if (CurvePieces.Put(old?.Points ?? [], stands, curve.Piece, at) is not { Count: > 0 } points) return false;
            file.SetDevice(track, key!, new DeviceCurve(points, old?.Step ?? curve.Step, old?.Label ?? curve.Label, stands));
        }
        return true;
    });

    /// <summary>
    /// The automation taken out of these times of a track, as what was there has been cut, or moved to <paramref name="to"/>. Outside
    /// them every curve stays as it was; in between it goes straight from the value before to the value after, or holds the one before
    /// if it did so. A curve without a point there stays whole. Returns how many curves changed.
    /// </summary>
    public static int TakeOut(AutomationFile file, string track, IEnumerable<(double Start, double End)> from, IReadOnlyCollection<(double Start, double End)> to)
    {
        var times = Joined(from);
        int changed = 0;
        foreach (var (mixer, curve) in (file.Lanes.GetValueOrDefault(track) ?? []).ToList())
            if (Without(curve.Points, AutomationFile.Range(mixer).Default, times, to) is { } points) { file.Set(track, mixer, curve with { Points = points }); changed++; }
        foreach (var (key, curve) in (file.Devices.GetValueOrDefault(track) ?? []).ToList())
            if (Without(curve.Points, curve.Default, times, to) is { } points) { file.SetDevice(track, key, curve with { Points = points }); changed++; }
        return changed;
    }

    /// <summary>Times closer than this are the same.</summary>
    private const double Close = 1e-6;

    /// <summary>The times in order, those that follow on each other as one.</summary>
    private static List<(double Start, double End)> Joined(IEnumerable<(double Start, double End)> times)
    {
        var all = new List<(double Start, double End)>();
        foreach (var (start, end) in times.OrderBy(t => t.Start))
            if (all.Count > 0 && start <= all[^1].End + Close) all[^1] = (all[^1].Start, Math.Max(all[^1].End, end));
            else all.Add((start, end));
        return all;
    }

    /// <summary>A curve without its points in these times (null: it has none there).</summary>
    private static List<AutomationPoint>? Without(IReadOnlyList<AutomationPoint> points, double fallback, List<(double Start, double End)> times, IReadOnlyCollection<(double Start, double End)> to)
    {
        List<AutomationPoint>? now = null;
        foreach (var time in times.Where(t => points.Any(p => p.Time >= t.Start - Close && p.Time < t.End - CurvePieces.Edge - Close)))
        {
            // Where it goes to is written over anyway: only what is left of the old place.
            List<(double Start, double End)> left = [time];
            foreach (var over in to)
                left = [.. left.SelectMany(t => over.End <= t.Start || over.Start >= t.End ? [t]
                    : new[] { (t.Start, End: over.Start), (Start: over.End, t.End) }.Where(x => x.Item2 - x.Item1 > Close))];
            foreach (var (start, end) in left)
            {
                var before = CurvePieces.Cut(points, start - CurvePieces.Edge, start, fallback).Points[0];
                double after = CurvePieces.Cut(points, end, end + 1, fallback).Points[0].Value, length = end - start;
                bool follows = to.Any(t => Math.Abs(t.End - start) <= Close), goesOn = to.Any(t => Math.Abs(t.Start - end) <= Close);
                // Right beside the new place it is level: a clip nudged again and again would leave a slope of many points behind it.
                AutomationPoint[] fill = start < CurvePieces.Edge || follows && !goesOn ? [new(0, after)]
                    : before.Hold ? [new(0, before.Value, true)]
                    : goesOn ? [new(0, before.Value), new(Math.Max(0, length - CurvePieces.Edge), before.Value)]
                    : [];
                now = CurvePieces.Put(now ?? points, fallback, new CurvePiece(fill, length, StartMade: true, EndMade: true), start);
                int at = now.FindIndex(p => Math.Abs(p.Time - end) <= Close);
                if (follows && at > 0 && !now[at].Hold && now[at - 1].Value == now[at].Value && (at + 1 == now.Count || now[at + 1].Value == now[at].Value)) now.RemoveAt(at);
            }
        }
        return now;
    }

    private static string? LabelOf(AutomationFile file, string track, string key) => file.Devices.GetValueOrDefault(track)?.GetValueOrDefault(key)?.Label;

    private PasteResult Paste(string project, string track, LaneChain chain, Func<CopiedCurve, string?, bool> put)
    {
        var devices = DevicesOn(project, track, chain);
        int curves = 0;
        List<string> left = [], notOnGroups = [];
        foreach (var curve in Curves)
        {
            if (curve.Mixer is { } mixer && !AutomationMenu.Has(track, mixer)) { notOnGroups.Add(curve.Label); continue; }
            string? key = curve.Key is null ? null : KeyOn(devices, curve.Key);
            if (curve.Key is not null && key is null) left.Add(curve.Label);
            else if (put(curve, key)) curves++;
        }
        return new PasteResult(curves, left) { NotOnGroups = notOnGroups };
    }
}
