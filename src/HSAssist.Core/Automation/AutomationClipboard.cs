namespace HSAssist.Core.Automation;

/// <summary>
/// A time range's automation, for copy and paste: every curve of the copied lanes (mixer and plug-in
/// parameters), as points from the range's start, with its values at both ends so the shape comes
/// across whole.
/// </summary>
public sealed record AutomationSlice(
    double Length,
    Dictionary<string, Dictionary<AutomationParameter, List<AutomationPoint>>> Lanes,
    Dictionary<string, Dictionary<string, (List<AutomationPoint> Points, DeviceCurve Curve)>> Devices)
{
    public int CurveCount => Lanes.Values.Sum(l => l.Count) + Devices.Values.Sum(d => d.Count);

    /// <summary>The automation of <paramref name="lanes"/> between <paramref name="start"/> and <paramref name="end"/>.</summary>
    public static AutomationSlice Of(AutomationFile file, IEnumerable<string> lanes, double start, double end)
    {
        var mixer = new Dictionary<string, Dictionary<AutomationParameter, List<AutomationPoint>>>(StringComparer.OrdinalIgnoreCase);
        var devices = new Dictionary<string, Dictionary<string, (List<AutomationPoint>, DeviceCurve)>>(StringComparer.OrdinalIgnoreCase);
        foreach (string lane in lanes)
        {
            foreach (var (parameter, curve) in file.Lanes.GetValueOrDefault(lane) ?? [])
                if (curve.Points.Count > 0)
                    (mixer.TryGetValue(lane, out var m) ? m : mixer[lane] = [])[parameter] = Cut(curve, start, end, AutomationFile.Range(parameter).Default);
            foreach (var (key, curve) in file.Devices.GetValueOrDefault(lane) ?? [])
                if (curve.Points.Count > 0)
                    (devices.TryGetValue(lane, out var d) ? d : devices[lane] = [])[key] = (Cut(new AutomationCurve(curve.Points, curve.Step), start, end, curve.Default), curve);
        }
        return new AutomationSlice(end - start, mixer, devices);
    }

    /// <summary>
    /// Writes the slice at <paramref name="at"/>: each curve's points in that range are replaced by
    /// the copied ones; the curve before and after keeps its values. <paramref name="lanes"/> maps a
    /// copied lane to the lane it goes to.
    /// </summary>
    public int PasteInto(AutomationFile file, double at, IReadOnlyDictionary<string, string> lanes)
    {
        int curves = 0;
        foreach (var (from, to) in lanes)
        {
            foreach (var (parameter, points) in Lanes.GetValueOrDefault(from) ?? [])
            {
                var old = file.Lanes.GetValueOrDefault(to)?.GetValueOrDefault(parameter);
                double def = AutomationFile.Range(parameter).Default;
                var step = old?.Step ?? AutomationFile.Range(parameter).Step;
                file.Set(to, parameter, new AutomationCurve(Splice(old?.Points ?? [], old is null ? null : old, def, at, points), step));
                curves++;
            }
            foreach (var (key, (points, curve)) in Devices.GetValueOrDefault(from) ?? [])
            {
                var old = file.Devices.GetValueOrDefault(to)?.GetValueOrDefault(key);
                var asCurve = old is null ? null : new AutomationCurve(old.Points, old.Step);
                file.SetDevice(to, key, new DeviceCurve(Splice(old?.Points ?? [], asCurve, curve.Default, at, points), old?.Step ?? curve.Step, old?.Label ?? curve.Label, old?.Default ?? curve.Default));
                curves++;
            }
        }
        return curves;
    }

    private static List<AutomationPoint> Cut(AutomationCurve curve, double start, double end, double fallback)
    {
        var inside = curve.Points.Where(p => p.Time > start + 1e-6 && p.Time < end - 1e-6).Select(p => p with { Time = p.Time - start });
        return [new AutomationPoint(0, AutomationFile.Evaluate(curve, start, fallback)), .. inside,
                new AutomationPoint(end - start, AutomationFile.Evaluate(curve, end - 1e-6, fallback))];
    }

    private List<AutomationPoint> Splice(IReadOnlyList<AutomationPoint> old, AutomationCurve? oldCurve, double fallback, double at, List<AutomationPoint> slice)
    {
        double end = at + Length;
        var kept = old.Where(p => p.Time < at - 1e-6 || p.Time > end + 1e-6).ToList();
        // The old curve holds its values up to the range and from it on.
        if (oldCurve is { Points.Count: > 0 })
        {
            kept.Add(new AutomationPoint(Math.Max(0, at - 0.001), AutomationFile.Evaluate(oldCurve, at - 0.001, fallback)));
            kept.Add(new AutomationPoint(end + 0.001, AutomationFile.Evaluate(oldCurve, end + 0.001, fallback)));
        }
        kept.AddRange(slice.Select(p => p with { Time = p.Time + at }));
        return [.. kept.OrderBy(p => p.Time)];
    }
}
